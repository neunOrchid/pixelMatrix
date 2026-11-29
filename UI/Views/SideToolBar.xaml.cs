using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using pixelMatrix.UI.Animations;

namespace pixelMatrix.UI.Bars;

public enum ToolBarTarget
{
    Dashboard,
    Device,
    Settings
}

public partial class SideToolBar : UserControl
{
    private static readonly Brush ActiveForeground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush InactiveForeground = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x9A));

    public event EventHandler<ToolBarTarget>? NavigationRequested;
    public BackdropMotionController? BackdropMotion { get; set; }

    public SideToolBar()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UpdateVisualStates(GetActiveButton());
            MoveCursorTo(GetActiveButton(), animate: false);
        };
    }

    public void Select(ToolBarTarget target)
    {
        switch (target)
        {
            case ToolBarTarget.Dashboard:
                BtnDashboard.IsChecked = true;
                break;
            case ToolBarTarget.Device:
                BtnDevice.IsChecked = true;
                break;
            case ToolBarTarget.Settings:
                BtnSettings.IsChecked = true;
                break;
        }
    }

    private RadioButton GetActiveButton()
    {
        if (BtnDevice?.IsChecked == true) return BtnDevice;
        if (BtnSettings?.IsChecked == true) return BtnSettings;
        return BtnDashboard;
    }

    private void UpdateVisualStates(RadioButton activeButton)
    {
        // XAML 初始化阶段 IsChecked="True" 可能早于后续命名元素实例化，做空值保护避免 NullReferenceException
        if (IconDashboard == null || LabelDashboard == null ||
            IconDevice == null || LabelDevice == null ||
            IconSettings == null || LabelSettings == null)
        {
            return;
        }

        bool dashActive = activeButton == BtnDashboard;
        bool devActive = activeButton == BtnDevice;
        bool setActive = activeButton == BtnSettings;

        IconDashboard.Foreground = dashActive ? ActiveForeground : InactiveForeground;
        LabelDashboard.Foreground = dashActive ? ActiveForeground : InactiveForeground;

        IconDevice.Foreground = devActive ? ActiveForeground : InactiveForeground;
        LabelDevice.Foreground = devActive ? ActiveForeground : InactiveForeground;

        IconSettings.Foreground = setActive ? ActiveForeground : InactiveForeground;
        LabelSettings.Foreground = setActive ? ActiveForeground : InactiveForeground;
    }

    private void MoveCursorTo(RadioButton? targetButton, bool animate)
    {
        if (targetButton == null || !targetButton.IsLoaded || !BarLayoutGrid.IsLoaded)
            return;

        Point topLeft = targetButton.TranslatePoint(new Point(0, 0), BarLayoutGrid);
        double targetY = topLeft.Y;

        if (!animate)
        {
            CursorTransform.BeginAnimation(TranslateTransform.YProperty, null);
            CursorTransform.Y = targetY;
            return;
        }

        var animation = new DoubleAnimation
        {
            To = targetY,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        CursorTransform.BeginAnimation(TranslateTransform.YProperty, animation);
    }

    private void NavItem_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb)
        {
            UpdateVisualStates(rb);
            MoveCursorTo(rb, animate: true);
        }

        if (sender == BtnDashboard)
        {
            BackdropMotion?.TransitionTo(ToolBarTarget.Dashboard);
            NavigationRequested?.Invoke(this, ToolBarTarget.Dashboard);
        }
        else if (sender == BtnDevice)
        {
            BackdropMotion?.TransitionTo(ToolBarTarget.Device);
            NavigationRequested?.Invoke(this, ToolBarTarget.Device);
        }
        else if (sender == BtnSettings)
        {
            BackdropMotion?.TransitionTo(ToolBarTarget.Settings);
            NavigationRequested?.Invoke(this, ToolBarTarget.Settings);
        }
    }
}