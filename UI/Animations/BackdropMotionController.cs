using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using pixelMatrix.UI.Bars;

namespace pixelMatrix.UI.Animations;

public readonly record struct BackdropPose(
    double Scale,
    double OffsetX,
    double OffsetY,
    double Opacity = 1.0);

public readonly record struct ElementPose(
    double OffsetX,
    double OffsetY,
    double Scale = 1.0,
    double Opacity = 1.0);

/// <summary>
/// 独立背景底纹空间变换控制器：
/// - 默认自动遍历 DecorCanvas 所有子元素生成差异化视差位移与微缩放
/// - 切换到 Device 时自动将左上角元素下移避让 '+' 格子区域
/// - 支持按元素实例、x:Name 或索引为任意元素单独覆盖指定页面的精确动作姿态
/// </summary>
public sealed class BackdropMotionController
{
    private sealed class ChildMotionTrack
    {
        public required int Index { get; init; }
        public required FrameworkElement Element { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required Dictionary<ToolBarTarget, ElementPose> Poses { get; init; }
    }

    private readonly Panel _rootCanvas;
    private readonly ScaleTransform _rootScale;
    private readonly TranslateTransform _rootTranslate;
    private readonly Dictionary<ToolBarTarget, BackdropPose> _rootPresets;
    private readonly List<ChildMotionTrack> _childTracks = [];

    public TimeSpan TransitionDuration { get; set; } = TimeSpan.FromMilliseconds(360);
    public IEasingFunction EasingFunction { get; set; } = new CubicEase { EasingMode = EasingMode.EaseOut };

    public BackdropMotionController(Panel rootCanvas)
    {
        _rootCanvas = rootCanvas ?? throw new ArgumentNullException(nameof(rootCanvas));
        _rootCanvas.RenderTransformOrigin = new Point(0.5, 0.5);

        _rootScale = new ScaleTransform(1.0, 1.0);
        _rootTranslate = new TranslateTransform(0.0, 0.0);

        var rootGroup = new TransformGroup();
        rootGroup.Children.Add(_rootScale);
        rootGroup.Children.Add(_rootTranslate);
        _rootCanvas.RenderTransform = rootGroup;

        _rootPresets = new Dictionary<ToolBarTarget, BackdropPose>
        {
            [ToolBarTarget.Dashboard] = new BackdropPose(Scale: 1.0, OffsetX: 0, OffsetY: 0, Opacity: 1.0),
            [ToolBarTarget.Device] = new BackdropPose(Scale: 0.90, OffsetX: 70, OffsetY: 28, Opacity: 0.78),
            [ToolBarTarget.Settings] = new BackdropPose(Scale: 1.14, OffsetX: -95, OffsetY: -40, Opacity: 0.88)
        };

        BuildPerElementTracks();
    }

    public void SetRootPose(ToolBarTarget target, BackdropPose pose)
    {
        _rootPresets[target] = pose;
    }

    public void SetElementPose(FrameworkElement element, ToolBarTarget target, ElementPose pose)
    {
        var track = _childTracks.Find(t => ReferenceEquals(t.Element, element));
        if (track is not null)
        {
            track.Poses[target] = pose;
        }
    }

    public void SetElementPose(string elementName, ToolBarTarget target, ElementPose pose)
    {
        var track = _childTracks.Find(t => string.Equals(t.Element.Name, elementName, StringComparison.Ordinal));
        if (track is not null)
        {
            track.Poses[target] = pose;
        }
    }

    public void SetElementPose(int childIndex, ToolBarTarget target, ElementPose pose)
    {
        if (childIndex >= 0 && childIndex < _childTracks.Count)
        {
            _childTracks[childIndex].Poses[target] = pose;
        }
    }

