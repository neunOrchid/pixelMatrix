using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace pixelMatrix.Core;

public sealed record OfficialDescriptor(
    string Model,
    int Width,
    int Height,
    int InstanceId,
    string BusAddress,
    string AckAddress,
    string FlashAddress,
    bool HasFlashParameter);

public static partial class OfficialProtocolInspector
{
    public const string OfficialRootPrefix = "/avatar/parameters/official_pixelMatrix";

    // 仅匹配唯一官方规范：/avatar/parameters/official_pixelMatrix/{Model}/{W}x{H}/{ParamName}/{ID}
    [GeneratedRegex(
        @"^/avatar/parameters/official_pixelMatrix/(?<Model>[A-Za-z0-9_-]+)/(?<W>\d+)x(?<H>\d+)/(?<Param>Bus|Ack|Flash)/(?<ID>\d+)$",
        RegexOptions.Compiled)]
    private static partial Regex OfficialParamRegex();

    // 内存级实时在线设备注册表：通过 UDP 收到的官方命名空间心跳/Ack 自动发现
    private static readonly ConcurrentDictionary<string, ProfilePluginInfo> LiveDetectedDevices = new(StringComparer.Ordinal);

    /// <summary>
    /// 当通过实时 UDP 信号发现新官方设备或切模型清空设备时触发。
    /// </summary>
    public static event Action? LiveDevicesChanged;

    /// <summary>
    /// 供全局 UDP 接收线程调用：每当收到任何 OSC 消息时传入地址，
    /// 若命中官方命名空间（Bus / Ack / Flash），自动提取规格并注册为在线官方设备。
    /// </summary>
    public static bool TryRegisterFromLiveOscMessage(string? oscAddress)
    {
        if (!TryInferFromAnyOfficialAddress(oscAddress, out var desc, out _) || desc is null)
            return false;

        if (LiveDetectedDevices.ContainsKey(desc.BusAddress))
            return false;

        var info = new ProfilePluginInfo
        {
            Id = $"live-official:{desc.Model}:{desc.Width}x{desc.Height}:{desc.InstanceId}",
            DisplayName = desc.InstanceId == 0 ? $"{desc.Model} (Live)" : $"{desc.Model} #{desc.InstanceId} (Live)",
            Description = $"通过实时 OSC 信号发现 | 规格 {desc.Width}×{desc.Height} | Ack: {desc.AckAddress}",
            ParameterName = desc.BusAddress,
            Width = desc.Width,
            Height = desc.Height,
            IsOfficial = true,
            IsDebug = false,
            FolderPath = AppContext.BaseDirectory,
            CoverImagePath = null
        };

        bool added = LiveDetectedDevices.TryAdd(desc.BusAddress, info);
        if (added)
        {
            LiveDevicesChanged?.Invoke();
        }
        return added;
    }

    /// <summary>
    /// 清空已缓存的实时发现设备列表（例如切换模型或重置连接时调用）。
    /// </summary>
    public static void ClearLiveDetectedDevices()
    {
        if (!LiveDetectedDevices.IsEmpty)
        {
            LiveDetectedDevices.Clear();
            LiveDevicesChanged?.Invoke();
        }
    }

    /// <summary>
    /// 校验并解析单个 OSC Bus 参数地址是否符合 official_pixelMatrix 官方自描述规范。
    /// </summary>
    public static bool TryParseOfficialBusAddress(string? oscAddress, out OfficialDescriptor? descriptor)
    {
        descriptor = null;
        if (!TryInferFromAnyOfficialAddress(oscAddress, out var parsed, out string role) ||
            parsed is null || role != "Bus")
        {
            return false;
        }

        descriptor = parsed;
        return true;
    }

    /// <summary>
    /// 从任意一条官方命名空间地址（Bus / Ack / Flash 均可）反推出完整设备规格。
    /// </summary>
    public static bool TryInferFromAnyOfficialAddress(string? oscAddress, out OfficialDescriptor? descriptor, out string paramRole)
    {
        descriptor = null;
        paramRole = string.Empty;
        if (string.IsNullOrWhiteSpace(oscAddress)) return false;

        string normalized = oscAddress.Trim();
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        if (!normalized.StartsWith("/avatar/parameters/", StringComparison.Ordinal))
            normalized = "/avatar/parameters" + normalized;

        var match = OfficialParamRegex().Match(normalized);
        if (!match.Success) return false;

        string model = match.Groups["Model"].Value;
        paramRole = match.Groups["Param"].Value;
        if (!int.TryParse(match.Groups["W"].Value, out int w) ||
            !int.TryParse(match.Groups["H"].Value, out int h) ||
            !int.TryParse(match.Groups["ID"].Value, out int id))
        {
            return false;
        }

        if (w is < 2 or > 1024 || h is < 2 or > 1024) return false;

        string prefix = $"{OfficialRootPrefix}/{model}/{w}x{h}";
        descriptor = new OfficialDescriptor(
            Model: model,
            Width: w,
            Height: h,
            InstanceId: id,
            BusAddress: $"{prefix}/Bus/{id}",
            AckAddress: $"{prefix}/Ack/{id}",
            FlashAddress: $"{prefix}/Flash/{id}",
            HasFlashParameter: false);

        return true;
    }

