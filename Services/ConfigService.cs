using System.IO;
using System.Text.Json;
using Dock2.Models;

namespace Dock2.Services;

/// <summary>固定应用列表的 JSON 配置读写（%LOCALAPPDATA%\BetterDock\config.json）。</summary>
public sealed class ConfigService
{
    private const string AppDirName = "BetterDock";
    private const string LegacyDirName = "Dock2";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public string ConfigPath { get; }

    public ConfigService()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = Path.Combine(localAppData, AppDirName);
        Directory.CreateDirectory(dir);
        ConfigPath = Path.Combine(dir, "config.json");
        MigrateLegacyConfig(localAppData);
    }

    /// <summary>首次运行时把旧版 Dock2 的配置迁移过来，避免丢失已固定的应用。</summary>
    private void MigrateLegacyConfig(string localAppData)
    {
        if (File.Exists(ConfigPath)) return;
        string legacy = Path.Combine(localAppData, LegacyDirName, "config.json");
        if (!File.Exists(legacy)) return;
        try
        {
            File.Copy(legacy, ConfigPath, overwrite: false);
        }
        catch
        {
            // 迁移失败则回退到默认配置
        }
    }

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                AppConfig? config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (config is { PinnedApps.Count: > 0 })
                {
                    return config;
                }
            }
        }
        catch
        {
            // 配置损坏时回退到默认配置
        }

        AppConfig defaults = CreateDefault();
        Save(defaults);
        return defaults;
    }

    public void Save(AppConfig config)
    {
        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, JsonOptions));
        }
        catch
        {
            // ignore
        }
    }

    private static AppConfig CreateDefault()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var config = new AppConfig();
        config.PinnedApps.Add(new PinnedApp
        {
            Name = "文件资源管理器",
            Target = Path.Combine(windows, "explorer.exe"),
        });
        config.PinnedApps.Add(new PinnedApp
        {
            Name = "记事本",
            Target = Path.Combine(windows, "System32", "notepad.exe"),
        });
        config.PinnedApps.Add(new PinnedApp
        {
            Name = "画图",
            Target = Path.Combine(windows, "System32", "mspaint.exe"),
        });
        config.PinnedApps.Add(new PinnedApp
        {
            Name = "设置",
            Target = "ms-settings:",
        });
        return config;
    }
}
