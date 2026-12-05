using System.Runtime.InteropServices;
using System.Text;
using Dock2.Interop;

namespace Dock2.Services;

/// <summary>隐藏 / 恢复 Windows 原生任务栏，并临时切换为自动隐藏以获得全屏工作区。</summary>
public sealed class TaskbarService
{
    private readonly List<IntPtr> _taskbars = new();
    private bool _autoHideSaved;
    private int _savedAutoHideState;

    public static TaskbarService? Current { get; private set; }

    public bool IsHidden { get; private set; }

    public TaskbarService()
    {
        Current = this;
    }

    public void Hide()
    {
        SaveAndSetAutoHide();
        _taskbars.Clear();
        _taskbars.AddRange(FindTaskbarWindows());
        foreach (IntPtr h in _taskbars)
        {
            NativeMethods.ShowWindow(h, NativeMethods.SW_HIDE);
        }

        IsHidden = true;
    }

    public void Show()
    {
        foreach (IntPtr h in _taskbars)
        {
            if (NativeMethods.IsWindow(h))
            {
                NativeMethods.ShowWindow(h, NativeMethods.SW_SHOW);
            }
        }

        RestoreAutoHide();
        IsHidden = false;
    }

    /// <summary>Explorer 重启后任务栏会重新出现，定时兜底再隐藏一次。</summary>
    public void EnsureHidden()
    {
        if (!IsHidden) return;
        foreach (IntPtr h in FindTaskbarWindows())
        {
            if (NativeMethods.IsWindowVisible(h))
            {
                NativeMethods.ShowWindow(h, NativeMethods.SW_HIDE);
            }
        }
    }

    public static void RestoreGlobal()
    {
        Current?.Show();
    }

    private static List<IntPtr> FindTaskbarWindows()
    {
        var list = new List<IntPtr>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            var sb = new StringBuilder(64);
            NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);

        if (list.Count == 0)
        {
            IntPtr main = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) list.Add(main);
        }

        return list;
    }

    private void SaveAndSetAutoHide()
    {
        var data = new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>(),
            hWnd = NativeMethods.FindWindow("Shell_TrayWnd", null),
        };

        try
        {
            if (!_autoHideSaved)
            {
                _savedAutoHideState = (int)NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref data).ToUInt64();
                _autoHideSaved = true;
            }

            data.lParam = (IntPtr)(NativeMethods.ABS_AUTOHIDE | NativeMethods.ABS_ALWAYSONTOP);
            NativeMethods.SHAppBarMessage(NativeMethods.ABM_SETSTATE, ref data);
        }
        catch
        {
            // 非关键路径：即使 appbar 调用失败，ShowWindow 隐藏仍然有效
        }
    }

    private void RestoreAutoHide()
    {
        if (!_autoHideSaved) return;
        var data = new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>(),
            hWnd = NativeMethods.FindWindow("Shell_TrayWnd", null),
            lParam = (IntPtr)_savedAutoHideState,
        };

        try
        {
            NativeMethods.SHAppBarMessage(NativeMethods.ABM_SETSTATE, ref data);
        }
        catch
        {
            // ignore
        }

        _autoHideSaved = false;
    }
}
