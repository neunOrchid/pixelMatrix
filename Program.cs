using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using pixelMatrix.Core;
using pixelMatrix.UI.Animations;
using pixelMatrix.UI.Bars;
using pixelMatrix.UI.Views;
using pixelMatrix.UI.Windows;

namespace pixelMatrix;

public static class Program
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    private const uint NIF_ICON = 0x0002;
    private const uint NIF_MESSAGE = 0x0001;
    private const uint NIF_TIP = 0x0004;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [STAThread]
    public static void Main(string[] args)
    {
        var app = new Application();
        var mainWindow = new MainWindow();

        var backdropMotion = new BackdropMotionController(mainWindow.DecorCanvas);
        backdropMotion.TransitionTo(ToolBarTarget.Dashboard, animate: false);

        var sideToolBar = new SideToolBar
        {
            Width = 64,
            Height = 766,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 32, 0, 0),
            BackdropMotion = backdropMotion
        };
        Panel.SetZIndex(sideToolBar, 15);
        mainWindow.RootGrid.Children.Add(sideToolBar);

        var dashboardView = new DashboardView();
        var deviceShowcase = new DeviceShowcaseView();
        var settingsView = new SettingsView();
        var oscUdpService = new OscUdpService();

        // 启动默认显示 Dashboard
        mainWindow.SetContent(dashboardView);

        // 同步 9002 旁路镜像初始状态
        oscUdpService.IsMirror9002Enabled = settingsView.IsOscMirror9002;

        // 程序启动时立即开启全局 OSC 监听（默认 9001），确保在任何页面均可捕获实时设备信号
        oscUdpService.EnsureListening(settingsView.DefaultRxPort);

        oscUdpService.BoolParameterReceived += (_, msg) =>
        {
            if (msg.Address.Contains("/Ack", StringComparison.OrdinalIgnoreCase))
            {
                DeviceWorkspaceView.DispatchRealAckToAll(msg.Address, msg.Value);
            }
        };

        settingsView.DebugModeChanged += (_, isDebug) =>
        {
            deviceShowcase.IncludeDebugDevice = isDebug;
            deviceShowcase.RefreshPlugins();
        };

        settingsView.OscMirror9002Changed += (_, enabled) =>
        {
            oscUdpService.IsMirror9002Enabled = enabled;
        };

        deviceShowcase.PluginClicked += (_, plugin) =>
        {
            // 确保端口与当前设置同步（若用户在 Settings 里改过端口）
            oscUdpService.EnsureListening(settingsView.DefaultRxPort);

            bool openAsDebug = settingsView.IsDebugMode || plugin.IsDebug;
            bool isNew = true;
            foreach (var existing in DeviceWorkspaceView.ActiveWorkspaces)
            {
                if (string.Equals(existing.ActiveParameterName, plugin.ParameterName, StringComparison.Ordinal))
                {
                    isNew = false;
                    break;
                }
            }

            var workspace = DeviceWorkspaceView.GetOrCreate(
                plugin,
                isDebugMode: openAsDebug,
                oscEmitter: (addr, val) =>
                {
                    oscUdpService.SendFloat(
                        settingsView.DefaultHost,
                        settingsView.DefaultTxPort,
                        addr,
                        val);
                });

            if (isNew)
            {
                workspace.BackRequested += (_, _) =>
                {
                    deviceShowcase.RefreshPlugins();
                    mainWindow.SetContent(deviceShowcase);
                };
            }

            mainWindow.SetContent(workspace);
        };

        deviceShowcase.AddPluginClicked += (_, _) =>
        {
            var addDialog = new AddUserPluginWindow
            {
                Owner = mainWindow
            };

            if (addDialog.ShowDialog() == true)
            {
                deviceShowcase.RefreshPlugins();
            }
        };

        sideToolBar.NavigationRequested += (_, target) =>
        {
            // 切换导航时不销毁工作区实例，保持后台推流不断线
            switch (target)
            {
                case ToolBarTarget.Dashboard:
                    dashboardView.RefreshDashboard();
                    mainWindow.SetContent(dashboardView);
                    break;
                case ToolBarTarget.Device:
                    // 每次切回设备页也确保使用最新端口监听
                    oscUdpService.EnsureListening(settingsView.DefaultRxPort);
                    deviceShowcase.RefreshPlugins();
                    mainWindow.SetContent(deviceShowcase);
                    break;
                case ToolBarTarget.Settings:
                    mainWindow.SetContent(settingsView);
                    break;
            }
        };

        IntPtr hIcon = IntPtr.Zero;
        NOTIFYICONDATA nid = default;
        HwndSource? hwndSource = null;

        mainWindow.SourceInitialized += (_, _) =>
        {
            hwndSource = (HwndSource)PresentationSource.FromVisual(mainWindow);
            if (hwndSource == null) return;

            string iconPath = Path.Combine(AppContext.BaseDirectory, @"UI\icon\Icon.ico");
            if (File.Exists(iconPath))
            {
                hIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
            }

            nid = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = hwndSource.Handle,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_TIP | (hIcon != IntPtr.Zero ? NIF_ICON : 0),
                uCallbackMessage = WM_TRAYICON,
                hIcon = hIcon,
                szTip = "pixelMatrix"
            };

            Shell_NotifyIcon(NIM_ADD, ref nid);
            hwndSource.AddHook(WndProc);
        };

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_TRAYICON)
            {
                int mouseMsg = (int)((long)lParam & 0xFFFF);
                if (mouseMsg == WM_LBUTTONDBLCLK)
                {
                    if (mainWindow.WindowState == WindowState.Minimized)
                        mainWindow.WindowState = WindowState.Normal;
                    mainWindow.Show();
                    ShowWindow(hwnd, SW_RESTORE);
                    SetForegroundWindow(hwnd);
                    handled = true;
                }
                else if (mouseMsg == WM_RBUTTONUP)
                {
                    var menu = new ContextMenu();
                    var showItem = new MenuItem { Header = "显示主窗口" };
                    showItem.Click += (_, _) =>
                    {
                        if (mainWindow.WindowState == WindowState.Minimized)
                            mainWindow.WindowState = WindowState.Normal;
                        mainWindow.Show();
                        ShowWindow(hwnd, SW_SHOW);
                        SetForegroundWindow(hwnd);
                    };

                    var exitItem = new MenuItem { Header = "退出" };
                    exitItem.Click += (_, _) => mainWindow.Close();

                    menu.Items.Add(showItem);
                    menu.Items.Add(exitItem);
                    menu.IsOpen = true;
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        mainWindow.Closed += (_, _) =>
        {
            DeviceWorkspaceView.ShutdownAll();
            oscUdpService.Dispose();

            if (hwndSource != null)
            {
                Shell_NotifyIcon(NIM_DELETE, ref nid);
                hwndSource.Dispose();
            }
            if (hIcon != IntPtr.Zero)
            {
                DestroyIcon(hIcon);
            }
        };

        app.Run(mainWindow);
    }
}