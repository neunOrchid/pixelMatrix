using System.Diagnostics;
using pixelMatrix.Driver.Protocol;
using pixelMatrix.Driver.Sources;
using pixelMatrix.Driver.Transport;

namespace pixelMatrix.Core;

public sealed class MatrixSession : IDisposable
{
    private readonly object _sync = new();
    private readonly MatrixBuffer _buffer;
    private readonly Queue<EncodedCommand> _packetQueue = new();

    private IPixelSource? _source;
    private ITransportChannel? _transport;
    private PeriodicTimer? _timer;
    private CancellationTokenSource? _runCts;

    private DirtyMask _txPendingMask = DirtyMask.Empty;
    private OscPacket? _inFlightPacket;
    private OscPacket? _busPendingPacket;

    private long _txSeq;
    private int _rxLastPolarity;
    private long _txPacketsTotal;
    private long _rxAcksTotal;
    private int _retransmitCount;
    private int _overwrittenCount;
    private int _parityErrorCount;

    private int _fedColumnsCount;
    private float _lastBusFloat;
    private byte _lastCode;

    private double _emaRttMs = 20.0;
    private int _adaptiveTimeoutMs = 60;
    private int _adaptiveClockMs = 15;

    public SessionState State { get; private set; } = SessionState.Idle;
    public WriteMode Mode { get; set; } = WriteMode.ScrollLeft;
    public bool UseGrayscaleFastPath { get; set; } = true;
    public bool LoopStream { get; set; } = true;
    public bool UseAckFlowControl { get; set; } = true;
    public bool UseAdaptiveClock { get; set; } = true;

    public int ManualTxIntervalMs { get; set; } = 15;
    public int ManualAckTimeoutMs { get; set; } = 60;

    public event Action<MatrixTelemetrySnapshot>? TelemetryUpdated;
    public event Action<string, string>? LogEmitted; // (channel: "TX"|"RX"|"SYS", message)

    public MatrixSession(int width = 16, int height = 10)
    {
        _buffer = new MatrixBuffer(width, height);
    }

    public void AttachSource(IPixelSource source)
    {
        lock (_sync)
        {
            _source = source;
            _source.Rebuild(_buffer.Width, _buffer.Height);
            ResetInternalState();
        }
        NotifyTelemetry();
    }

    public void AttachTransport(ITransportChannel transport)
    {
        lock (_sync)
        {
            if (_transport is not null)
            {
                _transport.PacketAcknowledged -= OnPacketAcknowledged;
                _transport.PacketDropped -= OnPacketDropped;
            }

            _transport = transport;
            _transport.PacketAcknowledged += OnPacketAcknowledged;
            _transport.PacketDropped += OnPacketDropped;
        }
    }

    public void Resize(int width, int height)
    {
        Stop();
        lock (_sync)
        {
            _buffer.Resize(width, height);
            _source?.Rebuild(_buffer.Width, _buffer.Height);
            ResetInternalState();
        }
        NotifyTelemetry();
    }

    public PixelLevel[] GetVramSnapshot()
    {
        lock (_sync)
        {
            return _buffer.SnapshotStrip();
        }
    }

    public MatrixTelemetrySnapshot GetTelemetrySnapshot()
    {
        lock (_sync)
        {
            return BuildTelemetryLocked();
        }
    }

    public async Task StartAsync()
    {
        if (State == SessionState.Running) return;

        if (_transport is not null && !_transport.IsConnected)
            await _transport.OpenAsync().ConfigureAwait(false);

        lock (_sync)
        {
            State = SessionState.Running;
            RecomputeAdaptiveClockLocked(_inFlightPacket?.RetryCount ?? 0);
            _runCts = new CancellationTokenSource();
        }

        NotifyTelemetry();
        _ = RunLoopAsync(_runCts.Token);
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        PeriodicTimer? timer;

        lock (_sync)
        {
            State = SessionState.Idle;
            cts = _runCts;
            _runCts = null;
            timer = _timer;
            _timer = null;
        }

        cts?.Cancel();
        cts?.Dispose();
        timer?.Dispose();
        NotifyTelemetry();
    }

    public async Task StepOnceAsync()
    {
        Stop();
        if (_transport is not null && !_transport.IsConnected)
            await _transport.OpenAsync().ConfigureAwait(false);

        await TransmitTickAsync(forceStep: true).ConfigureAwait(false);
    }

