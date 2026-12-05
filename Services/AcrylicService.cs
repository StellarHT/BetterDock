using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Dock2.Interop;

namespace Dock2.Services;

/// <summary>纯透明窗口（layered 逐像素透明）+ 圆角窗口区域，供 Dock、托盘复用（仅适配 Win11）。</summary>
public static class AcrylicService
{
    private static readonly string DiagPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterDock", "acrylic.log");

    /// <summary>把合成目标背景设为全透明：不模糊、不着色，壁纸直接透出。</summary>
    public static void ApplyBackdrop(Window window, bool dark)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            HwndSource? source = HwndSource.FromHwnd(hwnd);
            if (source?.CompositionTarget != null)
            {
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
            }

            Log($"hwnd=0x{hwnd.ToInt64():X} transparent");
        }
        catch (Exception ex)
        {
            Log("EX " + ex.Message);
        }
    }

    /// <summary>用窗口区域裁剪出圆角/胶囊外形（对亚克力同样生效）。</summary>
    public static void ApplyRoundedRegion(Window window, double radiusDip)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        int w = (int)Math.Round(window.ActualWidth * dpi.DpiScaleX);
        int h = (int)Math.Round(window.ActualHeight * dpi.DpiScaleY);
        if (w <= 0 || h <= 0) return;

        int diameter = (int)Math.Round(radiusDip * 2 * dpi.DpiScaleX);
        diameter = Math.Min(diameter, Math.Min(w, h));

        IntPtr rgn = NativeMethods.CreateRoundRectRgn(0, 0, w + 1, h + 1, diameter, diameter);
        if (rgn == IntPtr.Zero) return;

        NativeMethods.SetWindowRgn(hwnd, rgn, true);
        // SetWindowRgn 成功后区域归系统管理，不需要 DeleteObject
    }

    /// <summary>用已知像素尺寸直接裁剪圆角窗口（用于布局完成前的窗口）。</summary>
    public static void ApplyRoundedRegionPx(IntPtr hwnd, int widthPx, int heightPx, int radiusPx)
    {
        if (hwnd == IntPtr.Zero || widthPx <= 0 || heightPx <= 0) return;
        int diameter = Math.Min(radiusPx * 2, Math.Min(widthPx, heightPx));
        IntPtr rgn = NativeMethods.CreateRoundRectRgn(0, 0, widthPx + 1, heightPx + 1, diameter, diameter);
        if (rgn == IntPtr.Zero) return;
        NativeMethods.SetWindowRgn(hwnd, rgn, true);
    }

    /// <summary>让工具窗口不进入 Alt+Tab / 不抢占焦点。</summary>
    public static void MakeNoActivate(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DiagPath)!);
            File.AppendAllText(DiagPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
        }
        catch
        {
            // ignore
        }
    }
}
