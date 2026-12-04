using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using pixelMatrix.Core;
using pixelMatrix.UI.Localization;

namespace pixelMatrix.UI.Views;

public partial class DeviceWorkspaceView : UserControl
{
    // ==================== 静态后台会话缓存池（切主页保持后台推流） ====================
    private static readonly Dictionary<string, DeviceWorkspaceView> _sessionCache = new(StringComparer.Ordinal);

    public static IReadOnlyCollection<DeviceWorkspaceView> ActiveWorkspaces => _sessionCache.Values;

    public static DeviceWorkspaceView GetOrCreate(
        ProfilePluginInfo plugin,
        bool isDebugMode,
        Action<string, float>? oscEmitter = null)
    {
        string key = $"{(isDebugMode ? "debug" : "live")}:{plugin.ParameterName}";
        if (_sessionCache.TryGetValue(key, out var existing))
            return existing;

        var view = new DeviceWorkspaceView(plugin, isDebugMode);
        if (oscEmitter != null)
            view.RealOscPacketEmit += (_, pkt) => oscEmitter(pkt.OscAddress, pkt.Value);

        _sessionCache[key] = view;
        return view;
    }

    public static void DispatchRealAckToAll(string ackAddress, bool ackLevel)
    {
        foreach (var ws in _sessionCache.Values)
        {
            if (string.Equals(ws._derivedAckAddress, ackAddress, StringComparison.Ordinal))
            {
                ws.OnRealAckReceived(ackLevel);
            }
        }
    }

    public static void ShutdownAll()
    {
        foreach (var ws in _sessionCache.Values)
            ws.Shutdown();
        _sessionCache.Clear();
    }

    public bool IsStreaming => BtnPlay.IsChecked == true;
    public string ActiveParameterName => _plugin.ParameterName;
    public string DerivedAckAddress => _derivedAckAddress;
    public string DeviceTitle => _plugin.DisplayName;
    public double EmaRttMs => _emaRttMs;

    private const int MaxDimension = 1024;
    private const int MaxBitmapEdge = 4096;
    private const int LinearStripWindowCells = 256;
    private const int PolarityFlipRetryInterval = 10;

    private struct Pixel20
    {
        public int R, G, B; // 1..20
        public static Pixel20 Black => new() { R = 1, G = 1, B = 1 };
    }

    private struct DirtyMask
    {
        public bool R, G, B;
        public bool Any => R || G || B;
    }

    private sealed class QueuedPacket
    {
        public int Code;
        public string Desc = string.Empty;
    }

    private sealed class InFlightPacket
    {
        public int Seq;
        public int Polarity;
        public string Sign = "+";
        public int Code;
        public double BusFloat;
        public string Desc = string.Empty;
        public long FirstSentMs;
        public long LastSentMs;
        public int RetryCount;
    }

    public event EventHandler? BackRequested;

    /// <summary>
    /// 向外发送真实 OSC Bus Float 时触发，对接 UDP 通道。
    /// </summary>
    public event EventHandler<(string OscAddress, float Value)>? RealOscPacketEmit;

    private readonly ProfilePluginInfo _plugin;
    private readonly bool _isDebugMode;
    private readonly string _derivedAckAddress;
    private bool _isInitialized;
    private bool _isShutdown;
    private bool _hasReceivedRealAck;
    private CancellationTokenSource? _resetCts;
    private bool _needVisualRefresh;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _txTimer = new();
    private readonly DispatcherTimer _uiTelemetryTimer = new();
    private readonly Random _rng = new();

    private int _sw = 16;
    private int _sh = 10;
    private Pixel20[] _vram = [];
    private int _cursor;
    private DirtyMask _dirtyMask;
    private (int Start, int Count)? _lastJumpOverlay;

    private string _sourceMode = "text";
    private int _writeMode = 127;
    private Pixel20 _customTextColor20 = new() { R = 5, G = 15, B = 20 };
    private Pixel20[][] _sourceMatrix = [];
    private int _sourceWidth;
    private int _fedColumnsCount;
    private int _lastFedColIndex;

    // 图像交互式裁切状态
    private BitmapSource? _loadedImage;
    private double _dispScale = 1.0;
    private double _cropX, _cropY, _cropW = 16, _cropH = 10;
    private string? _dragAction; // "move" | "resize"
    private Point _dragStartMouse;
    private double _dragStartX, _dragStartY, _dragStartW, _dragStartH;

    // 协议与 ARQ 状态
    private readonly Queue<QueuedPacket> _packetQueue = new();
    private DirtyMask _txPendingMask;
    private int _txSeq;
    private int _rxLastPolarity;
    private InFlightPacket? _busPendingPacket;
    private InFlightPacket? _inFlightPacket;
    private bool _useArqFlowControl = true;
    private bool _continuousRetryWhenNoAck = true;
    private int _noAckRetryIntervalMs = 120;
    private bool _useAdaptiveClock = true;
    private bool _isModelLagging;
    private bool _isFreezeLogs;
    private bool _wasPlayingBeforeFreeze;

    private double _emaRttMs = 20;
    private int _adaptiveTimeoutMs = 60;
    private int _adaptiveClockMs = 15;
    private int _retransmitCount, _overwrittenCount, _parityErrorCount;

    private readonly Queue<long> _txTs = new();
    private readonly Queue<long> _rxTs = new();
    private readonly Queue<long> _duplexTs = new();
    private readonly Queue<(long TimeMs, int DeltaPx)> _cursorMoves = new();
    private long? _lastCursorMoveMs;
    private double? _lastStepIntervalMs;

    private readonly List<(double AbsVal, Color Color)> _floatWaveHistory = new();
    private readonly List<Pixel20> _rgbWaveHistory = new();
    private const int WaveMaxPoints = 180;

    private readonly Queue<string> _txLogLines = new();
    private readonly Queue<string> _rxLogLines = new();
    private readonly Queue<string> _duplexLogLines = new();
    private const int MaxLogLines = 80;

    public DeviceWorkspaceView(ProfilePluginInfo plugin, bool isDebugMode)
    {
        _plugin = plugin;
        _isDebugMode = isDebugMode;
        _derivedAckAddress = DeriveAckAddress(plugin.ParameterName);

        InitializeComponent();

        _sw = Math.Clamp(plugin.Width, 2, MaxDimension);
        _sh = Math.Clamp(plugin.Height, 2, MaxDimension);
        TxtWidth.Text = _sw.ToString();
        TxtHeight.Text = _sh.ToString();

        TxtDeviceTitle.Text = string.IsNullOrWhiteSpace(plugin.DisplayName)
            ? AppLocalizer.Get("Workspace.DefaultTitle")
            : plugin.DisplayName;
        TxtParamBadge.Text = plugin.ParameterName;
        TxtWaitingAckAddr.Text = _derivedAckAddress;
        TxtSourceText.Text = AppLocalizer.Get("Workspace.TextSource.Default");

        if (_isDebugMode)
        {
            TxtOriginBadge.Text = AppLocalizer.Get("Workspace.Badge.DebugFull");
            BadgeOrigin.Background = new SolidColorBrush(Color.FromRgb(0x6D, 0x28, 0xD9));
        }
        else if (plugin.IsOfficial)
        {
            TxtOriginBadge.Text = AppLocalizer.Get("Workspace.Badge.Official");
            BadgeOrigin.Background = new SolidColorBrush(Color.FromRgb(0x6D, 0x28, 0xD9));
        }
        else
        {
            TxtOriginBadge.Text = AppLocalizer.Get("Workspace.Badge.User");
            BadgeOrigin.Background = new SolidColorBrush(Color.FromRgb(0x3F, 0x3F, 0x46));
        }

        // 普通用户自建设备锁定分辨率；官方与 Debug 开放修改
        bool allowCustomDim = _isDebugMode || plugin.IsOfficial;
        TxtWidth.IsReadOnly = !allowCustomDim;
        TxtHeight.IsReadOnly = !allowCustomDim;
        TxtWidth.Opacity = allowCustomDim ? 1.0 : 0.6;
        TxtHeight.Opacity = allowCustomDim ? 1.0 : 0.6;

        if (!_isDebugMode)
        {
            DebugSection.Visibility = Visibility.Collapsed;
            BtnStepPkt.Visibility = Visibility.Collapsed;
            WaitingAvatarOverlay.Visibility = Visibility.Visible;
        }

        ApplyLocalization();
        AppLocalizer.LanguageChanged += OnLanguageChanged;

        // 定时器仅作为超时重传看门狗与盲发节拍器；正常 ARQ 模式下由 Ack 翻转事件零延迟直接连发
        _txTimer.Tick += (_, _) => TransmitNextPacket(forceStep: false);

        // 60fps 独立 UI 刷新节拍，将位图分配与波形绘制从发包热路径中彻底剥离
        _uiTelemetryTimer.Interval = TimeSpan.FromMilliseconds(16);
        _uiTelemetryTimer.Tick += (_, _) => OnUiFrameTick();
        _uiTelemetryTimer.Start();

        Loaded += (_, _) =>
        {
            SyncTextColorSwatch();
            if (!_uiTelemetryTimer.IsEnabled && !_isShutdown)
                _uiTelemetryTimer.Start();

            if (_isInitialized)
            {
                _needVisualRefresh = true;
                return;
            }

            _isInitialized = true;
            MoveCursor(SourceModeCursorTransform, RbModeText, SourceModeGrid, animate: false);
            MoveCursor(WriteModeCursorTransform, RbWrite127, WriteModeGrid, animate: false);
            RebuildActiveSourceAndReset(autoStart: false);
        };

        // 切出页面时仅暂停 60fps 界面重绘以节省资源，后台 _txTimer 继续推流
        Unloaded += (_, _) => _uiTelemetryTimer.Stop();
    }

    private void OnLanguageChanged(object? sender, AppLanguage lang)
    {
        Dispatcher.InvokeAsync(() =>
        {
            ApplyLocalization();
            if (_sourceMode == "text" && _sourceWidth > 0)
                TxtSrcPaneTitle.Text = AppLocalizer.Format("Workspace.SrcPane.Text", _sourceWidth, _sh);
            else if (_sourceMode == "image" && _sourceWidth > 0)
                TxtSrcPaneTitle.Text = AppLocalizer.Format("Workspace.SrcPane.Image", _sw, _sh);

            if (_vram.Length > 0)
            {
                UpdateColorReadoutAndWaves();
                UpdateLossStats();
                RenderAllViews();
            }
        });
    }

