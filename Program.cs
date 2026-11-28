using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using pixelMatrix.UI.Bars;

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

        var sideToolBar = new SideToolBar
        {
            Width = 64,
            Height = 766,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 32, 0, 0)
        };
        Panel.SetZIndex(sideToolBar, 15);
        mainWindow.RootGrid.Children.Add(sideToolBar);

        sideToolBar.NavigationRequested += (_, target) =>
        {
            switch (target)
            {
                case ToolBarTarget.Dashboard:
                    break;
                case ToolBarTarget.Device:
                    break;
                case ToolBarTarget.Settings:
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