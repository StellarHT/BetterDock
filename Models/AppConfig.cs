namespace Dock2.Models;

/// <summary>配置文件中保存的固定应用。</summary>
public sealed class PinnedApp
{
    public string Name { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? Arguments { get; set; }
}

public sealed class AppConfig
{
    public List<PinnedApp> PinnedApps { get; set; } = new();

    /// <summary>用户拖拽后的图标顺序（按可执行文件路径）。</summary>
    public List<string> IconOrder { get; set; } = new();
}