    private void ApplyLocalization()
    {
        BtnBack.Content = AppLocalizer.Get("Workspace.Back");
        if (string.IsNullOrWhiteSpace(_plugin.DisplayName))
            TxtDeviceTitle.Text = AppLocalizer.Get("Workspace.DefaultTitle");

        if (_isDebugMode)
            TxtOriginBadge.Text = AppLocalizer.Get("Workspace.Badge.DebugFull");
        else if (_plugin.IsOfficial)
            TxtOriginBadge.Text = AppLocalizer.Get("Workspace.Badge.Official");
        else
            TxtOriginBadge.Text = AppLocalizer.Get("Workspace.Badge.User");

        RbModeText.Content = AppLocalizer.Get("Workspace.Mode.Text");
        RbModeImage.Content = AppLocalizer.Get("Workspace.Mode.Image");
        BtnStepPkt.Content = AppLocalizer.Get("Workspace.Action.Step");
        BtnPlay.Content = AppLocalizer.Get(BtnPlay.IsChecked == true ? "Workspace.Action.Pause" : "Workspace.Action.Play");
        BtnReset000.Content = AppLocalizer.Get("Workspace.Action.Reset000");

        TxtGridDimLabel.Text = AppLocalizer.Get("Workspace.Dim.Label");
        TxtTotalCells.Text = AppLocalizer.Format("Workspace.Dim.TotalCells", (long)_sw * _sh);
        RbWrite127.Content = AppLocalizer.Get("Workspace.Write127");
        RbWrite126.Content = AppLocalizer.Get("Workspace.Write126");
        TxtPollIntervalLabel.Text = AppLocalizer.Get("Workspace.PollMs");
        ToggleGreedy.Content = AppLocalizer.Get("Workspace.Greedy");
        ToggleLoop.Content = AppLocalizer.Get("Workspace.Loop");

        TxtTextSourceLabel.Text = AppLocalizer.Get("Workspace.TextSource.Label");
        ToggleRainbow.Content = AppLocalizer.Get("Workspace.TextSource.Rainbow");
        TxtTextColorBtn.Text = AppLocalizer.Get("Workspace.TextSource.ColorBtn");
        ToggleCrisp.Content = AppLocalizer.Get("Workspace.TextSource.Crisp");
        BtnApplySource.Content = AppLocalizer.Get("Workspace.TextSource.Apply");

        TxtImageSourceLabel.Text = AppLocalizer.Get("Workspace.ImageSource.Label");
        if (_loadedImage == null)
            TxtImageInfo.Text = AppLocalizer.Get("Workspace.ImageSource.Hint");
        else
            TxtImageInfo.Text = AppLocalizer.Format("Workspace.ImageSource.LoadedInfo",
                Path.GetFileName(_loadedImage.ToString()) ?? "Image", _loadedImage.PixelWidth, _loadedImage.PixelHeight);

        ToggleNearestSample.Content = AppLocalizer.Get("Workspace.ImageSource.Nearest");
        BtnFitCrop.Content = AppLocalizer.Get("Workspace.ImageSource.Fit");
        Btn1To1Crop.Content = AppLocalizer.Get("Workspace.ImageSource.OneToOne");
        BtnImportImage.Content = AppLocalizer.Get("Workspace.ImageSource.Import");

        TxtSrcPaneTitle.Text = AppLocalizer.Get("Workspace.SrcPane.Default");
        TxtVramPaneTitle.Text = AppLocalizer.Get("Workspace.VramPane.Title");
        TxtWaitingAckTitle.Text = AppLocalizer.Get("Workspace.WaitAck.Title");
        TxtWaitingAckDesc.Text = AppLocalizer.Get("Workspace.WaitAck.Desc");

        TxtBusFloatLabel.Text = AppLocalizer.Get("Workspace.Wave.BusFloat");
        TxtFloatWaveTitle.Text = AppLocalizer.Get("Workspace.Wave.FloatTitle");
        TxtRgbWaveTitle.Text = AppLocalizer.Get("Workspace.Wave.RgbTitle");

        TxtDebugBanner.Text = AppLocalizer.Get("Workspace.Debug.Banner");
        ToggleLagSim.Content = AppLocalizer.Get("Workspace.Debug.LagSim");
        TxtLatencyLabel.Text = AppLocalizer.Get("Workspace.Debug.Latency");
        TxtDropRateLabel.Text = AppLocalizer.Get("Workspace.Debug.DropRate");
        TxtTimeoutLabel.Text = AppLocalizer.Get("Workspace.Debug.Timeout");
        ToggleAdaptiveClock.Content = AppLocalizer.Get("Workspace.Debug.AdaptiveClock");
        TxtAdaptiveReadout.Text = AppLocalizer.Format("Workspace.Debug.AdaptiveReadoutFmt", _adaptiveTimeoutMs, _adaptiveClockMs);
        ToggleArqGate.Content = AppLocalizer.Get("Workspace.Debug.ArqGate");
        BtnLagSpike.Content = AppLocalizer.Get("Workspace.Debug.LagSpike");

        TxtMonSeqTitle.Text = AppLocalizer.Get("Workspace.Mon.SeqTitle");
        TxtMonCodeTitle.Text = AppLocalizer.Get("Workspace.Mon.CodeTitle");
        TxtMonRxStateTitle.Text = AppLocalizer.Get("Workspace.Mon.RxStateTitle");
        TxtMonLossTitle.Text = AppLocalizer.Get("Workspace.Mon.LossTitle");

        TxtLinearTitle.Text = AppLocalizer.Get("Workspace.Linear.Title");
        TxtLogsHeader.Text = AppLocalizer.Get("Workspace.Logs.Header");
        ToggleFreezeLogs.Content = AppLocalizer.Get("Workspace.Logs.Freeze");
        BtnCopyAllLogs.Content = AppLocalizer.Get("Workspace.Logs.CopyAll");
        BtnClearLogs.Content = AppLocalizer.Get("Workspace.Logs.Clear");
        TxtLogTxTitle.Text = AppLocalizer.Get("Workspace.Logs.TxTitle");
        TxtLogRxTitle.Text = AppLocalizer.Get("Workspace.Logs.RxTitle");
        TxtLogDuplexTitle.Text = AppLocalizer.Get("Workspace.Logs.DuplexTitle");
    }

    public void Shutdown()
    {
        _isShutdown = true;
        AppLocalizer.LanguageChanged -= OnLanguageChanged;
        _resetCts?.Cancel();
        _resetCts?.Dispose();
        _resetCts = null;
        _txTimer.Stop();
        _uiTelemetryTimer.Stop();
    }

    /// <summary>
    /// 供真实 UDP OSC 接收端调用：只要收到的 Ack 电平与当前在飞包的期望极性一致（正包对应 True，负包对应 False），立即放行。
    /// </summary>
    public void OnRealAckReceived(bool ackLevel)
    {
        if (_isDebugMode || _isShutdown) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_hasReceivedRealAck)
            {
                _hasReceivedRealAck = true;
                WaitingAvatarOverlay.Visibility = Visibility.Collapsed;
            }

            if (_inFlightPacket == null)
                return;

