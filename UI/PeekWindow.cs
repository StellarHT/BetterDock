using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dock2.Interop;
using Dock2.Services;

namespace Dock2.UI;

/// <summary>
/// Aero Peek 式预览：一个覆盖监视器的置顶、鼠标穿透窗口。
/// 非全屏窗口：背景绘制桌面（Progman 实况缩略图，失败时回退壁纸），前景绘制目标窗口的 DWM 实况缩略图。
/// 全屏窗口：只绘制窗口本身的缩略图。
/// </summary>
internal sealed class PeekWindow : Window
{
    private readonly IntPtr _hwnd;
    private IntPtr _desktopThumb;
    private IntPtr _targetThumb;
    private IntPtr _belowHwnd;
    private IntPtr _stateTarget;
    private bool _wasMinimized;
    private bool _wasHidden;

    /// <summary>当前正在预览的窗口句柄；0 表示未显示。</summary>
    public IntPtr Target { get; private set; }

    public PeekWindow()
    {
        Title = "BetterDockPeek";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = false;
        Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x24));
        ShowInTaskbar = false;
        ShowActivated = false;
        // 不用 WPF 的 Topmost：它会在 Show 后再次抢回顶层，导致覆盖层盖住缩略图宿主
        Topmost = false;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 1;
        Height = 1;
        Left = -20000;
        Top = -20000;

        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        AcrylicService.MakeNoActivate(this);

        long ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

        LoadWallpaper();
    }

    /// <summary>显示目标窗口的 Peek 预览；belowHwnd 用于把覆盖层压在 Dock 之下（Dock 仍可见）。</summary>
    public void ShowPeek(IntPtr target, IntPtr belowHwnd)
    {
        if (_hwnd == IntPtr.Zero || target == IntPtr.Zero || !NativeMethods.IsWindow(target))
        {
            HidePeek();
            return;
        }

        if (IsVisible && Target == target)
        {
            PlaceBelowDock();
            return;
        }

        // 最小化/隐藏窗口没有可用的 DWM 实时表面；临时以“不激活”方式显示，Peek 结束再恢复原状态
        _stateTarget = target;
        _wasMinimized = NativeMethods.IsIconic(target);
        _wasHidden = !NativeMethods.IsWindowVisible(target);
        if (_wasMinimized || _wasHidden)
        {
            NativeMethods.ShowWindow(target, NativeMethods.SW_SHOWNOACTIVATE);
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(target, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            HidePeek();
            return;
        }

        if (!TryGetBounds(target, out NativeMethods.RECT bounds))
        {
            HidePeek();
            return;
        }

        UnregisterThumbs();

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        Left = info.rcMonitor.Left / scaleX;
        Top = info.rcMonitor.Top / scaleY;
        Width = info.rcMonitor.Width / scaleX;
        Height = info.rcMonitor.Height / scaleY;

        if (!IsVisible) Show();

        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST,
            info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Width, info.rcMonitor.Height,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);

        bool fullscreen = bounds.Left <= info.rcMonitor.Left && bounds.Top <= info.rcMonitor.Top &&
                          bounds.Right >= info.rcMonitor.Right && bounds.Bottom >= info.rcMonitor.Bottom;

        // 背景：桌面实况（Progman）缩略图；桌面不可用时保留壁纸兜底
        if (!fullscreen)
        {
            IntPtr progman = NativeMethods.FindWindow("Progman", null);
            if (progman != IntPtr.Zero &&
                NativeMethods.DwmRegisterThumbnail(_hwnd, progman, out IntPtr desktopThumb) == 0)
            {
                if (SetThumb(desktopThumb, 0, 0, info.rcMonitor.Width, info.rcMonitor.Height))
                {
                    _desktopThumb = desktopThumb;
                }
                else
                {
                    NativeMethods.DwmUnregisterThumbnail(desktopThumb);
                }
            }
        }

        // 前景：目标窗口实况缩略图，位置与屏幕上的真实位置一致
        if (NativeMethods.DwmRegisterThumbnail(_hwnd, target, out IntPtr targetThumb) != 0)
        {
            HidePeek();
            return;
        }

        if (NativeMethods.DwmQueryThumbnailSourceSize(targetThumb, out NativeMethods.SIZE size) != 0 ||
            size.cx <= 0 || size.cy <= 0)
        {
            NativeMethods.DwmUnregisterThumbnail(targetThumb);
            HidePeek();
            return;
        }

        int x = bounds.Left - info.rcMonitor.Left;
        int y = bounds.Top - info.rcMonitor.Top;
        int w = Math.Max(1, bounds.Width);
        int h = Math.Max(1, bounds.Height);
        if (!SetThumb(targetThumb, x, y, w, h))
        {
            NativeMethods.DwmUnregisterThumbnail(targetThumb);
            HidePeek();
            return;
        }

        _targetThumb = targetThumb;
        _belowHwnd = belowHwnd;
        Target = target;
        PlaceBelowDock();
    }

    /// <summary>隐藏 Peek；restoreState=false 用于“用户点击缩略图/关闭窗口”时，避免把刚激活的窗口又最小化。</summary>
    public void HidePeek(bool restoreState = true)
    {
        if (restoreState && _stateTarget != IntPtr.Zero && NativeMethods.IsWindow(_stateTarget))
        {
            if (_wasMinimized)
            {
                NativeMethods.ShowWindow(_stateTarget, NativeMethods.SW_SHOWMINNOACTIVE);
            }
            else if (_wasHidden)
            {
                NativeMethods.ShowWindow(_stateTarget, NativeMethods.SW_HIDE);
            }
        }

        _stateTarget = IntPtr.Zero;
        _wasMinimized = false;
        _wasHidden = false;
        Target = IntPtr.Zero;
        UnregisterThumbs();
        if (IsVisible) Hide();
    }

    private static bool TryGetBounds(IntPtr target, out NativeMethods.RECT bounds)
    {
        if (NativeMethods.DwmGetWindowAttribute(target, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out bounds, Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            return bounds.Width > 0 && bounds.Height > 0;
        }

        return NativeMethods.GetWindowRect(target, out bounds) && bounds.Width > 0 && bounds.Height > 0;
    }

    private static bool SetThumb(IntPtr thumb, int x, int y, int width, int height)
    {
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_VISIBLE |
                      NativeMethods.DWM_TNP_OPACITY,
            rcDestination = new NativeMethods.RECT
            {
                Left = x,
                Top = y,
                Right = x + width,
                Bottom = y + height,
            },
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = false,
        };

        return NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props) == 0;
    }

    private void PlaceBelowDock()
    {
        if (_belowHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_belowHwnd)) return;
        NativeMethods.SetWindowPos(_hwnd, _belowHwnd, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private void UnregisterThumbs()
    {
        if (_desktopThumb != IntPtr.Zero)
        {
            NativeMethods.DwmUnregisterThumbnail(_desktopThumb);
            _desktopThumb = IntPtr.Zero;
        }

        if (_targetThumb != IntPtr.Zero)
        {
            NativeMethods.DwmUnregisterThumbnail(_targetThumb);
            _targetThumb = IntPtr.Zero;
        }
    }

    /// <summary>桌面缩略图不可用时，用当前壁纸作为兜底背景。</summary>
    private void LoadWallpaper()
    {
        try
        {
            var sb = new StringBuilder(1024);
            if (!NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
            {
                return;
            }

            string path = sb.ToString();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();

            Content = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        }
        catch
        {
            // 壁纸仅供兜底，失败时保留纯色背景
        }
    }
}
