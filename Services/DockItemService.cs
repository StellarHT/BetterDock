using System.IO;
using Dock2.Models;

namespace Dock2.Services;

/// <summary>把「固定项」与「正在运行的应用」合并成 Dock 图标列表（同应用多窗口只保留一个图标）。</summary>
public sealed class DockItemService
{
    private readonly WindowService _windows;
    private readonly IconService _icons;
    private readonly ConfigService _config;
    private readonly Dictionary<string, DockEntry> _pool = new(StringComparer.OrdinalIgnoreCase);
    private AppConfig _appConfig;

    public DockItemService(WindowService windows, IconService icons, ConfigService config)
    {
        _windows = windows;
        _icons = icons;
        _config = config;
        _appConfig = config.Load();
    }

    public AppConfig Config => _appConfig;

    public void ReloadConfig()
    {
        _appConfig = _config.Load();
        _appConfig.PinnedApps ??= new List<PinnedApp>();
    }

    public List<DockEntry> Build()
    {
        IReadOnlyList<AppWindowInfo> windows = _windows.EnumerateAppWindows();

        var groups = new List<RunningGroup>();
        var groupIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (AppWindowInfo window in windows)
        {
            string groupKey = !string.IsNullOrEmpty(window.ProcessPath)
                ? "path:" + window.ProcessPath.ToLowerInvariant()
                : "pid:" + window.ProcessId;

            if (!groupIndex.TryGetValue(groupKey, out int index))
            {
                index = groups.Count;
                groupIndex[groupKey] = index;
                groups.Add(new RunningGroup(groupKey, window.ProcessPath, window.ProcessName));
            }

            groups[index].Windows.Add(window);
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DockEntry>();

        // 1) 固定的常驻图标（无论是否运行都显示），运行中则合并其窗口
        foreach (PinnedApp pinned in _appConfig.PinnedApps)
        {
            if (string.IsNullOrWhiteSpace(pinned.Target)) continue;

            string key = "pin:" + pinned.Target.ToLowerInvariant();
            DockEntry entry = GetOrCreate(key);
            entry.Name = string.IsNullOrWhiteSpace(pinned.Name) ? DeriveName(pinned.Target) : pinned.Name;
            entry.ExePath = pinned.Target;
            entry.Arguments = pinned.Arguments;
            entry.IsPinned = true;
            entry.ExeName = DeriveExeName(pinned.Target);

            RunningGroup? match = groups.FirstOrDefault(g => g.Matches(pinned.Target));
            SetWindows(entry, match?.Windows);

            string iconPath = ResolveIconPath(pinned.Target);
            entry.IconSource = _icons.GetIcon(iconPath, entry.Name);

            if (match is not null) used.Add(match.Key);
            result.Add(entry);
        }

        // 2) 未固定的运行中应用
        foreach (RunningGroup group in groups.Where(g => !used.Contains(g.Key)).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string key = "run:" + group.Key;
            DockEntry entry = GetOrCreate(key);
            entry.Name = group.Name;
            entry.ExePath = group.Path;
            entry.Arguments = null;
            entry.IsPinned = false;
            entry.ExeName = group.ExeName;
            SetWindows(entry, group.Windows);
            entry.IconSource = _icons.GetIcon(group.Path, group.Name);
            result.Add(entry);
        }

        // 应用用户拖拽后的自定义顺序；未记录的图标保持默认相对顺序
        _appConfig.IconOrder ??= new List<string>();
        if (_appConfig.IconOrder.Count > 0)
        {
            var orderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _appConfig.IconOrder.Count; i++)
            {
                string orderKey = _appConfig.IconOrder[i]?.Trim() ?? string.Empty;
                if (orderKey.Length > 0) orderMap.TryAdd(orderKey, i);
            }

            result = result
                .OrderBy(e => orderMap.TryGetValue(e.ExePath?.Trim() ?? string.Empty, out int index) ? index : int.MaxValue)
                .ToList();
        }

        // 清理不再使用的池对象
        var alive = result.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string stale in _pool.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            _pool.Remove(stale);
        }

        return result;
    }

    /// <summary>保存用户拖拽后的图标顺序。</summary>
    public void SaveOrder(IEnumerable<DockEntry> orderedEntries)
    {
        var order = new List<string>();
        foreach (DockEntry entry in orderedEntries)
        {
            string path = entry.ExePath?.Trim() ?? string.Empty;
            if (path.Length > 0) order.Add(path);
        }

        if (order.Count == 0) return;
        _appConfig.IconOrder = order;
        _config.Save(_appConfig);
    }

    public void Pin(DockEntry entry)
    {
        string? target = entry.Windows.FirstOrDefault()?.ProcessPath ?? entry.ExePath;
        if (string.IsNullOrWhiteSpace(target)) return;
        if (_appConfig.PinnedApps.Any(p => PathEquals(p.Target, target))) return;

        _appConfig.PinnedApps.Add(new PinnedApp { Name = entry.Name, Target = target });
        _config.Save(_appConfig);
    }

    public void Unpin(DockEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ExePath)) return;
        _appConfig.PinnedApps.RemoveAll(p => PathEquals(p.Target, entry.ExePath));
        _config.Save(_appConfig);
    }

    private DockEntry GetOrCreate(string key)
    {
        if (!_pool.TryGetValue(key, out DockEntry? entry))
        {
            entry = new DockEntry { Key = key };
            _pool[key] = entry;
        }

        return entry;
    }

    private static void SetWindows(DockEntry entry, List<AppWindowInfo>? windows)
    {
        entry.Windows.Clear();
        if (windows is not null)
        {
            foreach (AppWindowInfo w in windows)
            {
                entry.Windows.Add(w);
            }
        }

        entry.NotifyWindowsChanged();
    }

    private static string DeriveName(string target)
    {
        try
        {
            string name = Path.GetFileNameWithoutExtension(target);
            return string.IsNullOrWhiteSpace(name) ? target : name;
        }
        catch
        {
            return target;
        }
    }

    private static string DeriveExeName(string target)
    {
        try
        {
            return Path.GetFileName(target).ToLowerInvariant();
        }
        catch
        {
            return target.ToLowerInvariant();
        }
    }

    private static string ResolveIconPath(string target)
    {
        if (File.Exists(target)) return target;
        if (!Path.IsPathRooted(target))
        {
            string system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), target);
            if (File.Exists(system32)) return system32;
        }

        return target;
    }

    private static bool PathEquals(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RunningGroup
    {
        public RunningGroup(string key, string? path, string name)
        {
            Key = key;
            Path = path;
            Name = name;
        }

        public string Key { get; }
        public string? Path { get; }
        public string Name { get; }
        public List<AppWindowInfo> Windows { get; } = new();

        public string ExeName => Path is null ? Name.ToLowerInvariant() : System.IO.Path.GetFileName(Path).ToLowerInvariant();

        public bool Matches(string pinnedTarget)
        {
            if (PathEquals(Path, pinnedTarget)) return true;

            string targetName = System.IO.Path.GetFileName(pinnedTarget).ToLowerInvariant();
            return targetName.Length > 0 && targetName == ExeName;
        }
    }
}