    public async Task SendReset000Async()
    {
        Stop();

        OscPacket resetPkt;
        lock (_sync)
        {
            ResetInternalState();
            _lastBusFloat = 0f;
            _lastCode = 0;

            resetPkt = new OscPacket
            {
                Sequence = 0,
                Polarity = 0,
                Code = 0,
                BusFloat = 0f,
                Description = "系统大复位 (000)",
                FirstSentTicks = Stopwatch.GetTimestamp(),
                LastSentTicks = Stopwatch.GetTimestamp()
            };
        }

        EmitLog("SYS", "TX [000] Float=0.0000f → 系统大复位");
        if (_transport is not null && _transport.IsConnected)
            await _transport.SendAsync(resetPkt).ConfigureAwait(false);

        NotifyTelemetry();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int currentInterval = Math.Max(2, UseAdaptiveClock ? _adaptiveClockMs : ManualTxIntervalMs);
        _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentInterval));

        try
        {
            while (await _timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await TransmitTickAsync(forceStep: false).ConfigureAwait(false);

                int desiredInterval = Math.Max(2, UseAdaptiveClock ? _adaptiveClockMs : ManualTxIntervalMs);
                if (Math.Abs(desiredInterval - currentInterval) >= 4)
                {
                    currentInterval = desiredInterval;
                    _timer.Dispose();
                    _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentInterval));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    private async Task TransmitTickAsync(bool forceStep)
    {
        OscPacket? packetToSend = null;
        bool isRetry = false;
        string? txLog = null;

        lock (_sync)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            int timeoutMs = UseAdaptiveClock ? _adaptiveTimeoutMs : Math.Max(15, ManualAckTimeoutMs);

            if (UseAckFlowControl && _inFlightPacket is not null)
            {
                double elapsedMs = Stopwatch.GetElapsedTime(_inFlightPacket.LastSentTicks, nowTicks).TotalMilliseconds;
                if (!forceStep && elapsedMs < timeoutMs)
                    return;

                _inFlightPacket.RetryCount++;
                _inFlightPacket.LastSentTicks = nowTicks;
                _txPacketsTotal++;
                _retransmitCount++;
                RecomputeAdaptiveClockLocked(_inFlightPacket.RetryCount);

                _busPendingPacket = _inFlightPacket;
                packetToSend = _inFlightPacket;
                isRetry = true;
                txLog = $"RETRY #{packetToSend.Sequence} [{packetToSend.SignChar}{packetToSend.Code:D3}] (第{packetToSend.RetryCount}次) → {packetToSend.Description}";
            }
            else
            {
                if (_packetQueue.Count == 0 && !EnqueueNextColumnLocked())
                    return;

                var cmd = _packetQueue.Dequeue();
                _txSeq++;
                _txPacketsTotal++;
                RecomputeAdaptiveClockLocked(0);

                float busFloat = OscFrameCodec.EncodeBusFloat(cmd.Code, _txSeq, out int polarity);
                _lastBusFloat = busFloat;
                _lastCode = cmd.Code;

                if (_busPendingPacket is not null)
                {
                    _overwrittenCount++;
                    EmitLog("SYS", $"⚠ 盲发总线顶包覆盖! 上一包 #{_busPendingPacket.Sequence} 未采样即被覆盖");
                }

                packetToSend = new OscPacket
                {
                    Sequence = _txSeq,
                    Polarity = polarity,
                    Code = cmd.Code,
                    BusFloat = busFloat,
                    Description = cmd.Description,
                    FirstSentTicks = nowTicks,
                    LastSentTicks = nowTicks
                };

                _busPendingPacket = packetToSend;
                _inFlightPacket = packetToSend;
                txLog = $"TX #{packetToSend.Sequence} [{packetToSend.SignChar}{packetToSend.Code:D3}] Float={busFloat:+0.0000;-0.0000;0.0000}f → {packetToSend.Description}";
            }
        }

        if (txLog is not null)
            EmitLog(isRetry ? "SYS" : "TX", txLog);

        if (packetToSend is not null && _transport is not null)
            await _transport.SendAsync(packetToSend).ConfigureAwait(false);

        NotifyTelemetry();
    }

    private void OnPacketAcknowledged(OscPacket pkt, int attemptSnapshot)
    {
        MatrixApplyResult applyResult;
        double rttMs;
        bool parityError = false;

        lock (_sync)
        {
            if (_busPendingPacket != pkt || pkt.RetryCount != attemptSnapshot)
                return;

            _busPendingPacket = null;
            if (_inFlightPacket == pkt)
                _inFlightPacket = null;

            rttMs = Stopwatch.GetElapsedTime(pkt.FirstSentTicks).TotalMilliseconds;
            double clampedRtt = Math.Clamp(rttMs, 1.0, 3000.0);
            _emaRttMs = (_emaRttMs * 0.72) + (clampedRtt * 0.28);
            RecomputeAdaptiveClockLocked(0);

            _rxAcksTotal++;

            if (pkt.Code != 0 && _rxLastPolarity != 0 && pkt.Polarity == _rxLastPolarity)
            {
                _parityErrorCount++;
                parityError = true;
            }
            _rxLastPolarity = pkt.Code == 0 ? 0 : pkt.Polarity;

            applyResult = _buffer.ApplyCode(pkt.Code);
        }

        string parityNote = parityError ? " [极性同向! 检测到中间丢包]" : "";
        EmitLog("RX", $"ACK #{pkt.Sequence} ({Math.Round(rttMs)}ms) → {applyResult.Description}{parityNote}");
        NotifyTelemetry();
    }

    private void OnPacketDropped(OscPacket pkt, string reason)
    {
        lock (_sync)
        {
            if (_busPendingPacket == pkt)
                _busPendingPacket = null;
        }

        EmitLog("RX", $"DROP #{pkt.Sequence} [{pkt.SignChar}{pkt.Code:D3}] {reason}");
        NotifyTelemetry();
    }

    private bool EnqueueNextColumnLocked()
    {
        if (_source is null || _source.SourceWidth <= 0)
            return false;

        if (_fedColumnsCount >= _source.SourceWidth)
        {
            if (LoopStream)
            {
                _fedColumnsCount = 0;
            }
            else
            {
                State = SessionState.Idle;
                return false;
            }
        }

        int sw = _buffer.Width;
        int sh = _buffer.Height;
        int targetColIndexC;
        int sourceColIndex;
        bool isFirstStaticColumn = false;

        if (Mode == WriteMode.ScrollLeft)
        {
            sourceColIndex = _fedColumnsCount;
            targetColIndexC = 0;
        }
        else
        {
            targetColIndexC = _fedColumnsCount % sw;
            sourceColIndex = (sw - 1) - targetColIndexC;
            isFirstStaticColumn = (_fedColumnsCount == 0);
        }

        _fedColumnsCount++;

        PixelLevel[] targetCol = _source.GetColumn(Math.Clamp(sourceColIndex, 0, _source.SourceWidth - 1));
        PixelLevel[] baseCol = Mode == WriteMode.ScrollLeft
            ? Enumerable.Repeat(PixelLevel.Black, sh).ToArray()
            : _buffer.SnapshotColumn(targetColIndexC);

        var encoded = OscFrameCodec.EncodeColumn(
            targetCol,
            baseCol,
            Mode,
            targetColIndexC,
            sourceColIndex,
            sw,
            isFirstStaticColumn,
            UseGrayscaleFastPath,
            ref _txPendingMask);

        foreach (var cmd in encoded)
            _packetQueue.Enqueue(cmd);

        return _packetQueue.Count > 0;
    }

    private void RecomputeAdaptiveClockLocked(int retryCount)
    {
        int manualTo = Math.Max(15, ManualAckTimeoutMs);
        int manualClk = Math.Max(2, ManualTxIntervalMs);

        if (!UseAdaptiveClock)
        {
            _adaptiveTimeoutMs = manualTo;
            _adaptiveClockMs = manualClk;
            return;
        }

        double rawTo = Math.Max(manualTo, Math.Round(_emaRttMs * 2.4 + 30.0));
        double backoff = Math.Min(4.0, Math.Pow(1.45, Math.Max(0, retryCount)));
        _adaptiveTimeoutMs = Math.Clamp((int)Math.Round(rawTo * backoff), 25, 1800);

        int targetClk = Math.Clamp((int)Math.Round(_emaRttMs * 0.65 + (retryCount > 0 ? 25 : 4)), manualClk, 300);
        _adaptiveClockMs = targetClk;
    }

    private void ResetInternalState()
    {
        _buffer.Reset();
        _packetQueue.Clear();
        _txPendingMask = DirtyMask.Empty;
        _inFlightPacket = null;
        _busPendingPacket = null;
        _txSeq = 0;
        _rxLastPolarity = 0;
        _fedColumnsCount = 0;
        _retransmitCount = 0;
        _overwrittenCount = 0;
        _parityErrorCount = 0;
    }

    private MatrixTelemetrySnapshot BuildTelemetryLocked() =>
        new(
            State,
            _buffer.Width,
            _buffer.Height,
            _buffer.Cursor,
            _buffer.Cursor / _buffer.Height,
            _buffer.Cursor % _buffer.Height,
            _buffer.Mask,
            _buffer.CurrentWriteMode,
            _txPacketsTotal,
            _rxAcksTotal,
            _retransmitCount,
            _overwrittenCount,
            _parityErrorCount,
            _emaRttMs,
            _adaptiveTimeoutMs,
            _adaptiveClockMs,
            _packetQueue.Count,
            _fedColumnsCount,
            _source?.SourceWidth ?? 0,
            _lastBusFloat,
            _lastCode);

    private void NotifyTelemetry() => TelemetryUpdated?.Invoke(GetTelemetrySnapshot());
    private void EmitLog(string channel, string message) => LogEmitted?.Invoke(channel, message);

    public void Dispose()
    {
        Stop();
        if (_transport is not null)
        {
            _transport.PacketAcknowledged -= OnPacketAcknowledged;
            _transport.PacketDropped -= OnPacketDropped;
            _transport.Dispose();
        }
    }
}