    /// <summary>
    /// 合并实时 UDP 探测结果与本机 VRChat OSC 缓存，仅返回实际识别到的官方设备。
    /// 没识别到任何官方设备时返回空列表。
    /// </summary>
    public static List<ProfilePluginInfo> InferInstalledOfficialDevices()
    {
        var results = new List<ProfilePluginInfo>();
        var seenBus = new HashSet<string>(StringComparer.Ordinal);

        // 1. 优先合并通过实时 UDP 报文捕获到的在线官方设备
        foreach (var live in LiveDetectedDevices.Values)
        {
            if (seenBus.Add(live.ParameterName))
            {
                results.Add(live);
            }
        }

        // 2. 扫描本机 VRChat OSC 缓存中成对包含 Bus(Float) + Ack(Bool) 的已安装模型
        string vrcOscDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low",
            "VRChat", "VRChat", "OSC");

        if (!Directory.Exists(vrcOscDir)) return results;

        foreach (string jsonFile in Directory.EnumerateFiles(vrcOscDir, "avtr_*.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonFile));
                if (!doc.RootElement.TryGetProperty("parameters", out var paramsArray) ||
                    paramsArray.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string avatarName = doc.RootElement.TryGetProperty("name", out var nameProp)
                    ? (nameProp.GetString() ?? Path.GetFileNameWithoutExtension(jsonFile))
                    : Path.GetFileNameWithoutExtension(jsonFile);

                var validFloatBuses = new Dictionary<string, OfficialDescriptor>(StringComparer.Ordinal);
                var validBoolAcks = new HashSet<string>(StringComparer.Ordinal);
                var validBoolFlashes = new HashSet<string>(StringComparer.Ordinal);

                foreach (var param in paramsArray.EnumerateArray())
                {
                    if (param.TryGetProperty("input", out var inp) &&
                        inp.TryGetProperty("address", out var inAddr) &&
                        inp.TryGetProperty("type", out var inType))
                    {
                        string? addr = inAddr.GetString();
                        string? type = inType.GetString();
                        if (string.Equals(type, "Float", StringComparison.OrdinalIgnoreCase) &&
                            TryInferFromAnyOfficialAddress(addr, out var desc, out string role) &&
                            desc is not null && role == "Bus")
                        {
                            validFloatBuses[desc.BusAddress] = desc;
                        }
                    }

                    if (param.TryGetProperty("output", out var outp) &&
                        outp.TryGetProperty("address", out var outAddr) &&
                        outp.TryGetProperty("type", out var outType))
                    {
                        string? addr = outAddr.GetString();
                        string? type = outType.GetString();
                        if (string.Equals(type, "Bool", StringComparison.OrdinalIgnoreCase) &&
                            TryInferFromAnyOfficialAddress(addr, out var desc, out string role) &&
                            desc is not null)
                        {
                            if (role == "Ack") validBoolAcks.Add(desc.AckAddress);
                            else if (role == "Flash") validBoolFlashes.Add(desc.FlashAddress);
                        }
                    }
                }

                foreach (var (busAddr, desc) in validFloatBuses)
                {
                    if (!validBoolAcks.Contains(desc.AckAddress)) continue;
                    if (!seenBus.Add(busAddr)) continue;

                    bool hasFlash = validBoolFlashes.Contains(desc.FlashAddress);
                    results.Add(new ProfilePluginInfo
                    {
                        Id = $"official:{desc.Model}:{desc.Width}x{desc.Height}:{desc.InstanceId}",
                        DisplayName = desc.InstanceId == 0
                            ? $"{desc.Model} ({avatarName})"
                            : $"{desc.Model} #{desc.InstanceId} ({avatarName})",
                        Description = $"已识别模型官方插件 | {desc.Width}×{desc.Height}{(hasFlash ? " | Flash 双模" : "")}",
                        ParameterName = desc.BusAddress,
                        Width = desc.Width,
                        Height = desc.Height,
                        IsOfficial = true,
                        IsDebug = false,
                        FolderPath = Path.GetDirectoryName(jsonFile) ?? vrcOscDir,
                        CoverImagePath = null
                    });
                }
            }
            catch
            {
                // 忽略损坏的缓存文件
            }
        }

        return results;
    }
}