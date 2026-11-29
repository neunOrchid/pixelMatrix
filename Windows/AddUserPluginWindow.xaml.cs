using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using pixelMatrix.Core;

namespace pixelMatrix.UI.Windows;

public partial class AddUserPluginWindow : Window
{
    private const string OscPrefix = "/avatar/parameters/";

    public ProfilePluginInfo? CreatedPlugin { get; private set; }

    public AddUserPluginWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UpdateDerivedPreview();
            TxtDeviceName.Focus();
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void TxtParameterName_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateDerivedPreview();
    }

    private void UpdateDerivedPreview()
    {
        if (TxtDerivedBus == null || TxtDerivedAck == null || TxtDerivedFlash == null || TxtValidationHint == null)
            return;

        string raw = TxtParameterName.Text.Trim();
        var (busAddr, ackAddr, flashAddr, hasExplicitBusSegment) = DeriveOscEndpoints(raw);

        TxtDerivedBus.Text = busAddr;
        TxtDerivedAck.Text = ackAddr;
        TxtDerivedFlash.Text = flashAddr;

        string vrcShortAck = ackAddr.StartsWith(OscPrefix, StringComparison.Ordinal)
            ? ackAddr[OscPrefix.Length..]
            : ackAddr.TrimStart('/');

        if (string.IsNullOrWhiteSpace(raw))
        {
            TxtValidationHint.Text = "• 请输入模型的 Bus 发送参数路径（例如 pixelMatrix/MyAvatar/16x10/Bus/0）。";
        }
        else if (!hasExplicitBusSegment)
        {
            TxtValidationHint.Text =
                $"• 检测到未包含 /Bus 段，已按规范自动补全通道后缀。\n" +
                $"• Unity 参数表中的回执名称应为：{vrcShortAck}（Bool，取消勾选 Synced，由 FX 状态机做 0/1 电平交替翻转）。";
        }
        else
        {
            TxtValidationHint.Text =
                $"• Unity 参数表中的回执名称应为：{vrcShortAck}\n" +
                $"• 类型须为 Bool 且取消勾选 Synced（0 bits 同步开销）；Ack 严禁发瞬时脉冲，须在写入显存后做 0/1 电平交替翻转。";
        }
    }

    private static (string Bus, string Ack, string Flash, bool HasExplicitBus) DeriveOscEndpoints(string rawInput)
    {
        string normalized = rawInput.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return (
                "/avatar/parameters/pixelMatrix/Custom/16x10/Bus/0",
                "/avatar/parameters/pixelMatrix/Custom/16x10/Ack/0",
                "/avatar/parameters/pixelMatrix/Custom/16x10/Flash/0",
                true
            );
        }

        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;

        if (!normalized.StartsWith(OscPrefix, StringComparison.OrdinalIgnoreCase))
            normalized = OscPrefix + normalized.TrimStart('/');

        normalized = normalized.TrimEnd('/');

        // 匹配 .../Bus/{ID} 或 .../Bus
        string[] segments = normalized.Split('/');
        int busIdx = -1;
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            if (string.Equals(segments[i], "Bus", StringComparison.OrdinalIgnoreCase))
            {
                busIdx = i;
                break;
            }
        }

        if (busIdx >= 0)
        {
            string[] ackSegs = (string[])segments.Clone();
            ackSegs[busIdx] = "Ack";

            string[] flashSegs = (string[])segments.Clone();
            flashSegs[busIdx] = "Flash";

            return (
                string.Join('/', segments),
                string.Join('/', ackSegs),
                string.Join('/', flashSegs),
                true
            );
        }

        // 未显式写出 /Bus 时，按 pixelMatrix/{Model}/{W}x{H} 基础前缀自动派生 /Bus/0, /Ack/0, /Flash/0
        return (
            $"{normalized}/Bus/0",
            $"{normalized}/Ack/0",
            $"{normalized}/Flash/0",
            false
        );
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        string displayName = TxtDeviceName.Text.Trim();
        string rawParam = TxtParameterName.Text.Trim();

        if (string.IsNullOrWhiteSpace(displayName))
        {
            ShowError("请输入设备名称");
            TxtDeviceName.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(rawParam))
        {
            ShowError("请输入 OSC 发送参数名");
            TxtParameterName.Focus();
            return;
        }

        var (busAddr, _, _, _) = DeriveOscEndpoints(rawParam);

        try
        {
            string userProfilesRoot = Path.Combine(AppContext.BaseDirectory, "DocsAndProfiles", "UserProfiles");
            Directory.CreateDirectory(userProfilesRoot);

            string safeFolder = SanitizeFolderName(displayName);
            string targetDir = Path.Combine(userProfilesRoot, safeFolder);
            int suffix = 1;
            while (Directory.Exists(targetDir))
            {
                targetDir = Path.Combine(userProfilesRoot, $"{safeFolder}_{suffix++}");
            }

            Directory.CreateDirectory(targetDir);

            // 用户自建仅保存名称与发送总线参数名，不包含自定义分辨率/封面等官方高级配置
            var payload = new
            {
                name = displayName,
                parameterName = busAddr
            };

            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            File.WriteAllText(Path.Combine(targetDir, "profile.json"), json, Encoding.UTF8);

            CreatedPlugin = new ProfilePluginInfo
            {
                Id = $"user:{Path.GetFileName(targetDir)}",
                DisplayName = displayName,
                ParameterName = busAddr,
                IsOfficial = false,
                IsDebug = false,
                FolderPath = targetDir
            };

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowError($"创建失败：{ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        TxtErrorTip.Text = message;
        TxtErrorTip.Visibility = Visibility.Visible;
    }

    private static string SanitizeFolderName(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string cleaned = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "CustomDevice" : cleaned;
    }
}