            bool expectedAck = _inFlightPacket.Polarity > 0;
            if (ackLevel == expectedAck)
            {
                bool isOddSeq = (_txSeq % 2) == 1;
                bool isPosPol = _inFlightPacket.Polarity > 0;
                if (isOddSeq != isPosPol)
                {
                    _txSeq++;
                }
                ApplyPacketToModelVram(_inFlightPacket);
            }
        });
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        // 仅切回主页（后台挂起），保持推流定时器运行
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private static void MoveCursor(TranslateTransform transform, RadioButton? target, FrameworkElement container, bool animate)
    {
        if (target == null || !target.IsLoaded || !container.IsLoaded) return;
        double targetX = target.TranslatePoint(new Point(0, 0), container).X;

        if (!animate)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = targetX;
            return;
        }

        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation
        {
            To = targetX,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    // ==================== 模式切换、文本选色与分辨率 ====================

    private void ToggleRainbow_Changed(object sender, RoutedEventArgs e)
    {
        SyncTextColorSwatch();
        if (!_isInitialized) return;
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void BtnTextColor_Click(object sender, RoutedEventArgs e)
    {
        if (TxtColorError == null || TextColorPopup == null) return;
        TxtColorError.Visibility = Visibility.Collapsed;
        TextColorPopup.IsOpen = !TextColorPopup.IsOpen;
    }

    private void PresetTextColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        string[] p = tag.Split(',');
        if (p.Length == 3 &&
            int.TryParse(p[0], out int r) &&
            int.TryParse(p[1], out int g) &&
            int.TryParse(p[2], out int b))
        {
            SetCustomTextColor20(r, g, b);
            Color c = PixelToColor(_customTextColor20);
            if (TxtCustomTextColor != null)
                TxtCustomTextColor.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (TextColorPopup != null)
                TextColorPopup.IsOpen = false;
        }
    }

    private void TxtCustomTextColor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyCustomTextColorInput();
    }

    private void BtnApplyCustomTextColor_Click(object sender, RoutedEventArgs e) => ApplyCustomTextColorInput();

    private void ApplyCustomTextColorInput()
    {
        if (TxtCustomTextColor == null || TxtColorError == null) return;
        if (TryParseColorInput20(TxtCustomTextColor.Text, out Pixel20 parsed))
        {
            TxtColorError.Visibility = Visibility.Collapsed;
            SetCustomTextColor20(parsed.R, parsed.G, parsed.B);
            if (TextColorPopup != null)
                TextColorPopup.IsOpen = false;
        }
        else
        {
            TxtColorError.Text = AppLocalizer.Get("Workspace.TextSource.ColorInvalid");
            TxtColorError.Visibility = Visibility.Visible;
        }
    }

    private void SetCustomTextColor20(int r, int g, int b)
    {
        _customTextColor20 = new Pixel20
        {
            R = Math.Clamp(r, 1, 20),
            G = Math.Clamp(g, 1, 20),
            B = Math.Clamp(b, 1, 20)
        };
        if (ToggleRainbow != null)
            ToggleRainbow.IsChecked = false;
        SyncTextColorSwatch();
        if (_isInitialized)
            RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void SyncTextColorSwatch()
    {
        if (TextColorSwatch == null || BtnTextColor == null) return;

        Color c = PixelToColor(_customTextColor20);
        TextColorSwatch.Background = new SolidColorBrush(c);
        BtnTextColor.Opacity = ToggleRainbow?.IsChecked == true ? 0.55 : 1.0;
    }

    private static bool TryParseColorInput20(string? raw, out Pixel20 result)
    {
        result = Pixel20.Black;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();

        if (s.StartsWith('#'))
        {
            string hex = s[1..];
            if (hex.Length == 3)
                hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
            if (hex.Length == 6 && byte.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            {
                byte r8 = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte g8 = byte.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte b8 = byte.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                result = new Pixel20
                {
                    R = (int)Math.Round(r8 / 255.0 * 19.0) + 1,
                    G = (int)Math.Round(g8 / 255.0 * 19.0) + 1,
                    B = (int)Math.Round(b8 / 255.0 * 19.0) + 1
                };
                return true;
            }
            return false;
        }

        string[] parts = s.Split([',', ' ', '，'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            int.TryParse(parts[0], out int r) &&
            int.TryParse(parts[1], out int g) &&
            int.TryParse(parts[2], out int b))
        {
            if (r is >= 1 and <= 20 && g is >= 1 and <= 20 && b is >= 1 and <= 20)
            {
                result = new Pixel20 { R = r, G = g, B = b };
                return true;
            }
        }
        return false;
    }

    private void SourceMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (sender is RadioButton rb)
            MoveCursor(SourceModeCursorTransform, rb, SourceModeGrid, animate: true);

        bool isText = sender == RbModeText;
        _sourceMode = isText ? "text" : "image";
        PanelTextSource.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
        PanelImageSource.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        SrcStripHost.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
        ImageSourceDualGrid.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;

        if (isText)
        {
            RbWrite127.IsChecked = true;
        }
        else
        {
            RbWrite126.IsChecked = true;
            if (_loadedImage == null)
            {
                _loadedImage = CreateDefaultDemoImage();
                SetupCropCanvas();
                ResetCropToTarget(use1to1: false);
            }
            else
            {
                SetupCropCanvas();
                ClampCrop();
                UpdateCropVisuals();
            }
        }

        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void WriteMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (sender is RadioButton rb)
            MoveCursor(WriteModeCursorTransform, rb, WriteModeGrid, animate: true);

        _writeMode = sender == RbWrite127 ? 127 : 126;
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void DimInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) DimInput_Changed(sender, e);
    }

    private void DimInput_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyDimFromInputs();
        if (_sourceMode == "image" && _loadedImage != null) ResetCropToTarget(use1to1: false);
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void PresetSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        string[] parts = tag.Split(',');
        if (parts.Length == 2)
        {
            TxtWidth.Text = parts[0];
            TxtHeight.Text = parts[1];
            ApplyDimFromInputs();
            if (_sourceMode == "image" && _loadedImage != null) ResetCropToTarget(use1to1: false);
            RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
        }
    }

    private void ApplyDimFromInputs()
    {
        _sw = int.TryParse(TxtWidth.Text.Trim(), out int w) ? Math.Clamp(w, 2, MaxDimension) : 16;
        _sh = int.TryParse(TxtHeight.Text.Trim(), out int h) ? Math.Clamp(h, 2, MaxDimension) : 10;
        TxtWidth.Text = _sw.ToString();
        TxtHeight.Text = _sh.ToString();
        TxtTotalCells.Text = AppLocalizer.Format("Workspace.Dim.TotalCells", (long)_sw * _sh);
    }

    private void SourceOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void TxtSourceText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void BtnApplySource_Click(object sender, RoutedEventArgs e)
        => RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);

    // ==================== 交互式框图裁切 ====================

    private void BtnImportImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = AppLocalizer.Get("Workspace.ImageSource.Filter") };
        if (dlg.ShowDialog() == true) LoadImageFile(dlg.FileName);
    }

    private void CropHost_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void CropHost_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            LoadImageFile(files[0]);
    }

    private void LoadImageFile(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            _loadedImage = bmp;
            TxtImageInfo.Text = AppLocalizer.Format("Workspace.ImageSource.LoadedInfo", Path.GetFileName(path), bmp.PixelWidth, bmp.PixelHeight);
            SetupCropCanvas();
            ResetCropToTarget(use1to1: false);
            RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
        }
        catch (Exception ex)
        {
            TxtImageInfo.Text = AppLocalizer.Format("Workspace.ImageSource.LoadFailed", ex.Message);
        }
    }

    private void BtnFitCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_loadedImage == null) return;
        ResetCropToTarget(use1to1: false);
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void Btn1To1Crop_Click(object sender, RoutedEventArgs e)
    {
        if (_loadedImage == null) return;
        ResetCropToTarget(use1to1: true);
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
    }

    private void CropHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_loadedImage == null || _sourceMode != "image") return;
        SetupCropCanvas();
        UpdateCropVisuals();
    }

    private void SetupCropCanvas()
    {
        if (_loadedImage == null) return;
        double maxW = Math.Max(120, CropHostGrid.ActualWidth - 16);
        double maxH = Math.Max(120, CropHostGrid.ActualHeight - 16);
        if (double.IsNaN(maxW) || maxW <= 0) maxW = 280;
        if (double.IsNaN(maxH) || maxH <= 0) maxH = 210;

        _dispScale = Math.Min(maxW / _loadedImage.PixelWidth, maxH / _loadedImage.PixelHeight);
        if (_dispScale <= 0) _dispScale = 1.0;

        double cw = Math.Round(_loadedImage.PixelWidth * _dispScale);
        double ch = Math.Round(_loadedImage.PixelHeight * _dispScale);

        CropCanvas.Width = cw;
        CropCanvas.Height = ch;
        ImgCropBase.Width = cw;
        ImgCropBase.Height = ch;
        ImgCropBase.Source = _loadedImage;
    }

    private void ResetCropToTarget(bool use1to1)
    {
        if (_loadedImage == null) return;
        double iw = _loadedImage.PixelWidth;
        double ih = _loadedImage.PixelHeight;
        double aspect = Math.Max(0.05, _sw / (double)_sh);

        double cw, ch;
        if (use1to1 && _sw <= iw && _sh <= ih) { cw = _sw; ch = _sh; }
        else if (iw / ih > aspect) { ch = ih; cw = ch * aspect; }
        else { cw = iw; ch = cw / aspect; }

        _cropW = cw;
        _cropH = ch;
        _cropX = Math.Max(0, (iw - cw) / 2.0);
        _cropY = Math.Max(0, (ih - ch) / 2.0);
        ClampCrop();
        UpdateCropVisuals();
    }

    private void ClampCrop()
    {
        if (_loadedImage == null) return;
        double iw = _loadedImage.PixelWidth;
        double ih = _loadedImage.PixelHeight;
        double aspect = Math.Max(0.05, _sw / (double)_sh);

        double maxW = iw;
        double maxH = ih;
        if (maxW / maxH > aspect) maxW = maxH * aspect;
        else maxH = maxW / aspect;

        double minW = Math.Clamp(aspect, 1.0, Math.Max(1.0, maxW));
        _cropW = Math.Clamp(_cropW, minW, Math.Max(minW, maxW));
        _cropH = _cropW / aspect;

        _cropX = Math.Clamp(_cropX, 0, Math.Max(0, iw - _cropW));
        _cropY = Math.Clamp(_cropY, 0, Math.Max(0, ih - _cropH));
    }

    private void UpdateCropVisuals()
    {
        if (_loadedImage == null) return;
        double cw = CropCanvas.Width;
        double ch = CropCanvas.Height;
        if (cw <= 0 || ch <= 0) return;

        double dx = _cropX * _dispScale;
        double dy = _cropY * _dispScale;
        double dw = Math.Max(2, _cropW * _dispScale);
        double dh = Math.Max(2, _cropH * _dispScale);

        Canvas.SetLeft(MaskTop, 0); Canvas.SetTop(MaskTop, 0);
        MaskTop.Width = cw; MaskTop.Height = Math.Max(0, dy);

        Canvas.SetLeft(MaskBottom, 0); Canvas.SetTop(MaskBottom, dy + dh);
        MaskBottom.Width = cw; MaskBottom.Height = Math.Max(0, ch - (dy + dh));

        Canvas.SetLeft(MaskLeft, 0); Canvas.SetTop(MaskLeft, dy);
        MaskLeft.Width = Math.Max(0, dx); MaskLeft.Height = dh;

        Canvas.SetLeft(MaskRight, dx + dw); Canvas.SetTop(MaskRight, dy);
        MaskRight.Width = Math.Max(0, cw - (dx + dw)); MaskRight.Height = dh;

        Canvas.SetLeft(CropBorderRect, dx); Canvas.SetTop(CropBorderRect, dy);
        CropBorderRect.Width = dw; CropBorderRect.Height = dh;

        Canvas.SetLeft(CropResizeHandle, dx + dw - 10);
        Canvas.SetTop(CropResizeHandle, dy + dh - 10);
    }

    private void CropCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_loadedImage == null || _dispScale <= 0) return;
        Point p = e.GetPosition(CropCanvas);
        double mx = p.X / _dispScale;
        double my = p.Y / _dispScale;
        double handleR = 16.0 / _dispScale;

        bool nearBR = Math.Abs(mx - (_cropX + _cropW)) <= handleR && Math.Abs(my - (_cropY + _cropH)) <= handleR;
        if (nearBR)
        {
            _dragAction = "resize";
        }
        else if (mx >= _cropX && mx <= _cropX + _cropW && my >= _cropY && my <= _cropY + _cropH)
        {
            _dragAction = "move";
        }
        else
        {
            _cropX = mx - _cropW / 2.0;
            _cropY = my - _cropH / 2.0;
            ClampCrop();
            UpdateCropVisuals();
            _dragAction = "move";
        }

        _dragStartMouse = new Point(mx, my);
        _dragStartX = _cropX;
        _dragStartY = _cropY;
        _dragStartW = _cropW;
        _dragStartH = _cropH;
        CropCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void CropCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragAction == null || _loadedImage == null || _dispScale <= 0) return;
        Point p = e.GetPosition(CropCanvas);
        double dx = p.X / _dispScale - _dragStartMouse.X;
        double dy = p.Y / _dispScale - _dragStartMouse.Y;

        if (_dragAction == "move")
        {
            _cropX = _dragStartX + dx;
            _cropY = _dragStartY + dy;
        }
        else if (_dragAction == "resize")
        {
            double aspect = Math.Max(0.05, _sw / (double)_sh);
            double delta = Math.Abs(dx) >= Math.Abs(dy * aspect) ? dx : dy * aspect;
            double newW = _dragStartW + delta;
            double newH = newW / aspect;

            double maxAvailW = _loadedImage.PixelWidth - _dragStartX;
            double maxAvailH = _loadedImage.PixelHeight - _dragStartY;
            double maxAllowedW = Math.Min(maxAvailW, maxAvailH * aspect);

            double minW = Math.Clamp(aspect, 1.0, Math.Max(1.0, maxAllowedW));
            _cropW = Math.Clamp(newW, minW, Math.Max(minW, maxAllowedW));
            _cropH = _cropW / aspect;
        }

        ClampCrop();
        UpdateCropVisuals();
    }

    private void CropCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragAction == null) return;
        _dragAction = null;
        if (CropCanvas.IsMouseCaptured) CropCanvas.ReleaseMouseCapture();
        RebuildActiveSourceAndReset(autoStart: BtnPlay.IsChecked == true);
        e.Handled = true;
    }

    // ==================== 推流控制与 Debug 开关 ====================

    public void SetStreaming(bool play)
    {
        BtnPlay.IsChecked = play;
    }

    public void TriggerGlobalReset()
    {
        BtnReset000_Click(this, new RoutedEventArgs());
    }

    private void BtnPlay_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (BtnPlay.IsChecked == true)
        {
            if (_isFreezeLogs) ToggleFreezeLogs.IsChecked = false;
            BtnPlay.Content = AppLocalizer.Get("Workspace.Action.Pause");
            RecomputeAdaptiveClock(_inFlightPacket?.RetryCount ?? 0);
            RescheduleTxTimer();
            TransmitNextPacket(forceStep: false); // 立即启动首包，无需等待首个 Timer 周期
        }
        else
        {
            BtnPlay.Content = AppLocalizer.Get("Workspace.Action.Play");
            _txTimer.Stop();
        }
    }

    private void BtnStepPkt_Click(object sender, RoutedEventArgs e)
    {
        BtnPlay.IsChecked = false;
        TransmitNextPacket(forceStep: true);
    }

    private async void BtnReset000_Click(object sender, RoutedEventArgs e)
    {
        _resetCts?.Cancel();
        _resetCts?.Dispose();
        var cts = new CancellationTokenSource();
        _resetCts = cts;

        BtnPlay.IsChecked = false;
        _txTimer.Stop();

        InitVram();
        _fedColumnsCount = 0;
        _lastFedColIndex = _writeMode == 127 ? 0 : (_sw - 1);
        _retransmitCount = _overwrittenCount = _parityErrorCount = 0;
        _floatWaveHistory.Clear();
        _rgbWaveHistory.Clear();
        UpdateLossStats();
        RecomputeAdaptiveClock(0);

        if (!_isDebugMode)
        {
            _hasReceivedRealAck = false;
            WaitingAvatarOverlay.Visibility = Visibility.Visible;
        }

        TxtMonFloat.Text = "+0.000000f (|f|=0.0000)";
        TxtMonSeq.Text = AppLocalizer.Get("Workspace.Mon.SeqZero");
        TxtMonCode.Text = AppLocalizer.Get("Workspace.Mon.CodeZero");
        TxtMonRxState.Text = AppLocalizer.Get("Workspace.Mon.RxStateReset");

        AppendLogs(
            AppLocalizer.Get("Workspace.Log.ResetTx"),
            AppLocalizer.Get("Workspace.Log.ResetRx"),
            AppLocalizer.Get("Workspace.Log.ResetDuplex"));
        UpdateColorReadoutAndWaves();
        RenderAllViews();

        // 双脉冲微扰归零：先发 0.0002f 穿透 VRChat 同值过滤，间隔 25ms 再发 0.0f 锁定复位态
        RealOscPacketEmit?.Invoke(this, (_plugin.ParameterName, 0.0002f));
        try
        {
            await System.Threading.Tasks.Task.Delay(25, cts.Token);
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            return;
        }
        RealOscPacketEmit?.Invoke(this, (_plugin.ParameterName, 0f));
    }

    private void LagSim_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _isModelLagging = ToggleLagSim.IsChecked == true;
        if (_isModelLagging && ParseInt(TxtDropRate.Text, 5) < 15) TxtDropRate.Text = "15";
        else if (!_isModelLagging) TxtDropRate.Text = "5";
        RecomputeAdaptiveClock(_inFlightPacket?.RetryCount ?? 0);
    }

    private void ArqGate_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _useArqFlowControl = ToggleArqGate.IsChecked == true;
        if (!_useArqFlowControl) _inFlightPacket = null;
    }

    private void ClockParam_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _useAdaptiveClock = ToggleAdaptiveClock.IsChecked == true;
        RecomputeAdaptiveClock(_inFlightPacket?.RetryCount ?? 0);
        if (BtnPlay.IsChecked == true) RescheduleTxTimer();
    }

    private async void BtnLagSpike_Click(object sender, RoutedEventArgs e)
    {
        string orig = TxtRxLatency.Text;
        TxtRxLatency.Text = "600";
        TxtMonRxState.Text = AppLocalizer.Get("Workspace.Mon.RxStateSpike");
        TxtMonRxState.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        AppendDuplexLog(AppLocalizer.Get("Workspace.Log.SpikeDuplex"));
        RecomputeAdaptiveClock(_inFlightPacket?.RetryCount ?? 0);

        await System.Threading.Tasks.Task.Delay(650);
        TxtRxLatency.Text = orig;
        RecomputeAdaptiveClock(_inFlightPacket?.RetryCount ?? 0);
    }

    private void FreezeLogs_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        _isFreezeLogs = ToggleFreezeLogs.IsChecked == true;
        if (_isFreezeLogs) { _wasPlayingBeforeFreeze = BtnPlay.IsChecked == true; BtnPlay.IsChecked = false; }
        else if (_wasPlayingBeforeFreeze) BtnPlay.IsChecked = true;
    }

    private void BtnCopyAllLogs_Click(object sender, RoutedEventArgs e)
    {
        string combined = $"=== TX ===\n{TxtLogTx.Text}\n\n=== RX ===\n{TxtLogRx.Text}\n\n=== DUPLEX ===\n{TxtLogDuplex.Text}";
        if (!string.IsNullOrWhiteSpace(combined)) Clipboard.SetText(combined);
    }

    private void BtnClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _txLogLines.Clear(); _rxLogLines.Clear(); _duplexLogLines.Clear();
        TxtLogTx.Clear(); TxtLogRx.Clear(); TxtLogDuplex.Clear();
        _retransmitCount = _overwrittenCount = _parityErrorCount = 0;
        UpdateLossStats();
    }

    // ==================== 显存与源矩阵构建（1024 防崩溃保护） ====================

    private void InitVram()
    {
        ApplyDimFromInputs();
        _vram = new Pixel20[_sw * _sh];
        for (int i = 0; i < _vram.Length; i++) _vram[i] = Pixel20.Black;
        _cursor = 0;
        _dirtyMask = default;
        _lastJumpOverlay = null;
        _txSeq = 0;
        _rxLastPolarity = 0;
        _busPendingPacket = null;
        _inFlightPacket = null;
        _packetQueue.Clear();
        _txPendingMask = default;
        _cursorMoves.Clear();
        _lastCursorMoveMs = null;
        _lastStepIntervalMs = null;
    }

    private void RebuildActiveSourceAndReset(bool autoStart)
    {
        BtnPlay.IsChecked = false;
        ApplyDimFromInputs();

        if (_sourceMode == "text") BuildTextSourceMatrix();
        else BuildImageSourceMatrix();

        InitVram();
        _fedColumnsCount = 0;
        _lastFedColIndex = _writeMode == 127 ? 0 : (_sw - 1);
        RecomputeAdaptiveClock(0);
        UpdateColorReadoutAndWaves();
        RenderAllViews();

        if (autoStart) BtnPlay.IsChecked = true;
    }

    private void BuildTextSourceMatrix()
    {
        string rawText = (TxtSourceText.Text ?? " ").Replace("\r", " ").Replace("\n", " ");
        if (string.IsNullOrEmpty(rawText)) rawText = " ";

        int ss = _sh <= 32 ? 4 : (_sh <= 128 ? 2 : 1);
        int hiH = Math.Min(MaxBitmapEdge, _sh * ss);
        double fontSize = Math.Max(6, Math.Round((_sh - 1) * ss * 0.88));

        var ft = new FormattedText(
            rawText,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI, Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            fontSize,
            Brushes.White,
            1.0);

        int maxCols = Math.Max(_sw, MaxBitmapEdge / ss);
        bool isLooping = ToggleLoop?.IsChecked == true;
        int trailPad = isLooping ? Math.Clamp(_sw / 6, 8, 16) : _sw;
        int contentCols = Math.Clamp((int)Math.Ceiling(ft.Width / ss), 1, Math.Max(1, maxCols - trailPad));
        _sourceWidth = Math.Min(contentCols + trailPad, maxCols);
        int hiW = Math.Clamp(_sourceWidth * ss, 1, MaxBitmapEdge);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, hiW, hiH));
            dc.DrawText(ft, new Point(0, (hiH - ft.Height) / 2.0));
        }

        var rtb = new RenderTargetBitmap(hiW, hiH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        byte[] px = new byte[hiW * hiH * 4];
        rtb.CopyPixels(px, hiW * 4, 0);

        bool rainbow = ToggleRainbow?.IsChecked == true;
        bool crisp = ToggleCrisp?.IsChecked == true;
        Pixel20 solidFg = _customTextColor20;

        _sourceMatrix = new Pixel20[_sourceWidth][];
        for (int x = 0; x < _sourceWidth; x++)
        {
            var col = new Pixel20[_sh];
            double tx = Math.Clamp(x / (double)Math.Max(1, contentCols), 0, 1);
            for (int y = 0; y < _sh; y++)
            {
                double sum = 0;
                int samples = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    int py = y * ss + sy;
                    if (py >= hiH) continue;
                    for (int sx = 0; sx < ss; sx++)
                    {
                        int pxIdx = x * ss + sx;
                        if (pxIdx >= hiW) continue;
                        sum += px[(py * hiW + pxIdx) * 4 + 2] / 255.0;
                        samples++;
                    }
                }

                double alpha = samples > 0 ? sum / samples : 0;
                alpha = crisp ? (alpha >= 0.45 ? 1.0 : 0.0) : Math.Pow(alpha, 0.85);

                Pixel20 fg = rainbow ? HslTo20((tx * 540.0 + (y / (double)_sh) * 55.0) % 360.0, 1.0, 0.52) : solidFg;
                col[y] = new Pixel20
                {
                    R = (int)Math.Round(1 + (fg.R - 1) * alpha),
                    G = (int)Math.Round(1 + (fg.G - 1) * alpha),
                    B = (int)Math.Round(1 + (fg.B - 1) * alpha)
                };
            }
            _sourceMatrix[x] = col;
        }

        TxtSrcPaneTitle.Text = AppLocalizer.Format("Workspace.SrcPane.Text", _sourceWidth, _sh);
    }

    private void BuildImageSourceMatrix()
    {
        if (_loadedImage == null)
        {
            _loadedImage = CreateDefaultDemoImage();
            SetupCropCanvas();
            ResetCropToTarget(use1to1: false);
        }

        var bgra = new FormatConvertedBitmap(_loadedImage, PixelFormats.Bgra32, null, 0);
        int iw = bgra.PixelWidth;
        int ih = bgra.PixelHeight;
        byte[] src = new byte[iw * ih * 4];
        bgra.CopyPixels(src, iw * 4, 0);

        bool nearest = ToggleNearestSample.IsChecked == true;
        _sourceWidth = _sw;
        _sourceMatrix = new Pixel20[_sw][];

        for (int px = 0; px < _sw; px++)
        {
            var col = new Pixel20[_sh];
            for (int py = 0; py < _sh; py++)
            {
                double r8 = 0, g8 = 0, b8 = 0;
                if (nearest)
                {
                    int sx = Math.Clamp((int)(_cropX + (px + 0.5) / _sw * _cropW), 0, iw - 1);
                    int sy = Math.Clamp((int)(_cropY + (py + 0.5) / _sh * _cropH), 0, ih - 1);
                    int idx = (sy * iw + sx) * 4;
                    b8 = src[idx]; g8 = src[idx + 1]; r8 = src[idx + 2];
                }
                else
                {
                    int x0 = Math.Clamp((int)(_cropX + px / (double)_sw * _cropW), 0, iw - 1);
                    int x1 = Math.Clamp(Math.Max(x0 + 1, (int)(_cropX + (px + 1) / (double)_sw * _cropW)), 1, iw);
                    int y0 = Math.Clamp((int)(_cropY + py / (double)_sh * _cropH), 0, ih - 1);
                    int y1 = Math.Clamp(Math.Max(y0 + 1, (int)(_cropY + (py + 1) / (double)_sh * _cropH)), 1, ih);
                    int count = 0;
                    for (int sy = y0; sy < y1; sy++)
                    {
                        for (int sx = x0; sx < x1; sx++)
                        {
                            int idx = (sy * iw + sx) * 4;
                            b8 += src[idx]; g8 += src[idx + 1]; r8 += src[idx + 2]; count++;
                        }
                    }
                    if (count > 0) { r8 /= count; g8 /= count; b8 /= count; }
                }

                col[py] = new Pixel20
                {
                    R = (int)Math.Round(r8 / 255.0 * 19.0) + 1,
                    G = (int)Math.Round(g8 / 255.0 * 19.0) + 1,
                    B = (int)Math.Round(b8 / 255.0 * 19.0) + 1
                };
            }
            _sourceMatrix[px] = col;
        }

        TxtSrcPaneTitle.Text = AppLocalizer.Format("Workspace.SrcPane.Image", _sw, _sh);
    }

    private static BitmapSource CreateDefaultDemoImage()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 160, 100));
            var grad = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromRgb(0xFF, 0x1E, 0x1E), 0.0),
                new(Color.FromRgb(0xFA, 0xCC, 0x15), 0.25),
                new(Color.FromRgb(0x22, 0xC5, 0x5E), 0.5),
                new(Color.FromRgb(0x06, 0xB6, 0xD4), 0.75),
                new(Color.FromRgb(0xA8, 0x55, 0xF7), 1.0)
            }, 0);
            dc.DrawRectangle(grad, null, new Rect(12, 10, 136, 26));
            for (int i = 0; i < 8; i++)
            {
                byte v = (byte)Math.Round(i / 7.0 * 255);
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(v, v, v)), null, new Rect(12 + i * 17, 46, 15, 16));
            }
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), null, new Rect(12, 70, 42, 18));
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xF4, 0x3F, 0x5E)), null, new Point(95, 79), 11, 11);
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), null, new Rect(120, 70, 28, 18));
        }
        var rtb = new RenderTargetBitmap(160, 100, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    // ==================== 发包打包与双工门控 ====================

    private bool EnqueueNextColumn()
    {
        if (_sourceMatrix.Length == 0) return false;
        if (_fedColumnsCount >= _sourceWidth)
        {
            if (ToggleLoop.IsChecked == true) _fedColumnsCount = 0;
            else { BtnPlay.IsChecked = false; return false; }
        }

        int colIdx, targetC;
        if (_writeMode == 127)
        {
            colIdx = _fedColumnsCount;
            targetC = 0;
            _packetQueue.Enqueue(new QueuedPacket { Code = 127, Desc = AppLocalizer.Format("Workspace.Code.ShiftLeftDesc", colIdx) });
            _txPendingMask = default;
        }
        else
        {
            targetC = _fedColumnsCount % _sw;
            colIdx = (_sw - 1) - targetC;
            if (targetC == 0 && _fedColumnsCount == 0)
            {
                _packetQueue.Enqueue(new QueuedPacket { Code = 126, Desc = AppLocalizer.Get("Workspace.Code.StaticDesc") });
                _txPendingMask = default;
            }
        }

        _lastFedColIndex = colIdx;
        _fedColumnsCount++;

        var targetCol = _sourceMatrix[Math.Clamp(colIdx, 0, _sourceWidth - 1)];
        bool greedy = ToggleGreedy.IsChecked == true;
        (int Step, int Code)[] stepTable = [(10, 85), (5, 84), (3, 83), (2, 82), (1, 81)];

        int r = 0;
        while (r < _sh)
        {
            int skipRun = 0;
            while (r + skipRun < _sh)
            {
                var dst = targetCol[r + skipRun];
                var cur = _writeMode == 127 ? Pixel20.Black : _vram[targetC * _sh + (r + skipRun)];
                if (dst.R == cur.R && dst.G == cur.G && dst.B == cur.B) skipRun++;
                else break;
            }

            if (skipRun > 0)
            {
                if (_writeMode == 127 && r + skipRun == _sh) break;
                int rem = skipRun;
                foreach (var (step, code) in stepTable)
                {
                    while (rem >= step)
                    {
                        _packetQueue.Enqueue(new QueuedPacket { Code = code, Desc = AppLocalizer.Format("Workspace.Code.StepDesc", step) });
                        _txPendingMask = default;
                        rem -= step;
                    }
                }
                r += skipRun;
                continue;
            }

            var d = targetCol[r];
            var c = _writeMode == 127 ? Pixel20.Black : _vram[targetC * _sh + r];

            if (greedy && d.R == d.G && d.G == d.B)
            {
                _packetQueue.Enqueue(new QueuedPacket { Code = 60 + d.R, Desc = AppLocalizer.Format("Workspace.Code.GrayDesc", d.R) });
                _txPendingMask = default;
                r++;
            }
            else
            {
                var chs = new List<(char Key, int Code, string Label)>();
                if (d.R != c.R) chs.Add(('r', d.R, AppLocalizer.Format("Workspace.Code.RedDesc", d.R)));
                if (d.G != c.G) chs.Add(('g', 20 + d.G, AppLocalizer.Format("Workspace.Code.GreenDesc", d.G)));
                if (d.B != c.B) chs.Add(('b', 40 + d.B, AppLocalizer.Format("Workspace.Code.BlueDesc", d.B)));

                if (_txPendingMask.Any)
                {
                    int hit = chs.FindIndex(x => (x.Key == 'r' && _txPendingMask.R) || (x.Key == 'g' && _txPendingMask.G) || (x.Key == 'b' && _txPendingMask.B));
                    if (hit > 0) { var item = chs[hit]; chs.RemoveAt(hit); chs.Insert(0, item); }
                    else if (hit == -1)
                    {
                        if (_txPendingMask.R) chs.Insert(0, ('r', d.R, AppLocalizer.Format("Workspace.Code.RedDesc", d.R)));
                        else if (_txPendingMask.G) chs.Insert(0, ('g', 20 + d.G, AppLocalizer.Format("Workspace.Code.GreenDesc", d.G)));
                        else if (_txPendingMask.B) chs.Insert(0, ('b', 40 + d.B, AppLocalizer.Format("Workspace.Code.BlueDesc", d.B)));
                    }
                }

                DirtyMask nextMask = default;
                foreach (var ch in chs)
                {
                    _packetQueue.Enqueue(new QueuedPacket { Code = ch.Code, Desc = ch.Label });
                    if (ch.Key == 'r') nextMask.R = true;
                    if (ch.Key == 'g') nextMask.G = true;
                    if (ch.Key == 'b') nextMask.B = true;
                }
                _txPendingMask = nextMask;
                r++;
            }
        }
        return true;
    }

    private void TransmitNextPacket(bool forceStep)
    {
        if (_isShutdown) return;

        long now = _clock.ElapsedMilliseconds;
        int timeoutMs = _continuousRetryWhenNoAck
            ? Math.Clamp(_noAckRetryIntervalMs, 40, 2000)
            : (_useAdaptiveClock ? _adaptiveTimeoutMs : Math.Max(30, ParseInt(TxtAckTimeout.Text, 60)));

        if (_useArqFlowControl && _inFlightPacket != null)
        {
            if (!forceStep && now - _inFlightPacket.LastSentMs < timeoutMs) return;

            _inFlightPacket.RetryCount++;
            _inFlightPacket.LastSentMs = now;
            _retransmitCount++;
            UpdateLossStats();
            RecomputeAdaptiveClock(_inFlightPacket.RetryCount);

            // 同一极性连续重传满 10 次仍无 Ack，自动翻转极性试探
            if (_inFlightPacket.RetryCount >= PolarityFlipRetryInterval &&
                _inFlightPacket.RetryCount % PolarityFlipRetryInterval == 0)
            {
                _inFlightPacket.Polarity = -_inFlightPacket.Polarity;
                _inFlightPacket.Sign = _inFlightPacket.Polarity > 0 ? "+" : "-";
                _inFlightPacket.BusFloat = _inFlightPacket.Polarity * (_inFlightPacket.Code / 127.0);
            }

            TxtMonCode.Text = AppLocalizer.Format("Workspace.Mon.CodeRetryFmt", _inFlightPacket.Sign, _inFlightPacket.Code, _inFlightPacket.RetryCount);
            RecordFloatWaveSample(Math.Abs(_inFlightPacket.BusFloat), CodeToColor(_inFlightPacket.Code));
            _busPendingPacket = _inFlightPacket;

            // 每次重传叠加 ±0.0004f 亚码距微扰（1/127=0.00787，不影响解码与极性），
            // 强制穿透 VRChat / Av3Emulator 的 OSC 相同 float 值丢弃过滤器
            float jitter = (_inFlightPacket.RetryCount % 2 == 1 ? 0.0004f : -0.0004f);
            float retryFloat = Math.Clamp((float)_inFlightPacket.BusFloat + jitter, -1f, 1f);
            if (_inFlightPacket.Polarity > 0 && retryFloat <= 0.005f) retryFloat = 0.006f;
            if (_inFlightPacket.Polarity < 0 && retryFloat >= -0.005f) retryFloat = -0.006f;

            RealOscPacketEmit?.Invoke(this, (_plugin.ParameterName, retryFloat));

            if (_isDebugMode)
            {
                AppendTxLog(AppLocalizer.Format("Workspace.Log.RetryTx", _inFlightPacket.Seq, _inFlightPacket.Sign, _inFlightPacket.Code));
                AppendDuplexLog(AppLocalizer.Format("Workspace.Log.RetryDuplex", timeoutMs, _inFlightPacket.Seq));
                ScheduleSimulatedModelReceive(_inFlightPacket);
            }
            return;
        }

        if (_packetQueue.Count == 0 && !EnqueueNextColumn()) return;

        var item = _packetQueue.Dequeue();
        _txSeq++;
        RecomputeAdaptiveClock(0);

        int polarity = (_txSeq % 2 == 1) ? 1 : -1;
        double busFloat = polarity * (item.Code / 127.0);
        string sign = polarity > 0 ? "+" : "-";
        string polText = AppLocalizer.Get(polarity > 0 ? "Workspace.Mon.PosPol" : "Workspace.Mon.NegPol");

        TxtMonFloat.Text = $"{(busFloat >= 0 ? "+" : "")}{busFloat:F6}f (|f|={Math.Abs(busFloat):F4})";
        RecordFloatWaveSample(Math.Abs(busFloat), CodeToColor(item.Code));
        TxtMonSeq.Text = AppLocalizer.Format("Workspace.Mon.SeqFmt", _txSeq, polText);
        TxtMonCode.Text = AppLocalizer.Format("Workspace.Mon.CodePktFmt", sign, item.Code, item.Desc);

        if (_isDebugMode && _busPendingPacket != null)
        {
            _overwrittenCount++;
            UpdateLossStats();
            AppendDuplexLog(AppLocalizer.Format("Workspace.Log.OverwriteDuplex", _busPendingPacket.Seq));
        }

        var pkt = new InFlightPacket
        {
            Seq = _txSeq,
            Polarity = polarity,
            Sign = sign,
            Code = item.Code,
            BusFloat = busFloat,
            Desc = item.Desc,
            FirstSentMs = now,
            LastSentMs = now
        };
        _busPendingPacket = pkt;
        _inFlightPacket = pkt;

        // 无论 Debug 还是普通模式，每次发包都真实发射 UDP OSC 报文
        RealOscPacketEmit?.Invoke(this, (_plugin.ParameterName, (float)busFloat));

        if (_isDebugMode)
        {
            AppendTxLog(AppLocalizer.Format("Workspace.Log.SendTx", pkt.Seq, sign, pkt.Code, busFloat, pkt.Desc));
            ScheduleSimulatedModelReceive(pkt);
        }
    }

    private async void ScheduleSimulatedModelReceive(InFlightPacket pkt)
    {
        int baseLatency = Math.Max(0, ParseInt(TxtRxLatency.Text, 15));
        int lagExtra = _isModelLagging ? _rng.Next(160, 400) : 0;
        int delay = baseLatency + lagExtra;
        int attempt = pkt.RetryCount;

        if (delay > 0)
        {
            await System.Threading.Tasks.Task.Delay(delay);
        }
        else
        {
            // 延迟设为 0ms 时走异步 Dispatcher 投递，绕开 Windows 15.6ms 定时器最小休眠粒度并防止同步递归爆栈
            await Dispatcher.Yield(DispatcherPriority.Background);
        }

        if (_isShutdown || !_isDebugMode) return;
        if (_busPendingPacket != pkt || pkt.RetryCount != attempt) return;

        int dropPct = Math.Clamp(ParseInt(TxtDropRate.Text, 5), 0, 90);
        if (dropPct > 0 && _rng.Next(100) < dropPct)
        {
            _busPendingPacket = null;
            AppendRxLog(AppLocalizer.Format("Workspace.Log.DropRx", pkt.Seq, pkt.Sign, pkt.Code));
            AppendDuplexLog(AppLocalizer.Format("Workspace.Log.DropDuplex", pkt.Seq));
            return;
        }

        ApplyPacketToModelVram(pkt);
    }

    private void ApplyPacketToModelVram(InFlightPacket pkt)
    {
        if (_isShutdown) return;

        _busPendingPacket = null;
        if (_inFlightPacket == pkt) _inFlightPacket = null;

        long rtt = Math.Max(1, _clock.ElapsedMilliseconds - pkt.FirstSentMs);
        _emaRttMs = _emaRttMs * 0.72 + Math.Min(3000, rtt) * 0.28;
        RecomputeAdaptiveClock(0);

        if (pkt.Code != 0 && _rxLastPolarity != 0 && pkt.Polarity == _rxLastPolarity)
        {
            _parityErrorCount++;
            UpdateLossStats();
        }
        _rxLastPolarity = pkt.Code == 0 ? 0 : pkt.Polarity;

        int total = _sw * _sh;
        int beforeCursor = _cursor;
        int moved = 0;
        _lastJumpOverlay = null;
        string res;

        void Advance(int steps) => _cursor = ((_cursor + steps) % total + total) % total;
        void SettleIfDirty()
        {
            if (!_dirtyMask.Any) return;
            Advance(1);
            _dirtyMask = default;
            moved++;
        }

        int code = pkt.Code;
        if (code == 0) { InitVram(); res = AppLocalizer.Get("Workspace.Code.ResetRes"); }
        else if (code is >= 1 and <= 20)
        {
            if (_dirtyMask.R) { Advance(1); _dirtyMask = default; moved++; }
            _vram[_cursor].R = code; _dirtyMask.R = true;
            res = AppLocalizer.Format("Workspace.Code.RedRes", _cursor, code);
        }
        else if (code is >= 21 and <= 40)
        {
            if (_dirtyMask.G) { Advance(1); _dirtyMask = default; moved++; }
            _vram[_cursor].G = code - 20; _dirtyMask.G = true;
            res = AppLocalizer.Format("Workspace.Code.GreenRes", _cursor, code - 20);
        }
        else if (code is >= 41 and <= 60)
        {
            if (_dirtyMask.B) { Advance(1); _dirtyMask = default; moved++; }
            _vram[_cursor].B = code - 40; _dirtyMask.B = true;
            res = AppLocalizer.Format("Workspace.Code.BlueRes", _cursor, code - 40);
        }
        else if (code is >= 61 and <= 80)
        {
            int g = code - 60;
            SettleIfDirty();
            _vram[_cursor] = new Pixel20 { R = g, G = g, B = g };
            Advance(1);
            _dirtyMask = default;
            moved++;
            res = AppLocalizer.Format("Workspace.Code.GrayRes", g, _cursor);
        }
        else if (code is >= 81 and <= 85)
        {
            int[] steps = [1, 2, 3, 5, 10];
            int st = steps[code - 81];
            SettleIfDirty();
            int start = _cursor;
            Advance(st);
            moved += st;
            if (st > 1) _lastJumpOverlay = (start, st);
            res = AppLocalizer.Format("Workspace.Code.StepRes", st, _cursor);
        }
        else if (code == 126) { SettleIfDirty(); res = AppLocalizer.Get("Workspace.Code.StaticRes"); }
        else if (code == 127)
        {
            SettleIfDirty();
            for (int c = _sw - 1; c >= 1; c--)
                for (int r = 0; r < _sh; r++)
                    _vram[c * _sh + r] = _vram[(c - 1) * _sh + r];
            for (int r = 0; r < _sh; r++) _vram[r] = Pixel20.Black;
            _cursor = 0;
            _dirtyMask = default;
            moved = 1;
            res = AppLocalizer.Get("Workspace.Code.ShiftLeftRes");
        }
        else res = AppLocalizer.Format("Workspace.Code.OtherRes", code);

        if (moved > 0 || _cursor != beforeCursor)
        {
            long now = _clock.ElapsedMilliseconds;
            if (_lastCursorMoveMs.HasValue) _lastStepIntervalMs = Math.Max(0.1, now - _lastCursorMoveMs.Value);
            _lastCursorMoveMs = now;
            _cursorMoves.Enqueue((now, Math.Max(moved, Math.Abs(_cursor - beforeCursor))));
        }

        string syncLabel = AppLocalizer.Get(_isModelLagging ? "Workspace.Mon.SyncArq" : "Workspace.Mon.Synced");
        TxtMonRxState.Text = AppLocalizer.Format(
            "Workspace.Mon.RxStateSyncFmt",
            syncLabel,
            _dirtyMask.R ? 1 : 0,
            _dirtyMask.G ? 1 : 0,
            _dirtyMask.B ? 1 : 0);
        TxtMonRxState.Foreground = new SolidColorBrush(_isModelLagging ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0x4A, 0xDE, 0x80));

        AppendRxLog(AppLocalizer.Format("Workspace.Log.AckRx", pkt.Seq, rtt, res));
        AppendDuplexLog(AppLocalizer.Format("Workspace.Log.AckDuplex", pkt.Seq, pkt.Sign, code, rtt, res));

        // 标记视觉脏位，交由 60fps 帧定时器批量重绘，避免每包分配位图引发 GC 卡顿
        _needVisualRefresh = true;

        // 满速半双工：收到 Ack 后零延迟立即触发下一包，不再干等轮询定时器
        if (BtnPlay.IsChecked == true && !_isFreezeLogs)
        {
            TransmitNextPacket(forceStep: false);
        }
    }

    // ==================== 示波器与防崩溃位图渲染 ====================

    private void RecordFloatWaveSample(double absVal, Color color)
    {
        _floatWaveHistory.Add((Math.Clamp(absVal, 0, 1), color));
        if (_floatWaveHistory.Count > WaveMaxPoints) _floatWaveHistory.RemoveAt(0);
        _needVisualRefresh = true;
    }

    private void UpdateColorReadoutAndWaves()
    {
        if (_vram.Length == 0) return;
        Pixel20 cur = _vram[Math.Clamp(_cursor, 0, _vram.Length - 1)];

        _rgbWaveHistory.Add(cur);
        if (_rgbWaveHistory.Count > WaveMaxPoints) _rgbWaveHistory.RemoveAt(0);

        Color rgb = PixelToColor(cur);
        WaveSwatchChip.Background = new SolidColorBrush(rgb);
        TxtWaveColor.Text = AppLocalizer.Format("Workspace.Wave.RgbFmt", rgb.R, rgb.G, rgb.B);
        TxtWaveColor.Foreground = new SolidColorBrush(rgb);
        TxtWaveLv20.Text = AppLocalizer.Format("Workspace.Wave.Lv20Fmt", cur.R, cur.G, cur.B);
        string gray = (cur.R == cur.G && cur.G == cur.B)
            ? AppLocalizer.Format("Workspace.Wave.GrayOn", 60 + cur.R)
            : AppLocalizer.Get("Workspace.Wave.GrayOff");
        TxtWaveCode80.Text = AppLocalizer.Format("Workspace.Wave.Code80Fmt", cur.R, 20 + cur.G, 40 + cur.B, gray);

        RenderFloatWave();
        RenderRgbWave();
    }

    private void RenderFloatWave()
    {
        const double w = 1100, h = 60;
        var dg = new DrawingGroup();
        using (var dc = dg.Open())
        {
            var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)), 1);
            dc.DrawLine(gridPen, new Point(0, h / 2), new Point(w, h / 2));
            dc.DrawLine(gridPen, new Point(0, h - 2), new Point(w, h - 2));

            if (_floatWaveHistory.Count > 1)
            {
                double stepX = w / (WaveMaxPoints - 1);
                int startIdx = Math.Max(0, WaveMaxPoints - _floatWaveHistory.Count);
                for (int i = 1; i < _floatWaveHistory.Count; i++)
                {
                    var p0 = _floatWaveHistory[i - 1];
                    var p1 = _floatWaveHistory[i];
                    dc.DrawLine(new Pen(new SolidColorBrush(p0.Color), 1.8),
                        new Point((startIdx + i - 1) * stepX, 4 + (h - 8) * (1 - p0.AbsVal)),
                        new Point((startIdx + i) * stepX, 4 + (h - 8) * (1 - p1.AbsVal)));
                }
            }
        }
        dg.Freeze();
        ImgFloatWave.Source = new DrawingImage(dg);
    }

    private void RenderRgbWave()
    {
        const double w = 1100, h = 60;
        var dg = new DrawingGroup();
        using (var dc = dg.Open())
        {
            var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)), 1);
            dc.DrawLine(gridPen, new Point(0, h / 2), new Point(w, h / 2));

            if (_rgbWaveHistory.Count > 1)
            {
                double stepX = w / (WaveMaxPoints - 1);
                int startIdx = Math.Max(0, WaveMaxPoints - _rgbWaveHistory.Count);
                var rPen = new Pen(new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)), 1.5);
                var gPen = new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), 1.5);
                var bPen = new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 1.5);

                for (int i = 1; i < _rgbWaveHistory.Count; i++)
                {
                    var p0 = _rgbWaveHistory[i - 1];
                    var p1 = _rgbWaveHistory[i];
                    double x0 = (startIdx + i - 1) * stepX;
                    double x1 = (startIdx + i) * stepX;
                    dc.DrawLine(rPen, new Point(x0, 6 + (h - 12) * (1 - (p0.R - 1) / 19.0)), new Point(x1, 6 + (h - 12) * (1 - (p1.R - 1) / 19.0)));
                    dc.DrawLine(gPen, new Point(x0, 6 + (h - 12) * (1 - (p0.G - 1) / 19.0)), new Point(x1, 6 + (h - 12) * (1 - (p1.G - 1) / 19.0)));
                    dc.DrawLine(bPen, new Point(x0, 6 + (h - 12) * (1 - (p0.B - 1) / 19.0)), new Point(x1, 6 + (h - 12) * (1 - (p1.B - 1) / 19.0)));
                }
            }
        }
        dg.Freeze();
        ImgRgbWave.Source = new DrawingImage(dg);
    }

    private void RenderAllViews()
    {
        if (_sourceMatrix.Length == 0 || _vram.Length == 0) return;

        int activeCol = Math.Clamp(_lastFedColIndex, 0, _sourceWidth - 1);

        // 1. 源矩阵渲染（严格封顶 MaxBitmapEdge，杜绝大分辨率崩溃）
        if (_sourceMode == "text")
        {
            int maxScaleW = Math.Max(1, MaxBitmapEdge / Math.Max(1, _sourceWidth));
            int maxScaleH = Math.Max(1, MaxBitmapEdge / Math.Max(1, _sh));
            int sScale = Math.Clamp(Math.Min(200 / Math.Max(1, _sh), Math.Min(maxScaleW, maxScaleH)), 1, 12);

            int bw = _sourceWidth * sScale;
            int bh = _sh * sScale;
            var srcBmp = new WriteableBitmap(bw, bh, 96, 96, PixelFormats.Bgra32, null);
            int sStride = bw * 4;
            byte[] sBuf = new byte[sStride * bh];

            for (int x = 0; x < _sourceWidth; x++)
                for (int y = 0; y < _sh; y++)
                    FillRect(sBuf, sStride, bw, bh, x * sScale, y * sScale, sScale, sScale, PixelToColor(_sourceMatrix[x][y]));

            DrawRectOutline(sBuf, sStride, bw, bh, activeCol * sScale, 0, sScale, bh, Color.FromRgb(0xF9, 0x73, 0x16), Math.Min(2, sScale));
            srcBmp.WritePixels(new Int32Rect(0, 0, bw, bh), sBuf, sStride, 0);
            ImgSourceMatrix.Source = srcBmp;
            if (SourceMatrixPanTransform != null)
                SourceMatrixPanTransform.X = -Math.Max(0, activeCol * sScale - 240);
        }
        else
        {
            int qScale = Math.Clamp(Math.Min(360 / Math.Max(_sw, _sh), MaxBitmapEdge / Math.Max(_sw, _sh)), 1, 16);
            int bw = _sw * qScale;
            int bh = _sh * qScale;
            var qBmp = new WriteableBitmap(bw, bh, 96, 96, PixelFormats.Bgra32, null);
            int qStride = bw * 4;
            byte[] qBuf = new byte[qStride * bh];

            for (int x = 0; x < _sw; x++)
                for (int y = 0; y < _sh; y++)
                    FillRect(qBuf, qStride, bw, bh, x * qScale, y * qScale, qScale, qScale, PixelToColor(_sourceMatrix[x][y]));

            DrawRectOutline(qBuf, qStride, bw, bh, activeCol * qScale, 0, qScale, bh, Color.FromRgb(0xF9, 0x73, 0x16), Math.Min(2, qScale));
            qBmp.WritePixels(new Int32Rect(0, 0, bw, bh), qBuf, qStride, 0);
            ImgQuantPreview.Source = qBmp;
        }

        // 2. 右侧 2D 显存渲染（1024×1024 时自动降到 1px/格，完全安全）
        int vScale = Math.Clamp(Math.Min(512 / Math.Max(_sw, _sh), MaxBitmapEdge / Math.Max(_sw, _sh)), 1, 20);
        int vw = _sw * vScale;
        int vh = _sh * vScale;
        var vpBmp = new WriteableBitmap(vw, vh, 96, 96, PixelFormats.Bgra32, null);
        int vStride = vw * 4;
        byte[] vBuf = new byte[vStride * vh];

        for (int c = 0; c < _sw; c++)
        {
            int screenX = (_sw - 1) - c;
            for (int r = 0; r < _sh; r++)
                FillRect(vBuf, vStride, vw, vh, screenX * vScale, r * vScale, vScale, vScale, PixelToColor(_vram[c * _sh + r]));
        }

        if (_lastJumpOverlay.HasValue)
        {
            for (int k = 0; k < _lastJumpOverlay.Value.Count; k++)
            {
                int jIdx = (_lastJumpOverlay.Value.Start + k) % (_sw * _sh);
                int jx = (_sw - 1) - (jIdx / _sh);
                int jr = jIdx % _sh;
                DrawRectOutline(vBuf, vStride, vw, vh, jx * vScale, jr * vScale, vScale, vScale, Color.FromRgb(0xC0, 0x84, 0xFC), Math.Min(2, vScale));
            }
        }

        int curC = _cursor / _sh;
        int curR = _cursor % _sh;
        DrawRectOutline(vBuf, vStride, vw, vh, ((_sw - 1) - curC) * vScale, curR * vScale, vScale, vScale, Color.FromRgb(0xFA, 0xCC, 0x15), Math.Min(2, vScale));
        int dot = Math.Clamp(vScale, 2, 5);
        FillRect(vBuf, vStride, vw, vh, vw - dot, 0, dot, dot, Color.FromRgb(0x4A, 0xDE, 0x80));

        vpBmp.WritePixels(new Int32Rect(0, 0, vw, vh), vBuf, vStride, 0);
        ImgVram2D.Source = vpBmp;

        TxtCursorStatus.Text = AppLocalizer.Format("Workspace.CursorStatus.Fmt", _cursor, curC, curR);
        TxtProgressInfo.Text = AppLocalizer.Format("Workspace.Progress.Fmt", _fedColumnsCount, _sourceWidth, _packetQueue.Count);

        // 3. Debug 模式 1D 灯带：只渲染游标附近最多 256 格窗口，杜绝超宽纹理崩溃
        if (_isDebugMode)
        {
            int total = _sw * _sh;
            int winCount = Math.Min(total, LinearStripWindowCells);
            int winStart = total <= LinearStripWindowCells
                ? 0
                : Math.Clamp(_cursor - winCount / 2, 0, total - winCount);

            int cellW = Math.Clamp(1100 / Math.Max(1, winCount), 4, 14);
            int cellH = 24;
            int lw = winCount * cellW;
            var linBmp = new WriteableBitmap(lw, cellH, 96, 96, PixelFormats.Bgra32, null);
            int lStride = lw * 4;
            byte[] lBuf = new byte[lStride * cellH];

            for (int k = 0; k < winCount; k++)
            {
                int idx = winStart + k;
                FillRect(lBuf, lStride, lw, cellH, k * cellW, 0, Math.Max(1, cellW - 1), cellH, PixelToColor(_vram[idx]));
                if (idx > 0 && idx % _sh == 0)
                    FillRect(lBuf, lStride, lw, cellH, k * cellW, 0, 1, cellH, Color.FromRgb(0x38, 0xBD, 0xF8));
            }

            int localCur = _cursor - winStart;
            if (localCur >= 0 && localCur < winCount)
                DrawRectOutline(lBuf, lStride, lw, cellH, localCur * cellW, 0, cellW, cellH, Color.FromRgb(0xFA, 0xCC, 0x15), 2);

            linBmp.WritePixels(new Int32Rect(0, 0, lw, cellH), lBuf, lStride, 0);
            ImgLinearStrip.Source = linBmp;
            TxtLinearInfo.Text = AppLocalizer.Format("Workspace.Linear.Fmt", total, winStart, winStart + winCount - 1, _cursor);
        }
    }

    // ==================== 时钟、日志与工具方法 ====================

    private void RecomputeAdaptiveClock(int retryCount)
    {
        int manualTo = Math.Max(15, ParseInt(TxtAckTimeout.Text, 60));
        int manualClk = Math.Max(2, ParseInt(TxtTxInterval.Text, 15));
        int rxSet = (_isDebugMode ? Math.Max(0, ParseInt(TxtRxLatency.Text, 15)) : 4) + (_isModelLagging ? 250 : 0);

        if (!_useAdaptiveClock)
        {
            _adaptiveTimeoutMs = manualTo;
            _adaptiveClockMs = manualClk;
        }
        else
        {
            double baseRef = Math.Max(_emaRttMs, rxSet);
            double rawTo = Math.Max(manualTo, Math.Max(baseRef * 2.4 + 30, rxSet + 35));
            double backoff = Math.Min(4.0, Math.Pow(1.45, Math.Max(0, retryCount)));
            _adaptiveTimeoutMs = Math.Clamp((int)Math.Round(rawTo * backoff), 25, 1800);
            _adaptiveClockMs = Math.Clamp((int)Math.Round(Math.Max(manualClk, _emaRttMs * 0.65 + (retryCount > 0 ? 25 : 4))), manualClk, 300);
        }

        if (_isDebugMode)
            TxtAdaptiveReadout.Text = AppLocalizer.Format("Workspace.Debug.AdaptiveReadoutFmt", _adaptiveTimeoutMs, _adaptiveClockMs);
    }

    private void RescheduleTxTimer()
    {
        int interval = _continuousRetryWhenNoAck
            ? Math.Clamp(_noAckRetryIntervalMs, 20, 2000)
            : (_useAdaptiveClock ? _adaptiveClockMs : Math.Max(2, ParseInt(TxtTxInterval.Text, 15)));
        _txTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(2, interval));
        if (!_txTimer.IsEnabled) _txTimer.Start();
    }

    private void OnUiFrameTick()
    {
        if (_needVisualRefresh)
        {
            _needVisualRefresh = false;
            UpdateColorReadoutAndWaves();
            RenderAllViews();
        }

        if (!_isDebugMode) return;

        long cutoff = _clock.ElapsedMilliseconds - 1000;
        while (_txTs.Count > 0 && _txTs.Peek() < cutoff) _txTs.Dequeue();
        while (_rxTs.Count > 0 && _rxTs.Peek() < cutoff) _rxTs.Dequeue();
        while (_duplexTs.Count > 0 && _duplexTs.Peek() < cutoff) _duplexTs.Dequeue();
        while (_cursorMoves.Count > 0 && _cursorMoves.Peek().TimeMs < cutoff) _cursorMoves.Dequeue();

        TxtRateTx.Text = AppLocalizer.Format("Workspace.Logs.RateFmt", (double)_txTs.Count);
        TxtRateRx.Text = AppLocalizer.Format("Workspace.Logs.RateFmt", (double)_rxTs.Count);
        TxtRateDuplex.Text = AppLocalizer.Format("Workspace.Logs.RateFmt", (double)_duplexTs.Count);

        int pxPerSec = _cursorMoves.Sum(m => m.DeltaPx);
        TxtCursorInterval.Text = _lastStepIntervalMs.HasValue
            ? AppLocalizer.Format("Workspace.Linear.IntervalFmt", _lastStepIntervalMs.Value)
            : AppLocalizer.Get("Workspace.Linear.IntervalInit");
        TxtCursorSpeed.Text = AppLocalizer.Format("Workspace.Linear.SpeedFmt", (double)pxPerSec);
        TxtEtaInfo.Text = AppLocalizer.Format("Workspace.Linear.EtaFmt", _packetQueue.Count, _adaptiveClockMs);
    }

    private void UpdateLossStats()
    {
        TxtMonLoss.Text = AppLocalizer.Format("Workspace.Mon.LossFmt", _retransmitCount, _overwrittenCount, _parityErrorCount);
        TxtMonLoss.Foreground = new SolidColorBrush(
            (_overwrittenCount > 0 || _parityErrorCount > 0) ? Color.FromRgb(0xF8, 0x71, 0x71)
            : (_retransmitCount > 0 ? Color.FromRgb(0xFB, 0x92, 0x3C) : Color.FromRgb(0xA1, 0xA1, 0xAA)));
    }

    private void AppendLogs(string tx, string rx, string duplex) { AppendTxLog(tx); AppendRxLog(rx); AppendDuplexLog(duplex); }

    private void AppendTxLog(string line) { if (!_isDebugMode) return; _txTs.Enqueue(_clock.ElapsedMilliseconds); PushLogLine(_txLogLines, TxtLogTx, line); }
    private void AppendRxLog(string line) { if (!_isDebugMode) return; _rxTs.Enqueue(_clock.ElapsedMilliseconds); PushLogLine(_rxLogLines, TxtLogRx, line); }
    private void AppendDuplexLog(string line) { if (!_isDebugMode) return; _duplexTs.Enqueue(_clock.ElapsedMilliseconds); PushLogLine(_duplexLogLines, TxtLogDuplex, line); }

    private void PushLogLine(Queue<string> queue, TextBox box, string line)
    {
        if (_isFreezeLogs) return;
        queue.Enqueue($"[{DateTime.Now:HH:mm:ss.ff}] {line}");
        while (queue.Count > MaxLogLines) queue.Dequeue();
        box.Text = string.Join("\n", queue);
        box.ScrollToEnd();
    }

    private static string DeriveAckAddress(string busParam)
    {
        string norm = busParam.Trim().TrimEnd('/');
        if (!norm.StartsWith('/')) norm = "/" + norm;
        string[] segs = norm.Split('/');
        for (int i = segs.Length - 1; i >= 0; i--)
        {
            if (string.Equals(segs[i], "Bus", StringComparison.OrdinalIgnoreCase))
            {
                segs[i] = "Ack";
                return string.Join('/', segs);
            }
        }
        return $"{norm}/Ack/0";
    }

    private static int ParseInt(string? raw, int fallback) => int.TryParse(raw?.Trim(), out int v) ? v : fallback;

    private static Color PixelToColor(Pixel20 p) => Color.FromRgb(
        (byte)Math.Round((p.R - 1) * 255.0 / 19.0),
        (byte)Math.Round((p.G - 1) * 255.0 / 19.0),
        (byte)Math.Round((p.B - 1) * 255.0 / 19.0));

    private static Color CodeToColor(int code)
    {
        if (code == 0) return Color.FromRgb(0x71, 0x71, 0x7A);
        if (code <= 20) return Color.FromRgb((byte)(code * 255 / 20), 56, 56);
        if (code <= 40) return Color.FromRgb(56, (byte)((code - 20) * 255 / 20), 92);
        if (code <= 60) return Color.FromRgb(56, 168, (byte)((code - 40) * 255 / 20));
        if (code <= 80) { byte v = (byte)((code - 60) * 255 / 20); return Color.FromRgb(v, v, v); }
        if (code <= 85) return Color.FromRgb(0xC0, 0x84, 0xFC);
        if (code == 126) return Color.FromRgb(0x38, 0xBD, 0xF8);
        if (code == 127) return Color.FromRgb(0xFA, 0xCC, 0x15);
        return Color.FromRgb(0xF5, 0x9E, 0x0B);
    }

    private static Pixel20 HslTo20(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2;
        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return new Pixel20
        {
            R = (int)Math.Round((r1 + m) * 19) + 1,
            G = (int)Math.Round((g1 + m) * 19) + 1,
            B = (int)Math.Round((b1 + m) * 19) + 1
        };
    }

    private static void FillRect(byte[] buf, int stride, int bw, int bh, int x, int y, int w, int h, Color c)
    {
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
        int x1 = Math.Min(bw, x + w), y1 = Math.Min(bh, y + h);
        for (int py = y0; py < y1; py++)
        {
            int row = py * stride;
            for (int px = x0; px < x1; px++)
            {
                int i = row + px * 4;
                buf[i] = c.B; buf[i + 1] = c.G; buf[i + 2] = c.R; buf[i + 3] = 255;
            }
        }
    }

    private static void DrawRectOutline(byte[] buf, int stride, int bw, int bh, int x, int y, int w, int h, Color c, int thick)
    {
        for (int t = 0; t < thick; t++)
        {
            for (int px = x; px < x + w; px++)
            {
                SetPx(buf, stride, bw, bh, px, y + t, c);
                SetPx(buf, stride, bw, bh, px, y + h - 1 - t, c);
            }
            for (int py = y; py < y + h; py++)
            {
                SetPx(buf, stride, bw, bh, x + t, py, c);
                SetPx(buf, stride, bw, bh, x + w - 1 - t, py, c);
            }
        }
    }

    private static void SetPx(byte[] buf, int stride, int bw, int bh, int x, int y, Color c)
    {
        if (x < 0 || x >= bw || y < 0 || y >= bh) return;
        int i = y * stride + x * 4;
        buf[i] = c.B; buf[i + 1] = c.G; buf[i + 2] = c.R; buf[i + 3] = 255;
    }
}