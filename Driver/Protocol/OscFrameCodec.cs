using pixelMatrix.Core;

namespace pixelMatrix.Driver.Protocol;

/// <summary>
/// v2.3 协议编码器：
/// - 负责单列像素到 000..127 指令队列的打包（支持灰阶快传、掩码冲突隐式进格、多级步进）
/// - 负责奇偶极性与 ±(code / 127.0f) 总线浮点编解码
/// </summary>
public static class OscFrameCodec
{
    private static readonly (int Step, byte Code, string Label)[] StepTable =
    [
        (10, 85, "Step +10"),
        (5,  84, "Step +5"),
        (3,  83, "Step +3"),
        (2,  82, "Step +2"),
        (1,  81, "Step +1")
    ];

    public static float EncodeBusFloat(byte code, long sequence, out int polarity)
    {
        if (code == 0)
        {
            polarity = 0;
            return 0f;
        }

        polarity = (sequence % 2 == 1) ? 1 : -1;
        return polarity * (code / 127.0f);
    }

    public static (byte Code, int Polarity) DecodeBusFloat(float busFloat)
    {
        if (MathF.Abs(busFloat) < 1e-6f)
            return (0, 0);

        int polarity = busFloat > 0 ? 1 : -1;
        byte code = (byte)Math.Clamp((int)MathF.Round(MathF.Abs(busFloat) * 127.0f), 0, 127);
        return (code, polarity);
    }

    public static List<EncodedCommand> EncodeColumn(
        ReadOnlySpan<PixelLevel> targetCol,
        ReadOnlySpan<PixelLevel> currentBaseCol,
        WriteMode mode,
        int targetColIndexC,
        int sourceColIndex,
        int screenWidth,
        bool isFirstStaticColumn,
        bool useGrayscaleFastPath,
        ref DirtyMask txPendingMask)
    {
        int sh = targetCol.Length;
        var commands = new List<EncodedCommand>(sh * 3 + 2);

        if (mode == WriteMode.ScrollLeft)
        {
            commands.Add(new EncodedCommand(
                127,
                0,
                $"127 左移滚动 (c=0清黑待写源列[{sourceColIndex}], Cursor→0)"));
            txPendingMask = DirtyMask.Empty;
        }
        else if (targetColIndexC == 0 && isFirstStaticColumn)
        {
            commands.Add(new EncodedCommand(
                126,
                0,
                $"126 常规静止模式 (光栅自右上角 Cursor=0 [c=0→{screenWidth - 1}] 扫屏)"));
            txPendingMask = DirtyMask.Empty;
        }

        int r = 0;
        while (r < sh)
        {
            int skipRun = 0;
            while (r + skipRun < sh && targetCol[r + skipRun] == currentBaseCol[r + skipRun])
            {
                skipRun++;
            }

            if (skipRun > 0)
            {
                // 127 模式下本列尾部全黑无需跳空，下一列会直接发 127 重置 Cursor=0
                if (mode == WriteMode.ScrollLeft && r + skipRun == sh)
                    break;

                int rem = skipRun;
                int startR = r;
                int endR = r + skipRun;

                foreach (var (step, code, label) in StepTable)
                {
                    while (rem >= step)
                    {
                        string settleNote = txPendingMask.HasAny ? " (含结算上格+1)" : "";
                        commands.Add(new EncodedCommand(
                            code,
                            step,
                            $"{label}{settleNote} → r={endR} (c={targetColIndexC}, 跳过 r:{startR}..{endR - 1})"));
                        txPendingMask = DirtyMask.Empty;
                        rem -= step;
                    }
                }

                r = endR;
                continue;
            }

            PixelLevel dst = targetCol[r];
            PixelLevel cur = currentBaseCol[r];

            if (useGrayscaleFastPath && dst.IsGrayscale)
            {
                commands.Add(new EncodedCommand(
                    (byte)(60 + dst.R),
                    0,
                    $"灰阶直写 Gray={dst.R} (c={targetColIndexC}, r={r}, 写完自动Cursor++)"));
                txPendingMask = DirtyMask.Empty;
                r++;
                continue;
            }

            var channels = new List<(char Key, byte Code, string Label)>(3);
            if (dst.R != cur.R) channels.Add(('r', dst.R, $"R={dst.R}"));
            if (dst.G != cur.G) channels.Add(('g', (byte)(20 + dst.G), $"G={dst.G}"));
            if (dst.B != cur.B) channels.Add(('b', (byte)(40 + dst.B), $"B={dst.B}"));

            bool hadPending = txPendingMask.HasAny;
            if (hadPending)
            {
                int conflictIdx = -1;
                for (int i = 0; i < channels.Count; i++)
                {
                    if (txPendingMask.IsChannelDirty(channels[i].Key))
                    {
                        conflictIdx = i;
                        break;
                    }
                }

                if (conflictIdx > 0)
                {
                    var hit = channels[conflictIdx];
                    channels.RemoveAt(conflictIdx);
                    channels.Insert(0, hit);
                }
                else if (conflictIdx == -1)
                {
                    // 无交集时前置一个上一格脏通道的本格目标值，安全触发隐式 Cursor++（严禁发 081）
                    if (txPendingMask.R) channels.Insert(0, ('r', dst.R, $"R={dst.R}(触发进格)"));
                    else if (txPendingMask.G) channels.Insert(0, ('g', (byte)(20 + dst.G), $"G={dst.G}(触发进格)"));
                    else if (txPendingMask.B) channels.Insert(0, ('b', (byte)(40 + dst.B), $"B={dst.B}(触发进格)"));
                }
            }

            bool nr = false, ng = false, nb = false;
            for (int i = 0; i < channels.Count; i++)
            {
                var ch = channels[i];
                string implicitNote = (i == 0 && hadPending) ? " [冲突触发隐式Cursor++]" : "";
                commands.Add(new EncodedCommand(
                    ch.Code,
                    0,
                    $"通道 {ch.Label} (c={targetColIndexC}, r={r}){implicitNote}"));

                if (ch.Key == 'r') nr = true;
                else if (ch.Key == 'g') ng = true;
                else if (ch.Key == 'b') nb = true;
            }

            txPendingMask = new DirtyMask(nr, ng, nb);
            r++;
        }

        return commands;
    }
}