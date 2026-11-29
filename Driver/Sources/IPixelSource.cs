using pixelMatrix.Core;

namespace pixelMatrix.Driver.Sources;

/// <summary>
/// 像素数据源抽象（文本滚动带、图像裁切量化、测试彩条均实现此接口）。
/// 约定：columnIndex = 0 为视觉最左列，向右递增至 SourceWidth - 1。
/// </summary>
public interface IPixelSource
{
    string Name { get; }
    int SourceWidth { get; }
    int Height { get; }

    void Rebuild(int screenWidth, int screenHeight);
    PixelLevel[] GetColumn(int columnIndex);
}

/// <summary>
/// 内置测试彩条数据源，方便无外部素材时直接驱动 Dashboard 联调。
/// </summary>
public sealed class TestPatternSource : IPixelSource
{
    private PixelLevel[][] _columns = [];

    public string Name => "内置彩虹测试源";
    public int SourceWidth => _columns.Length;
    public int Height { get; private set; }

    public void Rebuild(int screenWidth, int screenHeight)
    {
        Height = screenHeight;
        int totalCols = Math.Max(screenWidth * 2, 16);
        _columns = new PixelLevel[totalCols][];

        for (int x = 0; x < totalCols; x++)
        {
            var col = new PixelLevel[screenHeight];
            for (int y = 0; y < screenHeight; y++)
            {
                byte r = PixelLevel.ClampLevel(((x + y) % 20) + 1);
                byte g = PixelLevel.ClampLevel(((x * 2 + 7) % 20) + 1);
                byte b = PixelLevel.ClampLevel(((y * 3 + 5) % 20) + 1);
                col[y] = new PixelLevel(r, g, b);
            }
            _columns[x] = col;
        }
    }

    public PixelLevel[] GetColumn(int columnIndex)
    {
        if (_columns.Length == 0) return [];
        int safe = Math.Clamp(columnIndex, 0, _columns.Length - 1);
        return _columns[safe];
    }
}