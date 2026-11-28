using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace pixelMatrix.UI.Icons;

public partial class MatrixZeroIcon : UserControl
{
    public static readonly DependencyProperty AccentBrushProperty =
        DependencyProperty.Register(
            nameof(AccentBrush),
            typeof(Brush),
            typeof(MatrixZeroIcon),
            new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x6D, 0x28, 0xD9)), OnAccentBrushChanged));

    public static readonly DependencyProperty GlyphBrushProperty =
        DependencyProperty.Register(
            nameof(GlyphBrush),
            typeof(Brush),
            typeof(MatrixZeroIcon),
            new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE7)), OnGlyphBrushChanged));

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush GlyphBrush
    {
        get => (Brush)GetValue(GlyphBrushProperty);
        set => SetValue(GlyphBrushProperty, value);
    }

    public MatrixZeroIcon()
    {
        InitializeComponent();
        SizeChanged += (_, _) => RecalculateGlyphSize();
        Loaded += (_, _) => RecalculateGlyphSize();
    }

    private static void OnAccentBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MatrixZeroIcon icon && e.NewValue is Brush brush)
        {
            icon.FrameBorder.BorderBrush = brush;
        }
    }

    private static void OnGlyphBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MatrixZeroIcon icon && e.NewValue is Brush brush)
        {
            icon.ZeroGlyph.Foreground = brush;
        }
    }

    private void RecalculateGlyphSize()
    {
        double edge = ActualWidth > 0 && ActualHeight > 0
            ? System.Math.Min(ActualWidth, ActualHeight)
            : System.Math.Min(Width, Height);

        if (edge <= 0) return;

        // 随方框边长按比例缩放数字 "0"，小尺寸下依然保持饱满易认
        ZeroGlyph.FontSize = System.Math.Max(9, edge * 0.62);
    }
}