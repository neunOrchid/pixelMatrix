namespace pixelMatrix.Core;

/// <summary>
/// 20 级量化像素（每通道值域 1..20，1 为黑，20 为满亮度）。
/// </summary>
public readonly record struct PixelLevel(byte R, byte G, byte B)
{
    public static PixelLevel Black => new(1, 1, 1);

    public bool IsGrayscale => R == G && G == B;

    public static byte ClampLevel(int lv) => (byte)Math.Clamp(lv, 1, 20);

    public static PixelLevel FromRgb24(byte r8, byte g8, byte b8) =>
        new(
            ClampLevel((int)Math.Round(r8 * 19.0 / 255.0) + 1),
            ClampLevel((int)Math.Round(g8 * 19.0 / 255.0) + 1),
            ClampLevel((int)Math.Round(b8 * 19.0 / 255.0) + 1));

    public (byte R8, byte G8, byte B8) ToRgb24() =>
        (
            (byte)Math.Round((R - 1) * 255.0 / 19.0),
            (byte)Math.Round((G - 1) * 255.0 / 19.0),
            (byte)Math.Round((B - 1) * 255.0 / 19.0)
        );
}

/// <summary>
/// 三通道脏掩码，用于控制同格写入与冲突隐式进格。
/// </summary>
public readonly record struct DirtyMask(bool R, bool G, bool B)
{
    public static DirtyMask Empty => default;
    public bool HasAny => R || G || B;

    public bool IsChannelDirty(char channelKey) => channelKey switch
    {
        'r' => R,
        'g' => G,
        'b' => B,
        _ => false
    };

    public override string ToString() => $"({(R ? 1 : 0)},{(G ? 1 : 0)},{(B ? 1 : 0)})";
}

public enum WriteMode : byte
{
    Static = 126,
    ScrollLeft = 127
}

public enum SessionState
{
    Idle,
    Running,
    Error
}

public readonly record struct EncodedCommand(byte Code, int Step, string Description);

public sealed class OscPacket
{
    public required long Sequence { get; init; }
    public required int Polarity { get; init; } // +1 奇数包, -1 偶数包, 0 复位
    public required byte Code { get; init; }
    public required float BusFloat { get; init; }
    public required string Description { get; init; }
    public long FirstSentTicks { get; init; }
    public long LastSentTicks { get; set; }
    public int RetryCount { get; set; }

    public string SignChar => Polarity >= 0 ? "+" : "-";
}

public readonly record struct MatrixApplyResult(
    int BeforeCursor,
    int AfterCursor,
    int MovedPixels,
    string Description);

public readonly record struct MatrixTelemetrySnapshot(
    SessionState State,
    int Width,
    int Height,
    int Cursor,
    int CursorCol,
    int CursorRow,
    DirtyMask Mask,
    WriteMode Mode,
    long TxPacketsTotal,
    long RxAcksTotal,
    int RetransmitCount,
    int OverwrittenCount,
    int ParityErrorCount,
    double EmaRttMs,
    int AdaptiveTimeoutMs,
    int AdaptiveClockMs,
    int PendingQueueCount,
    int FedColumns,
    int TotalSourceColumns,
    float LastBusFloat,
    byte LastCode);