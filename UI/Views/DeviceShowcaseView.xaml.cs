using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using pixelMatrix.Core;
using pixelMatrix.UI.Localization;

namespace pixelMatrix.UI.Views;

public partial class DeviceShowcaseView : UserControl
{
    public event EventHandler<ProfilePluginInfo>? PluginClicked;
    public event EventHandler? AddPluginClicked;

    public bool IncludeDebugDevice { get; set; }

    private readonly DispatcherTimer _autoScanTimer;
    private string _lastPluginsSignature = string.Empty;

    public DeviceShowcaseView()
    {
        InitializeComponent();

        _autoScanTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _autoScanTimer.Tick += (_, _) => RefreshPluginsIfChanged();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppLocalizer.LanguageChanged -= OnLanguageChanged;
        AppLocalizer.LanguageChanged += OnLanguageChanged;

        OfficialProtocolInspector.LiveDevicesChanged -= OnLiveDevicesChanged;
        OfficialProtocolInspector.LiveDevicesChanged += OnLiveDevicesChanged;

        RefreshPlugins();
        _autoScanTimer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _autoScanTimer.Stop();
        AppLocalizer.LanguageChanged -= OnLanguageChanged;
        OfficialProtocolInspector.LiveDevicesChanged -= OnLiveDevicesChanged;
    }

    private void OnLanguageChanged(object? sender, AppLanguage e)
    {
        Dispatcher.InvokeAsync(RefreshPlugins);
    }

    private void OnLiveDevicesChanged()
    {
        Dispatcher.InvokeAsync(RefreshPluginsIfChanged);
    }

    /// <summary>
    /// 定时巡检用：仅当扫描到的设备列表实际发生变化时才重建 UI，避免界面闪烁。
    /// </summary>
    private void RefreshPluginsIfChanged()
    {
        var plugins = ProfilePluginScanner.ScanAll(IncludeDebugDevice);
        string signature = BuildSignature(plugins);
        if (string.Equals(signature, _lastPluginsSignature, StringComparison.Ordinal))
            return;

        RebuildShowcase(plugins, signature);
    }

    /// <summary>
    /// 强制重新扫描并重建橱窗网格。
    /// </summary>
    public void RefreshPlugins()
    {
        var plugins = ProfilePluginScanner.ScanAll(IncludeDebugDevice);
        RebuildShowcase(plugins, BuildSignature(plugins));
    }

    private void RebuildShowcase(List<ProfilePluginInfo> plugins, string signature)
    {
        _lastPluginsSignature = signature;
        ShowcaseGrid.Children.Clear();

        foreach (var plugin in plugins)
        {
            ShowcaseGrid.Children.Add(CreatePluginTile(plugin));
        }

        ShowcaseGrid.Children.Add(CreateAddTile());
    }

    private static string BuildSignature(List<ProfilePluginInfo> plugins)
    {
        return string.Join("|", plugins.Select(p =>
            $"{p.Id}:{p.DisplayName}:{p.ParameterName}:{p.Width}x{p.Height}:{p.CoverImagePath}"));
    }

    private Button CreatePluginTile(ProfilePluginInfo plugin)
    {
        bool isDebugTile = plugin.IsDebug;

        var tile = new Button
        {
            Style = (Style)FindResource("InvisibleSquareTileStyle"),
            Tag = plugin,
            ToolTip = string.IsNullOrWhiteSpace(plugin.Description)
                ? AppLocalizer.Format("Showcase.DimTooltip", plugin.DisplayName, plugin.Width, plugin.Height)
                : AppLocalizer.Format("Showcase.DescTooltip", plugin.DisplayName, plugin.Description)
        };

        var root = new Grid();

        // 1. 配图铺底（若有 cover.png / cover.jpg 等直接铺满格子）
        if (!string.IsNullOrWhiteSpace(plugin.CoverImagePath) && File.Exists(plugin.CoverImagePath))
        {
            var bitmap = LoadImageWithoutLock(plugin.CoverImagePath);
            if (bitmap is not null)
            {
                root.Children.Add(new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.UniformToFill,
                    Opacity = 0.85
                });
            }
        }
        else
        {
            root.Children.Add(new TextBlock
            {
                Text = isDebugTile ? "SIM" : $"{plugin.Width}×{plugin.Height}",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 26,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(isDebugTile
                    ? Color.FromArgb(0x70, 0xA7, 0x8B, 0xFA)
                    : Color.FromArgb(0x55, 0xE4, 0xE4, 0xE7)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        // 2. 左上角来源小标（DEBUG / OFFICIAL / USER）
        string badgeText = isDebugTile
            ? AppLocalizer.Get("Workspace.Badge.DebugFull")
            : (plugin.IsOfficial ? AppLocalizer.Get("Workspace.Badge.Official") : AppLocalizer.Get("Workspace.Badge.User"));
        if (isDebugTile) badgeText = "DEBUG";

        Color badgeBorder = isDebugTile
            ? Color.FromRgb(0x8B, 0x5C, 0xF6)
            : (plugin.IsOfficial ? Color.FromRgb(0x6D, 0x28, 0xD9) : Color.FromRgb(0x3F, 0x3F, 0x46));
        Color badgeFg = isDebugTile
            ? Color.FromRgb(0xDD, 0xD6, 0xFE)
            : (plugin.IsOfficial ? Color.FromRgb(0xC4, 0xB5, 0xFD) : Color.FromRgb(0xA1, 0xA1, 0xAA));

        root.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x14, 0x14, 0x17)),
            BorderBrush = new SolidColorBrush(badgeBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(10, 10, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = badgeText,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(badgeFg)
            }
        });

        // 3. 底部渐变遮罩 + 插件名称
        var footer = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(12, 18, 12, 10),
            Background = new LinearGradientBrush(
                Color.FromArgb(0x00, 0x09, 0x09, 0x0B),
                Color.FromArgb(0xDC, 0x09, 0x09, 0x0B),
                90),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = plugin.DisplayName,
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = plugin.ParameterName,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 10,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA)),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 2, 0, 0)
                    }
                }
            }
        };
        root.Children.Add(footer);

        tile.Content = root;
        tile.Click += (_, _) => PluginClicked?.Invoke(this, plugin);
        return tile;
    }

    private Button CreateAddTile()
    {
        var tile = new Button
        {
            Style = (Style)FindResource("InvisibleSquareTileStyle"),
            ToolTip = AppLocalizer.Get("Showcase.AddTooltip")
        };

        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        panel.Children.Add(new TextBlock
        {
            Text = "+",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 44,
            FontWeight = FontWeights.Light,
            Foreground = new SolidColorBrush(Color.FromRgb(0x71, 0x71, 0x7A)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, -6, 0, 0)
        });

        panel.Children.Add(new TextBlock
        {
            Text = AppLocalizer.Get("Showcase.AddLabel"),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x52, 0x52, 0x5B)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        });

        tile.Content = panel;
        tile.Click += (_, _) => AddPluginClicked?.Invoke(this, EventArgs.Empty);
        return tile;
    }

    private static BitmapImage? LoadImageWithoutLock(string filePath)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}