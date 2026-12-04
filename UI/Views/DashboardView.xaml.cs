using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace pixelMatrix.UI.Views;

public partial class DashboardView : UserControl
{
    private const string BoothProductUrl = "https://neunorchid.booth.pm/";

    private static readonly string[] OrderedLogoFileNames =
    [
        "pixelMatrix_Sq_Bright.png",
        "pixelMatrix_Sq_Dark.png",
        "pixelMatrix_Square_DarkPurple_White_361x361.png",
        "pixelMatrix_Square_Grey_BrightPurple_361x361.png"
    ];

    public DashboardView()
    {
        InitializeComponent();
        LoadFourLogos();
    }

    public void RefreshDashboard()
    {
        // 保持接口兼容，后续独立审计窗口分离后再按需扩展
    }

    private static string? FindLogoDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "DocsAndProfiles", "Logo");
            if (Directory.Exists(candidate)) return candidate;

            dir = dir.Parent;
        }
        return null;
    }

    private void LoadFourLogos()
    {
        string? logoDir = FindLogoDirectory();
        if (logoDir == null) return;

        Image[] imgSlots = [ImgLogo0, ImgLogo1, ImgLogo2, ImgLogo3];

        for (int i = 0; i < OrderedLogoFileNames.Length; i++)
        {
            string path = Path.Combine(logoDir, OrderedLogoFileNames[i]);
            if (!File.Exists(path)) continue;

            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();

                imgSlots[i].Source = bmp;
            }
            catch
            {
                // 跳过异常图片
            }
        }
    }

    private void BtnOpenBooth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(BoothProductUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开浏览器：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}