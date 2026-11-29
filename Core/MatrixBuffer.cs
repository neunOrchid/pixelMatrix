namespace pixelMatrix.Core;

/// <summary>
/// 模型端一维线性灯带显存与状态机（严格对齐 v2.3 规范）：
/// - 右上角为 Cursor = 0（c = 0, r = 0）
/// - Index = c * Height + r，c 从右往左递增，r 从上往下递增
/// - 屏幕物理 X 坐标 screenX = (Width - 1) - c
/// </summary>
public sealed class MatrixBuffer
{
    private PixelLevel[] _strip;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int TotalCells => Width * Height;

    public int Cursor { get; private set; }
    public DirtyMask Mask { get; private set; }
    public WriteMode CurrentWriteMode { get; private set; } = WriteMode.Static;

    public int? LastJumpStart { get; private set; }
    public int LastJumpCount { get; private set; }

    public MatrixBuffer(int width = 16, int height = 10)
    {
        Width = Math.Clamp(width, 2, 64);
        Height = Math.Clamp(height, 2, 64);
        _strip = new PixelLevel[Width * Height];
        Reset();
    }

    public void Resize(int width, int height)
    {
        Width = Math.Clamp(width, 2, 64);
        Height = Math.Clamp(height, 2, 64);
        _strip = new PixelLevel[Width * Height];
        Reset();
    }

    public void Reset()
    {
        Array.Fill(_strip, PixelLevel.Black);
        Cursor = 0;
        Mask = DirtyMask.Empty;
        CurrentWriteMode = WriteMode.Static;
        LastJumpStart = null;
        LastJumpCount = 0;
    }

    public PixelLevel GetByLinearIndex(int index)
    {
        if (TotalCells == 0) return PixelLevel.Black;
        int safe = ((index % TotalCells) + TotalCells) % TotalCells;
        return _strip[safe];
    }

    public PixelLevel GetByColRow(int c, int r) => _strip[c * Height + r];

    public PixelLevel GetByScreenCoord(int screenX, int screenY)
    {
        int c = (Width - 1) - screenX;
        return _strip[c * Height + screenY];
    }

    public PixelLevel[] SnapshotColumn(int c)
    {
        var col = new PixelLevel[Height];
        int offset = c * Height;
        Array.Copy(_strip, offset, col, 0, Height);
        return col;
    }

    public PixelLevel[] SnapshotStrip()
    {
        var copy = new PixelLevel[_strip.Length];
        Array.Copy(_strip, copy, _strip.Length);
        return copy;
    }

    public MatrixApplyResult ApplyCode(byte code)
    {
        int total = TotalCells;
        int before = Cursor;
        int moved = 0;
        LastJumpStart = null;
        LastJumpCount = 0;

        string desc;

        if (code == 0)
        {
            Reset();
            return new MatrixApplyResult(before, 0, 0, "000 系统大复位: 显存清空, Cursor=0, 掩码归零, 模式126");
        }

        if (code <= 20)
        {
            bool implicitStep = false;
            if (Mask.R)
            {
                AdvanceCursor(1, total);
                Mask = DirtyMask.Empty;
                moved++;
                implicitStep = true;
            }
            _strip[Cursor] = _strip[Cursor] with { R = code };
            Mask = Mask with { R = true };
            desc = $"{(implicitStep ? "冲突进格→" : "")}{CoordLabel(Cursor)}.R←{code} Mask={Mask}";
        }
        else if (code <= 40)
        {
            byte gVal = (byte)(code - 20);
            bool implicitStep = false;
            if (Mask.G)
            {
                AdvanceCursor(1, total);
                Mask = DirtyMask.Empty;
                moved++;
                implicitStep = true;
            }
            _strip[Cursor] = _strip[Cursor] with { G = gVal };
            Mask = Mask with { G = true };
            desc = $"{(implicitStep ? "冲突进格→" : "")}{CoordLabel(Cursor)}.G←{gVal} Mask={Mask}";
        }
        else if (code <= 60)
        {
            byte bVal = (byte)(code - 40);
            bool implicitStep = false;
            if (Mask.B)
            {
                AdvanceCursor(1, total);
                Mask = DirtyMask.Empty;
                moved++;
                implicitStep = true;
            }
            _strip[Cursor] = _strip[Cursor] with { B = bVal };
            Mask = Mask with { B = true };
            desc = $"{(implicitStep ? "冲突进格→" : "")}{CoordLabel(Cursor)}.B←{bVal} Mask={Mask}";
        }
        else if (code <= 80)
        {
            byte gray = (byte)(code - 60);
            bool settled = SettleMaskIfDirty(total, ref moved);
            int targetPos = Cursor;
            _strip[targetPos] = new PixelLevel(gray, gray, gray);
            AdvanceCursor(1, total);
            Mask = DirtyMask.Empty;
            moved++;
            desc = $"{(settled ? "结算上格→" : "")}{CoordLabel(targetPos)}←灰阶({gray}), 自动进格→{CoordLabel(Cursor)}";
        }
        else if (code is >= 81 and <= 85)
        {
            int step = code switch
            {
                81 => 1,
                82 => 2,
                83 => 3,
                84 => 5,
                85 => 10,
                _ => 0
            };
            bool settled = SettleMaskIfDirty(total, ref moved);
            int jumpStart = Cursor;
            AdvanceCursor(step, total);
            moved += step;
            if (step > 1)
            {
                LastJumpStart = jumpStart;
                LastJumpCount = step;
            }
            desc = $"{(settled ? "结算上格+" : "")}Step+{step} → {CoordLabel(Cursor)}";
        }
        else if (code == (byte)WriteMode.Static)
        {
            bool settled = SettleMaskIfDirty(total, ref moved);
            CurrentWriteMode = WriteMode.Static;
            desc = $"{(settled ? "结算上格→" : "")}模式126 (常规静态光栅写入, {CoordLabel(Cursor)})";
        }
        else if (code == (byte)WriteMode.ScrollLeft)
        {
            SettleMaskIfDirty(total, ref moved);
            CurrentWriteMode = WriteMode.ScrollLeft;

            // 整屏左移：原 c=0..W-2 搬至 c=1..W-1，最左列 c=W-1 顶出，最右列 c=0 清黑
            for (int c = Width - 1; c >= 1; c--)
            {
                Array.Copy(_strip, (c - 1) * Height, _strip, c * Height, Height);
            }
            Array.Fill(_strip, PixelLevel.Black, 0, Height);

            Cursor = 0;
            Mask = DirtyMask.Empty;
            moved = 1;
            desc = $"127 左移滚动: 最左列c={Width - 1}顶出, 最右列c=0清黑, Cursor=0";
        }
        else
        {
            desc = $"未定义码字 {code:D3}";
        }

        return new MatrixApplyResult(before, Cursor, moved, desc);
    }

    private bool SettleMaskIfDirty(int total, ref int moved)
    {
        if (!Mask.HasAny) return false;
        AdvanceCursor(1, total);
        Mask = DirtyMask.Empty;
        moved++;
        return true;
    }

    private void AdvanceCursor(int steps, int total)
    {
        if (total <= 0) return;
        Cursor = ((Cursor + steps) % total + total) % total;
    }

    private string CoordLabel(int cur) => $"Idx={cur}(c={cur / Height},r={cur % Height})";
}