    private void BuildPerElementTracks()
    {
        _childTracks.Clear();

        double canvasW = double.IsNaN(_rootCanvas.Width) || _rootCanvas.Width <= 0 ? 1278.0 : _rootCanvas.Width;
        double canvasH = double.IsNaN(_rootCanvas.Height) || _rootCanvas.Height <= 0 ? 798.0 : _rootCanvas.Height;
        double centerX = canvasW * 0.5;
        double centerY = canvasH * 0.5;

        int index = 0;
        foreach (UIElement child in _rootCanvas.Children)
        {
            if (child is not FrameworkElement fe)
                continue;

            double left = Canvas.GetLeft(fe);
            double top = Canvas.GetTop(fe);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;

            double w = double.IsNaN(fe.Width) ? 40 : fe.Width;
            double h = double.IsNaN(fe.Height) ? 40 : fe.Height;
            double area = w * h;

            double nx = ((left + w * 0.5) - centerX) / centerX;
            double ny = ((top + h * 0.5) - centerY) / centerY;

            double phase = (index * 1.37) + (left * 0.013) + (top * 0.017);
            double dirX = Math.Cos(phase);
            double dirY = Math.Sin(phase);

            double depthSpeed;
            double scaleDelta;
            if (area >= 45000)
            {
                depthSpeed = 14.0;
                scaleDelta = 0.04;
            }
            else if (fe is Border || area >= 12000)
            {
                depthSpeed = 28.0;
                scaleDelta = 0.08;
            }
            else if (fe is Ellipse)
            {
                depthSpeed = 42.0;
                scaleDelta = 0.14;
            }
            else
            {
                depthSpeed = 34.0;
                scaleDelta = 0.10;
            }

            double devDx = (nx * depthSpeed * 0.85) + (dirX * depthSpeed * 0.45);
            double devDy = (ny * depthSpeed * 0.75) + (dirY * depthSpeed * 0.45);
            double devScale = 1.0 - (scaleDelta * (0.6 + 0.4 * Math.Abs(dirX)));
            double devOpacity = fe.Opacity;

            // 左上角区块（避让 Device 橱窗首格 '+' 区域）：整体向下挪开并淡化
            if (left < 320 && top < 440)
            {
                devDx = Math.Max(devDx, 12.0);
                devDy += 240.0;
                devScale *= 0.90;
                devOpacity = fe.Opacity * 0.65;
            }

            double setDx = (-nx * depthSpeed * 0.70) + (dirY * depthSpeed * 0.55);
            double setDy = (-ny * depthSpeed * 0.65) - (dirX * depthSpeed * 0.55);
            double setScale = 1.0 + (scaleDelta * (0.7 + 0.3 * Math.Abs(dirY)));

            double baseOpacity = fe.Opacity;

            fe.RenderTransformOrigin = new Point(0.5, 0.5);
            var scale = new ScaleTransform(1.0, 1.0);
            var translate = new TranslateTransform(0.0, 0.0);

            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(translate);
            fe.RenderTransform = group;

            _childTracks.Add(new ChildMotionTrack
            {
                Index = index,
                Element = fe,
                Scale = scale,
                Translate = translate,
                Poses = new Dictionary<ToolBarTarget, ElementPose>
                {
                    [ToolBarTarget.Dashboard] = new(0.0, 0.0, 1.0, baseOpacity),
                    [ToolBarTarget.Device] = new(devDx, devDy, devScale, devOpacity),
                    [ToolBarTarget.Settings] = new(setDx, setDy, setScale, baseOpacity)
                }
            });

            index++;
        }
    }

    public void TransitionTo(ToolBarTarget target, bool animate = true)
    {
        if (!_rootPresets.TryGetValue(target, out var rootPose))
        {
            rootPose = new BackdropPose(1.0, 0, 0, 1.0);
        }

        if (!animate)
        {
            StopAndSetRoot(rootPose);
            foreach (var track in _childTracks)
            {
                var pose = track.Poses.GetValueOrDefault(target, new ElementPose(0.0, 0.0, 1.0, 1.0));
                track.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                track.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                track.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                track.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                track.Element.BeginAnimation(UIElement.OpacityProperty, null);

                track.Scale.ScaleX = pose.Scale;
                track.Scale.ScaleY = pose.Scale;
                track.Translate.X = pose.OffsetX;
                track.Translate.Y = pose.OffsetY;
                track.Element.Opacity = pose.Opacity;
            }
            return;
        }

        var easing = EasingFunction;

        _rootScale.BeginAnimation(ScaleTransform.ScaleXProperty, CreateAnim(rootPose.Scale, easing));
        _rootScale.BeginAnimation(ScaleTransform.ScaleYProperty, CreateAnim(rootPose.Scale, easing));
        _rootTranslate.BeginAnimation(TranslateTransform.XProperty, CreateAnim(rootPose.OffsetX, easing));
        _rootTranslate.BeginAnimation(TranslateTransform.YProperty, CreateAnim(rootPose.OffsetY, easing));
        _rootCanvas.BeginAnimation(UIElement.OpacityProperty, CreateAnim(rootPose.Opacity, easing));

        foreach (var track in _childTracks)
        {
            var pose = track.Poses.GetValueOrDefault(target, new ElementPose(0.0, 0.0, 1.0, 1.0));
            track.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, CreateAnim(pose.Scale, easing));
            track.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, CreateAnim(pose.Scale, easing));
            track.Translate.BeginAnimation(TranslateTransform.XProperty, CreateAnim(pose.OffsetX, easing));
            track.Translate.BeginAnimation(TranslateTransform.YProperty, CreateAnim(pose.OffsetY, easing));
            track.Element.BeginAnimation(UIElement.OpacityProperty, CreateAnim(pose.Opacity, easing));
        }
    }

    private void StopAndSetRoot(BackdropPose pose)
    {
        _rootScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _rootScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _rootTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        _rootTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        _rootCanvas.BeginAnimation(UIElement.OpacityProperty, null);

        _rootScale.ScaleX = pose.Scale;
        _rootScale.ScaleY = pose.Scale;
        _rootTranslate.X = pose.OffsetX;
        _rootTranslate.Y = pose.OffsetY;
        _rootCanvas.Opacity = pose.Opacity;
    }

    private DoubleAnimation CreateAnim(double toValue, IEasingFunction easing) =>
        new()
        {
            To = toValue,
            Duration = TransitionDuration,
            EasingFunction = easing
        };
}