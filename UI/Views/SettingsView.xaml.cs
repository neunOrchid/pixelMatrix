using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using pixelMatrix.UI.Localization;

namespace pixelMatrix.UI.Views;

public partial class SettingsView : UserControl
{
    public event EventHandler<bool>? DebugModeChanged;
    public event EventHandler<bool>? OscMirror9002Changed;

    public bool IsDebugMode => BtnToggleDebug.IsChecked == true;
    public bool IsOscMirror9002 => BtnToggleOscMirror9002.IsChecked == true;
    public bool IsAutoScanOsc => BtnToggleAutoScan.IsChecked == true;
    public string DefaultHost => TxtDefaultHost.Text.Trim();
    public int DefaultTxPort => int.TryParse(TxtDefaultTxPort.Text.Trim(), out int p) ? Math.Clamp(p, 1, 65535) : 9000;
    public int DefaultRxPort => int.TryParse(TxtDefaultRxPort.Text.Trim(), out int p) ? Math.Clamp(p, 1, 65535) : 9001;

    public SettingsView()
    {
        InitializeComponent();

        string profilesDir = Path.Combine(AppContext.BaseDirectory, "DocsAndProfiles");
        TxtProfilesPath.Text = profilesDir;

        LoadAboutInfo(profilesDir);

        Loaded += (_, _) => MoveLangCursorTo(GetActiveLangButton(), animate: false);
        ApplyLocalization();
    }

    private void LoadAboutInfo(string profilesDir)
    {
        try
        {
            Directory.CreateDirectory(profilesDir);
            string jsonPath = Path.Combine(profilesDir, "about.json");

            if (!File.Exists(jsonPath))
            {
                string defaultJson = """
                    {
                      "version": "v0.1.0-pre",
                      "buildDate": "2026-12-01",
                      "message": "感谢体验 pixelMatrix 先行版！如有模型适配或协议问题，欢迎通过 Booth 主页联系反馈。"
                    }
                    """;
                File.WriteAllText(jsonPath, defaultJson, Encoding.UTF8);
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            var root = doc.RootElement;

            if (root.TryGetProperty("version", out var verProp) && verProp.ValueKind == JsonValueKind.String)
                TxtAppVersion.Text = verProp.GetString() ?? "v0.1.0-pre";

            if (root.TryGetProperty("buildDate", out var dateProp) && dateProp.ValueKind == JsonValueKind.String)
                TxtBuildDate.Text = dateProp.GetString() ?? string.Empty;

            if (root.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                TxtAuthorMessage.Text = msgProp.GetString() ?? string.Empty;
        }
        catch
        {
            // JSON 格式异常时保留 XAML 默认占位文本
        }
    }

    private RadioButton GetActiveLangButton()
    {
        if (RbLangZhTw?.IsChecked == true) return RbLangZhTw;
        if (RbLangEn?.IsChecked == true) return RbLangEn;
        if (RbLangJa?.IsChecked == true) return RbLangJa;
        return RbLangZhCn;
    }

    private void MoveLangCursorTo(RadioButton? targetButton, bool animate)
    {
        if (targetButton == null || !targetButton.IsLoaded || !LangBarGrid.IsLoaded)
            return;

        Point topLeft = targetButton.TranslatePoint(new Point(0, 0), LangBarGrid);
        double targetX = topLeft.X;

        if (!animate)
        {
            LangCursorTransform.BeginAnimation(TranslateTransform.XProperty, null);
            LangCursorTransform.X = targetX;
            return;
        }

        var animation = new DoubleAnimation
        {
            To = targetX,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        LangCursorTransform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void LangRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb)
        {
            MoveLangCursorTo(rb, animate: true);
        }

        if (TxtPageHeader == null) return;

        AppLanguage lang = AppLanguage.ZhCn;
        if (sender == RbLangZhTw) lang = AppLanguage.ZhTw;
        else if (sender == RbLangEn) lang = AppLanguage.En;
        else if (sender == RbLangJa) lang = AppLanguage.Ja;

        AppLocalizer.SetLanguage(lang);
        ApplyLocalization();
    }

    public void ApplyLocalization()
    {
        if (TxtPageHeader == null || TxtSecOsc == null || TxtDevDebugDesc == null) return;

        TxtPageHeader.Text = AppLocalizer.Get("Settings.Header");
        TxtPageSubHeader.Text = AppLocalizer.Get("Settings.SubHeader");
        TxtSecLang.Text = AppLocalizer.Get("Settings.Sec.Lang");
        TxtSecOsc.Text = AppLocalizer.Get("Settings.Sec.Osc");
        TxtOscEndpointTitle.Text = AppLocalizer.Get("Settings.Osc.EndpointTitle");
        TxtOscEndpointDesc.Text = AppLocalizer.Get("Settings.Osc.EndpointDesc");
        TxtOscAutoScanTitle.Text = AppLocalizer.Get("Settings.Osc.AutoScanTitle");
        TxtOscAutoScanDesc.Text = AppLocalizer.Get("Settings.Osc.AutoScanDesc");
        TxtSecDir.Text = AppLocalizer.Get("Settings.Sec.Dir");
        TxtDirProfilesTitle.Text = AppLocalizer.Get("Settings.Dir.ProfilesTitle");
        BtnOpenProfilesDir.Content = AppLocalizer.Get("Settings.Dir.OpenBtn");
        TxtSecDev.Text = AppLocalizer.Get("Settings.Sec.Dev");
        TxtDevDebugTitle.Text = AppLocalizer.Get("Settings.Dev.DebugTitle");
        TxtDevDebugDesc.Text = AppLocalizer.Get("Settings.Dev.DebugDesc");
        TxtDevMirror9002Title.Text = AppLocalizer.Get("Settings.Dev.Mirror9002Title");
        TxtDevMirror9002Desc.Text = AppLocalizer.Get("Settings.Dev.Mirror9002Desc");
    }

    private void BtnToggleDebug_Changed(object sender, RoutedEventArgs e)
    {
        DebugModeChanged?.Invoke(this, BtnToggleDebug.IsChecked == true);
    }

    private void BtnToggleOscMirror9002_Changed(object sender, RoutedEventArgs e)
    {
        OscMirror9002Changed?.Invoke(this, BtnToggleOscMirror9002.IsChecked == true);
    }

    private void BtnOpenProfilesDir_Click(object sender, RoutedEventArgs e)
    {
        string profilesDir = Path.Combine(AppContext.BaseDirectory, "DocsAndProfiles");
        Directory.CreateDirectory(Path.Combine(profilesDir, "OfficialProfiles"));
        Directory.CreateDirectory(Path.Combine(profilesDir, "UserProfiles"));

        Process.Start(new ProcessStartInfo
        {
            FileName = profilesDir,
            UseShellExecute = true
        });
    }
}