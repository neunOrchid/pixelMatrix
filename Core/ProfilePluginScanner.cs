using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace pixelMatrix.Core;

public sealed class ProfilePluginInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string Description { get; init; } = string.Empty;
    public string ParameterName { get; init; } = "/avatar/parameters/pixelMatrix_Bus";
    public int Width { get; init; } = 16;
    public int Height { get; init; } = 10;
    public bool IsOfficial { get; init; }
    public bool IsDebug { get; init; }
    public required string FolderPath { get; init; }
    public string? CoverImagePath { get; init; }
}

internal sealed class ProfileManifestDto
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? ParameterName { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? Cover { get; set; }
}

public static class ProfilePluginScanner
{
    private static readonly string[] DefaultCoverNames =
    [
        "cover.png", "cover.jpg", "cover.jpeg", "cover.webp",
        "preview.png", "preview.jpg", "icon.png", "icon.jpg"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static List<ProfilePluginInfo> ScanAll(bool includeDebug = false, string? baseDirectory = null)
    {
        string root = baseDirectory ?? AppContext.BaseDirectory;
        var results = new List<ProfilePluginInfo>();

        string officialDir = Path.Combine(root, "DocsAndProfiles", "OfficialProfiles");
        string userDir = Path.Combine(root, "DocsAndProfiles", "UserProfiles");
        string debugDir = Path.Combine(root, "DocsAndProfiles", "DebugProfiles");

        Directory.CreateDirectory(officialDir);
        Directory.CreateDirectory(userDir);
        EnsureDefaultDebugProfile(debugDir);

        if (includeDebug)
        {
            ScanCategory(debugDir, isOfficial: false, isDebug: true, results);
        }

        // 1. 读取 OfficialProfiles 作为本地元数据/封面字典（不直接展示未安装的模板）
        var officialSkins = new List<ProfilePluginInfo>();
        ScanCategory(officialDir, isOfficial: true, isDebug: false, officialSkins);
        var skinByBus = new Dictionary<string, ProfilePluginInfo>(StringComparer.Ordinal);
        foreach (var skin in officialSkins)
        {
            skinByBus.TryAdd(skin.ParameterName, skin);
        }

        // 2. 仅展示在 VRChat 模型参数缓存中真实识别到的官方插件；识别到几个显示几个
        foreach (var detected in OfficialProtocolInspector.InferInstalledOfficialDevices())
        {
            if (skinByBus.TryGetValue(detected.ParameterName, out var skin))
            {
                results.Add(new ProfilePluginInfo
                {
                    Id = detected.Id,
                    DisplayName = string.IsNullOrWhiteSpace(skin.DisplayName) ? detected.DisplayName : skin.DisplayName,
                    Description = string.IsNullOrWhiteSpace(skin.Description) ? detected.Description : skin.Description,
                    ParameterName = detected.ParameterName,
                    Width = detected.Width,
                    Height = detected.Height,
                    IsOfficial = true,
                    IsDebug = false,
                    FolderPath = skin.FolderPath,
                    CoverImagePath = skin.CoverImagePath
                });
            }
            else
            {
                results.Add(detected);
            }
        }

        // 3. 扫描用户自建设备
        ScanCategory(userDir, isOfficial: false, isDebug: false, results);

        return results;
    }

    private static void EnsureDefaultDebugProfile(string debugRootDir)
    {
        string defaultDebugFolder = Path.Combine(debugRootDir, "debug");
        string jsonPath = Path.Combine(defaultDebugFolder, "profile.json");

        if (File.Exists(jsonPath))
            return;

        Directory.CreateDirectory(defaultDebugFolder);
        string templateJson = """
            {
              "name": "DEBUG // 虚拟环回调试设备",
              "description": "可通过修改 DocsAndProfiles/DebugProfiles/debug/profile.json 或放入 cover.png 自定义外观与参数。",
              "parameterName": "/avatar/parameters/pixelMatrix_Bus",
              "width": 16,
              "height": 10,
              "cover": "cover.png"
            }
            """;

        File.WriteAllText(jsonPath, templateJson, Encoding.UTF8);
    }

    private static void ScanCategory(string categoryDir, bool isOfficial, bool isDebug, List<ProfilePluginInfo> output)
    {
        if (!Directory.Exists(categoryDir))
            return;

        foreach (string subDir in Directory.EnumerateDirectories(categoryDir))
        {
            string folderName = Path.GetFileName(subDir);
            if (string.IsNullOrWhiteSpace(folderName) || folderName.StartsWith('.'))
                continue;

            string manifestPath = Path.Combine(subDir, "profile.json");
            string? coverPath = FindCoverImage(subDir, null);

            if (!File.Exists(manifestPath) && coverPath is null)
                continue;

            ProfileManifestDto? dto = null;
            if (File.Exists(manifestPath))
            {
                try
                {
                    string json = File.ReadAllText(manifestPath);
                    dto = JsonSerializer.Deserialize<ProfileManifestDto>(json, JsonOptions);
                }
                catch
                {
                    if (isOfficial) continue;
                }
            }

            string paramName = string.IsNullOrWhiteSpace(dto?.ParameterName)
                ? "/avatar/parameters/pixelMatrix_Bus"
                : dto.ParameterName.Trim();

            int width = dto?.Width ?? 16;
            int height = dto?.Height ?? 10;

            if (isOfficial)
            {
                if (!OfficialProtocolInspector.TryParseOfficialBusAddress(paramName, out var desc) || desc is null)
                    continue;

                paramName = desc.BusAddress;
                width = desc.Width;
                height = desc.Height;
            }

            if (!string.IsNullOrWhiteSpace(dto?.Cover))
            {
                coverPath = FindCoverImage(subDir, dto.Cover) ?? coverPath;
            }

            string prefix = isDebug ? "debug" : (isOfficial ? "official" : "user");

            output.Add(new ProfilePluginInfo
            {
                Id = $"{prefix}:{folderName}",
                DisplayName = string.IsNullOrWhiteSpace(dto?.Name) ? folderName : dto.Name.Trim(),
                Description = dto?.Description?.Trim() ?? string.Empty,
                ParameterName = paramName,
                Width = Math.Clamp(width, 2, 1024),
                Height = Math.Clamp(height, 2, 1024),
                IsOfficial = isOfficial,
                IsDebug = isDebug,
                FolderPath = subDir,
                CoverImagePath = coverPath
            });
        }
    }

    private static string? FindCoverImage(string pluginDir, string? preferredFileName)
    {
        if (!string.IsNullOrWhiteSpace(preferredFileName))
        {
            string explicitPath = Path.Combine(pluginDir, preferredFileName);
            if (File.Exists(explicitPath))
                return explicitPath;
        }

        foreach (string name in DefaultCoverNames)
        {
            string candidate = Path.Combine(pluginDir, name);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}