using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Dock2.Interop;
using Dock2.Models;

namespace Dock2.Services;

/// <summary>窗口枚举 / 激活 / 关闭 / 进程路径查询。</summary>
public sealed class WindowService
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "ApplicationManager_DesktopShellWindow",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "XamlExplorerHostIslandWindow",
        "Shell_InputSwitchTopLevelWindow",
        "TaskListThumbnailWnd",
        "NarratorHelperWindow",
        "EdgeUiInputTopWndClass",
        "Windows.Internal.Shell.TabProxyWindow",
    };

    /// <summary>UWP 框架窗口 → 真实应用进程路径的缓存（按窗口句柄 + 标题）。</summary>
    private readonly Dictionary<(IntPtr Handle, string Title), string> _hostedPathCache = new();

    /// <summary>枚举所有应出现在任务栏上的顶层窗口（已过滤隐藏/工具/幽灵窗口）。</summary>
    public IReadOnlyList<AppWindowInfo> EnumerateAppWindows()
    {
        var result = new List<AppWindowInfo>();
        var pidCache = new Dictionary<uint, (string? Path, string Name)>();
        uint ownPid = (uint)Environment.ProcessId;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero) return true;
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;
            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd) return true;

            // 被 DWM 隐藏的窗口（UWP 的虚拟化窗口等）
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;

            // 有 owner 且未声明 AppWindow 的通常是对话框/浮层
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero &&
                (exStyle & NativeMethods.WS_EX_APPWINDOW) == 0)
                return true;

            int titleLen = NativeMethods.GetWindowTextLength(hwnd);
            if (titleLen <= 0) return true;

            var titleBuilder = new StringBuilder(titleLen + 1);
            if (NativeMethods.GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity) <= 0) return true;
            string title = titleBuilder.ToString().Trim();
            if (title.Length == 0) return true;

            var classBuilder = new StringBuilder(256);
            NativeMethods.GetClassName(hwnd, classBuilder, classBuilder.Capacity);
            string className = classBuilder.ToString();
            if (IgnoredClasses.Contains(className)) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == ownPid) return true;

            if (!pidCache.TryGetValue(pid, out var info))
            {
                string? path = TryGetProcessPath(pid);
                string name = path is not null
                    ? Path.GetFileNameWithoutExtension(path)
                    : TryGetProcessName(pid);
                info = (path, string.IsNullOrWhiteSpace(name) ? "应用" : name);
                pidCache[pid] = info;
            }

            // UWP（设置、计算器等）的顶层窗口属于 ApplicationFrameHost.exe，
            // 真实应用在其子窗口 Windows.UI.Core.CoreWindow 的进程里；
            // 用真实进程路径分组/取图标，否则会拿到宿主通用图标、且多个 UWP 应用被合并成一个图标。
            string? processPath = info.Path;
            string processName = info.Name;
            if (IsApplicationFrameHost(processPath))
            {
                string? hosted = TryResolveHostedAppPath(hwnd, title);
                if (!string.IsNullOrEmpty(hosted))
                {
                    processPath = hosted;
                    processName = Path.GetFileNameWithoutExtension(hosted);
                }
            }

            result.Add(new AppWindowInfo
            {
                Handle = hwnd,
                Title = title,
                ProcessId = pid,
                ClassName = className,
                ProcessPath = processPath,
                ProcessName = processName,
            });

            return true;
        }, IntPtr.Zero);

        // 清理已销毁窗口的缓存，避免句柄复用导致串用
        foreach (var stale in _hostedPathCache.Keys.Where(k => !NativeMethods.IsWindow(k.Handle)).ToList())
        {
            _hostedPathCache.Remove(stale);
        }

        return result;
    }

    private static bool IsApplicationFrameHost(string? path)
        => !string.IsNullOrEmpty(path) &&
           string.Equals(Path.GetFileName(path), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析 UWP 框架窗口对应的真实应用进程路径。
    /// 窗口最小化时 CoreWindow 会被重新挂到桌面下（不再是子窗口），
    /// 因此子窗口找不到时再按标题匹配被挂出去的 CoreWindow；并缓存结果保证图标与排序稳定。
    /// </summary>
    private string? TryResolveHostedAppPath(IntPtr frameHwnd, string title)
    {
        var key = (frameHwnd, title ?? string.Empty);
        if (_hostedPathCache.TryGetValue(key, out string? cached) && !string.IsNullOrEmpty(cached))
        {
            return cached;
        }

        string? result = TryFindHostedChild(frameHwnd);
        result ??= TryFindHostedByTitle(frameHwnd, title);

        if (!string.IsNullOrEmpty(result))
        {
            _hostedPathCache[key] = result;
            return result;
        }

        return null;
    }

    private static string? TryFindHostedChild(IntPtr frameHwnd)
    {
        string? result = null;

        NativeMethods.EnumChildWindows(frameHwnd, (child, _) =>
        {
            var classBuilder = new StringBuilder(256);
            NativeMethods.GetClassName(child, classBuilder, classBuilder.Capacity);
            if (!string.Equals(classBuilder.ToString(), "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                return true;

            NativeMethods.GetWindowThreadProcessId(child, out uint pid);
            string? path = TryGetProcessPath(pid);
            if (string.IsNullOrEmpty(path) || IsApplicationFrameHost(path)) return true;

            result = path;
            return false;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>最小化时 CoreWindow 会被重新挂到桌面下，按窗口标题找回它所属的真实应用进程。</summary>
    private static string? TryFindHostedByTitle(IntPtr frameHwnd, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        string? result = null;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == frameHwnd) return true;
            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd) return true;

            var classBuilder = new StringBuilder(256);
            NativeMethods.GetClassName(hwnd, classBuilder, classBuilder.Capacity);
            if (!string.Equals(classBuilder.ToString(), "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                return true;

            int length = NativeMethods.GetWindowTextLength(hwnd);
            if (length <= 0) return true;
            var titleBuilder = new StringBuilder(length + 1);
            if (NativeMethods.GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity) <= 0) return true;
            if (!string.Equals(titleBuilder.ToString().Trim(), title.Trim(), StringComparison.Ordinal)) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            string? path = TryGetProcessPath(pid);
            if (string.IsNullOrEmpty(path) || IsApplicationFrameHost(path)) return true;

            result = path;
            return false;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>通过 QueryFullProcessImageName 取进程可执行文件完整路径（对高权限进程也可用）。</summary>
    public static string? TryGetProcessPath(uint pid)
    {
        IntPtr handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (!NativeMethods.QueryFullProcessImageName(handle, 0, sb, ref size)) return null;
            string path = sb.ToString(0, size);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static string TryGetProcessName(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 为“已运行但没有任何可见窗口”的应用查找其隐藏主窗口（如任务管理器的“最小化时隐藏”、托盘应用）。
    /// </summary>
    public IntPtr FindHiddenWindowForProcess(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return IntPtr.Zero;

        string targetName = Path.GetFileName(exePath);
        string targetFull = Path.IsPathRooted(exePath) ? exePath : string.Empty;
        var pathCache = new Dictionary<uint, string?>();
        uint ownPid = (uint)Environment.ProcessId;
        IntPtr found = IntPtr.Zero;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero) return true;
            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == ownPid) return true;

            if (!pathCache.TryGetValue(pid, out string? path))
            {
                path = TryGetProcessPath(pid);
                pathCache[pid] = path;
            }

            if (string.IsNullOrEmpty(path)) return true;

            bool match = targetFull.Length > 0
                ? string.Equals(path, targetFull, StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileName(path), targetName, StringComparison.OrdinalIgnoreCase);
            if (!match) return true;

            long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero &&
                (exStyle & NativeMethods.WS_EX_APPWINDOW) == 0)
                return true;

            if (NativeMethods.GetWindowTextLength(hwnd) <= 0) return true;

            var classBuilder = new StringBuilder(256);
            NativeMethods.GetClassName(hwnd, classBuilder, classBuilder.Capacity);
            if (IgnoredClasses.Contains(classBuilder.ToString())) return true;

            found = hwnd;
            return false;
        }, IntPtr.Zero);

        return found;
    }

    /// <summary>激活窗口（含最小化/隐藏恢复与前台锁定规避）。</summary>
    public bool Activate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;

        // 被应用“隐藏”的窗口（任务管理器最小化时隐藏、托盘应用）先显示出来
        if (!NativeMethods.IsWindowVisible(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            // SwitchToThisWindow 同时完成“还原 + 前台”，对最小化窗口最可靠
            NativeMethods.SwitchToThisWindow(hwnd, true);
            if (!NativeMethods.IsIconic(hwnd) && NativeMethods.GetForegroundWindow() == hwnd) return true;
            NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_RESTORE);
        }

        if (TryBringToForeground(hwnd)) return true;

        // 前台锁定：模拟一次 Alt 键按下/抬起解除限制后重试
        NativeMethods.keybd_event(NativeMethods.VK_MENU, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_MENU, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        if (TryBringToForeground(hwnd)) return true;

        // 最后手段：系统切换窗口 API（对最小化恢复更可靠）
        NativeMethods.SwitchToThisWindow(hwnd, true);

        for (int i = 0; i < 5; i++)
        {
            if (NativeMethods.GetForegroundWindow() == hwnd) return true;
            System.Threading.Thread.Sleep(40);
        }

        NativeMethods.SetForegroundWindow(hwnd);
        return NativeMethods.GetForegroundWindow() == hwnd;
    }

    private static bool TryBringToForeground(IntPtr hwnd)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (NativeMethods.GetForegroundWindow() == hwnd) return true;

            uint currentThread = NativeMethods.GetCurrentThreadId();
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            uint foregroundThread = foreground == IntPtr.Zero ? 0 : NativeMethods.GetWindowThreadProcessId(foreground, out _);
            uint targetThread = NativeMethods.GetWindowThreadProcessId(hwnd, out _);

            bool attachForeground = foregroundThread != 0 && foregroundThread != currentThread &&
                                    NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
            bool attachTarget = targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread &&
                                NativeMethods.AttachThreadInput(currentThread, targetThread, true);

            try
            {
                NativeMethods.BringWindowToTop(hwnd);
                NativeMethods.SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachTarget) NativeMethods.AttachThreadInput(currentThread, targetThread, false);
                if (attachForeground) NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
            }

            if (NativeMethods.GetForegroundWindow() == hwnd) return true;

            // 恢复是异步的，稍等后重试；期间确保窗口已取消最小化
            System.Threading.Thread.Sleep(40);
            if (NativeMethods.IsIconic(hwnd))
            {
                NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_RESTORE);
            }
        }

        return false;
    }

    public void CloseWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>窗口是否仍然存在（用于确认关闭是否成功）。</summary>
    public static bool IsWindowAlive(IntPtr hwnd)
        => hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd);

    /// <summary>发送 SC_CLOSE（部分应用忽略 WM_CLOSE 时使用）。</summary>
    public static void SendSystemClose(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND, new IntPtr(NativeMethods.SC_CLOSE), IntPtr.Zero);
    }

    /// <summary>同步发送 WM_CLOSE，最多等待 1 秒（避免目标卡死时无限阻塞）。</summary>
    public static void SendCloseBlocking(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return;
        NativeMethods.SendMessageTimeout(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG, 1000, out _);
    }
}
