using System;
using System.Threading;
using System.Threading.Tasks;
using pixelMatrix.Core;

namespace pixelMatrix.Driver.Transport;

public interface ITransportChannel : IDisposable
{
    string Name { get; }
    bool IsConnected { get; }

    /// <summary>
    /// 收到对端回执（或模型端采样完成）时触发。
    /// </summary>
    event Action<OscPacket, int>? PacketAcknowledged;

    /// <summary>
    /// 链路发生丢包或传输异常时触发。
    /// </summary>
    event Action<OscPacket, string>? PacketDropped;

    Task OpenAsync(CancellationToken ct = default);
    Task CloseAsync(CancellationToken ct = default);
    ValueTask SendAsync(OscPacket packet, CancellationToken ct = default);
}

/// <summary>
/// 本地环回仿真传输通道（支持配置模拟延迟与丢包率，用于无真实 OSC 目标时联调）。
/// </summary>
public sealed class LoopbackSimTransport : ITransportChannel
{
    private CancellationTokenSource? _cts;

    public string Name => "Loopback OSC 仿真通道";
    public bool IsConnected { get; private set; }

    public int SimulatedLatencyMs { get; set; } = 15;
    public int DropRatePercent { get; set; } = 0;

    public event Action<OscPacket, int>? PacketAcknowledged;
    public event Action<OscPacket, string>? PacketDropped;

    public Task OpenAsync(CancellationToken ct = default)
    {
        _cts = new CancellationTokenSource();
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken ct = default)
    {
        IsConnected = false;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        return Task.CompletedTask;
    }

    public ValueTask SendAsync(OscPacket packet, CancellationToken ct = default)
    {
        if (!IsConnected || _cts is null)
            return ValueTask.CompletedTask;

        int attemptSnapshot = packet.RetryCount;
        int delay = Math.Max(0, SimulatedLatencyMs);
        int dropPct = Math.Clamp(DropRatePercent, 0, 90);
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > 0)
                    await Task.Delay(delay, token).ConfigureAwait(false);

                if (token.IsCancellationRequested) return;

                if (dropPct > 0 && Random.Shared.NextDouble() * 100.0 < dropPct)
                {
                    PacketDropped?.Invoke(packet, "模拟链路丢包（未采样）");
                    return;
                }

                PacketAcknowledged?.Invoke(packet, attemptSnapshot);
            }
            catch (OperationCanceledException)
            {
                // 正常关闭忽略
            }
        }, token);

        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        IsConnected = false;
    }
}