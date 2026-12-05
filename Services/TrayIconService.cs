using System.Runtime.InteropServices;
using System.Windows.Interop;
using Dock2.Interop;

namespace Dock2.Services;

/// <summary>
/// 真正的系统通知区域图标（Shell_NotifyIcon，零 WinForms）。
/// 因此程序会出现在任务栏“显示隐藏的图标”溢出面板中。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint TrayCallbackMessage = NativeMethods.WM_APP + 1;
    private const uint MenuShow = 1;
    private const uint MenuExit = 2;

    private readonly HwndSource _source;
    private readonly IntPtr _menu;
    private NativeMethods.NOTIFYICONDATAW _data;
    private IntPtr _icon;
    private bool _added;

    public event EventHandler? OpenRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        // 隐藏的普通顶层窗口（非 message-only），便于 TrackPopupMenu 正常弹出/收起
        var parameters = new HwndSourceParameters("BetterDockTrayIcon")
        {
            WindowStyle = unchecked((int)NativeMethods.WS_POPUP),
            ExtendedWindowStyle = (int)NativeMethods.WS_EX_TOOLWINDOW,
            PositionX = -32000,
            PositionY = -32000,
            Width = 1,
            Height = 1,
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        _menu = NativeMethods.CreatePopupMenu();
        if (_menu != IntPtr.Zero)
        {
            NativeMethods.AppendMenu(_menu, NativeMethods.MF_STRING, new UIntPtr(MenuShow), "显示 BetterDock");
            NativeMethods.AppendMenu(_menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeMethods.AppendMenu(_menu, NativeMethods.MF_STRING, new UIntPtr(MenuExit), "退出 BetterDock");
        }

        AddIcon();
    }

    private void AddIcon()
    {
        string? exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
        {
            var small = new IntPtr[1];
            if (NativeMethods.ExtractIconEx(exe, 0, null, small, 1) > 0)
            {
                _icon = small[0];
            }
        }

        _data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _source.Handle,
            uID = 1,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _icon,
            szTip = "BetterDock",
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };

        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref _data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == TrayCallbackMessage)
        {
            uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
            if (evt == NativeMethods.WM_LBUTTONUP)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (evt == NativeMethods.WM_RBUTTONUP)
            {
                ShowMenu();
                handled = true;
            }
        }
        else if ((uint)msg == NativeMethods.WM_COMMAND)
        {
            uint id = (uint)(wParam.ToInt64() & 0xFFFF);
            if (id == MenuShow) OpenRequested?.Invoke(this, EventArgs.Empty);
            else if (id == MenuExit) ExitRequested?.Invoke(this, EventArgs.Empty);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        if (_menu == IntPtr.Zero) return;

        NativeMethods.GetCursorPos(out NativeMethods.POINT point);
        NativeMethods.SetForegroundWindow(_source.Handle);
        NativeMethods.TrackPopupMenu(_menu, NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_BOTTOMALIGN,
            point.X, point.Y, 0, _source.Handle, IntPtr.Zero);
        NativeMethods.PostMessage(_source.Handle, 0, IntPtr.Zero, IntPtr.Zero); // 让菜单正常关闭
    }

    public void Dispose()
    {
        if (_added)
        {
            _data.uFlags = 0;
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref _data);
            _added = false;
        }

        if (_icon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        if (_menu != IntPtr.Zero)
        {
            NativeMethods.DestroyMenu(_menu);
        }

        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
