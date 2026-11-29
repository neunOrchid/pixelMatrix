using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace pixelMatrix.Core;

public sealed class OscUdpService : IDisposable
{
    private readonly UdpClient _txClient = new();
    private UdpClient? _rxClient;
    private CancellationTokenSource? _rxCts;
    private int _listeningPort = -1;

    public event EventHandler<(string Address, bool Value)>? BoolParameterReceived;

    public void EnsureListening(int rxPort)
    {
        rxPort = Math.Clamp(rxPort, 1, 65535);
        if (_rxClient != null && _listeningPort == rxPort)
            return;

        StopListening();

        try
        {
            _rxClient = new UdpClient(new IPEndPoint(IPAddress.Any, rxPort));
            _listeningPort = rxPort;
            _rxCts = new CancellationTokenSource();
            _ = ReceiveLoopAsync(_rxClient, _rxCts.Token);
        }
        catch
        {
            _rxClient?.Dispose();
            _rxClient = null;
            _listeningPort = -1;
        }
    }

    public void SendFloat(string host, int txPort, string oscAddress, float value)
    {
        if (string.IsNullOrWhiteSpace(oscAddress)) return;
        host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        txPort = Math.Clamp(txPort, 1, 65535);

        try
        {
            byte[] packet = EncodeOscFloat(oscAddress.Trim(), value);
            _txClient.Send(packet, packet.Length, host, txPort);
        }
        catch
        {
            // 忽略单次网络不可达异常，交由上层 ARQ 超时机制处理
        }
    }

    private static byte[] EncodeOscFloat(string address, float value)
    {
        int addrLen = GetPaddedStringLength(address);
        const int tagLen = 4; // ",f\0\0"
        const int valLen = 4; // big-endian float32

        byte[] buffer = new byte[addrLen + tagLen + valLen];
        WritePaddedString(buffer.AsSpan(0, addrLen), address);
        WritePaddedString(buffer.AsSpan(addrLen, tagLen), ",f");
        BinaryPrimitives.WriteSingleBigEndian(buffer.AsSpan(addrLen + tagLen, valLen), value);
        return buffer;
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await client.ReceiveAsync(ct);
                ParseOscPacket(result.Buffer);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // 忽略畸形 UDP 包并继续监听
            }
        }
    }

    private void ParseOscPacket(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return;

        // 支持 OSC #bundle 复合包
        if (data.Length >= 16 && data[0] == (byte)'#')
        {
            int offset = 16; // "#bundle\0" (8) + timetag (8)
            while (offset + 4 <= data.Length)
            {
                int elemSize = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
                offset += 4;
                if (elemSize <= 0 || offset + elemSize > data.Length) break;
                ParseOscPacket(data.Slice(offset, elemSize));
                offset += elemSize;
            }
            return;
        }

        int addrEnd = data.IndexOf((byte)0);
        if (addrEnd <= 0) return;
        string address = Encoding.UTF8.GetString(data[..addrEnd]);

        // 实时探测官方协议信号；切模型时自动清理旧的在线设备
        if (string.Equals(address, "/avatar/change", StringComparison.Ordinal))
        {
            OfficialProtocolInspector.ClearLiveDetectedDevices();
        }
        else
        {
            OfficialProtocolInspector.TryRegisterFromLiveOscMessage(address);
        }

        int tagOffset = Align4(addrEnd + 1);
        if (tagOffset >= data.Length || data[tagOffset] != (byte)',') return;

        int tagEnd = data[tagOffset..].IndexOf((byte)0);
        if (tagEnd <= 1) return;
        ReadOnlySpan<byte> typeTags = data.Slice(tagOffset + 1, tagEnd - 1);
        int argOffset = Align4(tagOffset + tagEnd + 1);

        char firstTag = (char)typeTags[0];
        switch (firstTag)
        {
            case 'T':
                BoolParameterReceived?.Invoke(this, (address, true));
                break;
            case 'F':
                BoolParameterReceived?.Invoke(this, (address, false));
                break;
            case 'i':
                if (argOffset + 4 <= data.Length)
                {
                    int iv = BinaryPrimitives.ReadInt32BigEndian(data.Slice(argOffset, 4));
                    BoolParameterReceived?.Invoke(this, (address, iv != 0));
                }
                break;
            case 'f':
                if (argOffset + 4 <= data.Length)
                {
                    float fv = BinaryPrimitives.ReadSingleBigEndian(data.Slice(argOffset, 4));
                    BoolParameterReceived?.Invoke(this, (address, fv > 0.5f));
                }
                break;
        }
    }

    private static int GetPaddedStringLength(string text)
        => Align4(Encoding.UTF8.GetByteCount(text) + 1);

    private static void WritePaddedString(Span<byte> dest, string text)
    {
        dest.Clear();
        Encoding.UTF8.GetBytes(text, dest);
    }

    private static int Align4(int n) => (n + 3) & ~3;

    private void StopListening()
    {
        try { _rxCts?.Cancel(); } catch { }
        _rxCts?.Dispose();
        _rxCts = null;

        try { _rxClient?.Close(); } catch { }
        _rxClient?.Dispose();
        _rxClient = null;
        _listeningPort = -1;
    }

    public void Dispose()
    {
        StopListening();
        _txClient.Dispose();
    }
}