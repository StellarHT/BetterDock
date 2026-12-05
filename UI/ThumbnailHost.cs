using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Dock2.Interop;
using Dock2.Models;

namespace Dock2.UI;

/// <summary>
/// 承载 DWM 实况缩略图的宿主窗口。
/// DWM 只能把缩略图绘制到顶层窗口，所以每个缩略图使用一个独立的 WS_POPUP 宿主窗口。
/// 右上角另建一个置顶小窗口作为关闭按钮（DWM 缩略图会盖住宿主自身的内容/子窗口）。
/// </summary>
public sealed class ThumbnailHost : IDisposable
{
    private const int CloseButtonSize = 18;

    private HwndSource? _source;
    private HwndSource? _closeSource;
    private IntPtr _thumbnail;
    private IntPtr _sourceWindow;
    private int _screenX;
    private int _screenY;
    private int _width;
    private int _height;
    private int _closeLeft;
    private int _closeTop;

    public event EventHandler? Clicked;
    public event EventHandler? CloseRequested;

    public IntPtr Handle => _source?.Handle ?? IntPtr.Zero;

    /// <summary>该缩略图对应的窗口。</summary>
    public AppWindowInfo? Window { get; set; }

    /// <summary>鼠标是否位于该缩略图窗口内（物理像素坐标）。</summary>
    internal bool ContainsCursor(NativeMethods.POINT point)
    {
        if (_source is null) return false;
        if (!NativeMethods.GetWindowRect(_source.Handle, out NativeMethods.RECT rect)) return false;
        return point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;
    }

    /// <summary>缩略图是否已成功注册到 DWM（源窗口可能尚未渲染，需要重试）。</summary>
    public bool IsAttached => _thumbnail != IntPtr.Zero;

    public bool Create(IntPtr owner, int screenX, int screenY, int width, int height, IntPtr sourceWindow)
    {
        if (owner == IntPtr.Zero || width <= 0 || height <= 0 || sourceWindow == IntPtr.Zero) return false;

        _sourceWindow = sourceWindow;
        _screenX = screenX;
        _screenY = screenY;
        _width = width;
        _height = height;

        var parameters = new HwndSourceParameters("BetterDockThumbnailHost")
        {
            WindowStyle = unchecked((int)(NativeMethods.WS_POPUP | NativeMethods.WS_VISIBLE)),
            ExtendedWindowStyle = (int)(NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW),
            PositionX = screenX,
            PositionY = screenY,
            Width = width,
            Height = height,
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        NativeMethods.SetWindowPos(_source.Handle, NativeMethods.HWND_TOPMOST, screenX, screenY, width, height,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);

        CreateCloseButton(screenX, screenY, width);
        TryAttach();
        return true;
    }

    private void CreateCloseButton(int screenX, int screenY, int width)
    {
        int x = screenX + width - CloseButtonSize - 4;
        int y = screenY + 4;

        var parameters = new HwndSourceParameters("BetterDockThumbnailClose")
        {
            WindowStyle = unchecked((int)(NativeMethods.WS_POPUP | NativeMethods.WS_VISIBLE)),
            ExtendedWindowStyle = (int)(NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW),
            PositionX = x,
            PositionY = y,
            Width = CloseButtonSize,
            Height = CloseButtonSize,
            UsesPerPixelOpacity = true,
        };

        _closeSource = new HwndSource(parameters);
        _closeSource.AddHook(CloseWndProc);
        _closeSource.RootVisual = BuildCloseVisual();

        MoveCloseButton(x, y);
    }

    private void MoveCloseButton(int x, int y)
    {
        _closeLeft = x;
        _closeTop = y;
        if (_closeSource is null) return;
        NativeMethods.SetWindowPos(_closeSource.Handle, NativeMethods.HWND_TOPMOST, x, y, CloseButtonSize, CloseButtonSize,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
    }

    private static UIElement BuildCloseVisual()
    {
        var text = new TextBlock
        {
            Text = "×",
            Foreground = Brushes.White,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB4, 0x1E, 0x1E, 0x22)),
            CornerRadius = new CornerRadius(CloseButtonSize / 2.0),
            Child = text,
        };
    }

    /// <summary>尝试（重新）注册 DWM 缩略图；源窗口未就绪时返回 false，调用方稍后重试。</summary>
    public bool TryAttach()
    {
        if (_source is null || _sourceWindow == IntPtr.Zero) return false;
        if (_thumbnail != IntPtr.Zero) return true;

        if (NativeMethods.DwmRegisterThumbnail(_source.Handle, _sourceWindow, out IntPtr thumbnail) != 0)
        {
            return false;
        }

        // 源窗口尚未渲染时尺寸为 0，先注销，稍后重试
        if (NativeMethods.DwmQueryThumbnailSourceSize(thumbnail, out NativeMethods.SIZE size) != 0 ||
            size.cx <= 0 || size.cy <= 0)
        {
            NativeMethods.DwmUnregisterThumbnail(thumbnail);
            return false;
        }

        double scale = Math.Min((double)_width / size.cx, (double)_height / size.cy);
        int destWidth = Math.Max(1, (int)Math.Round(size.cx * scale));
        int destHeight = Math.Max(1, (int)Math.Round(size.cy * scale));

        // 让宿主窗口贴合缩略图实际比例，消除四周的黑色留白边框
        if (destWidth != _width || destHeight != _height)
        {
            int nx = _screenX + (_width - destWidth) / 2;
            int ny = _screenY + (_height - destHeight) / 2;
            NativeMethods.SetWindowPos(_source.Handle, NativeMethods.HWND_TOPMOST, nx, ny, destWidth, destHeight,
                NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
            MoveCloseButton(nx + destWidth - CloseButtonSize - 4, ny + 4);
        }

        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_VISIBLE | NativeMethods.DWM_TNP_OPACITY,
            rcDestination = new NativeMethods.RECT
            {
                Left = 0,
                Top = 0,
                Right = destWidth,
                Bottom = destHeight,
            },
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = false,
        };

        if (NativeMethods.DwmUpdateThumbnailProperties(thumbnail, ref props) != 0)
        {
            NativeMethods.DwmUnregisterThumbnail(thumbnail);
            return false;
        }

        _thumbnail = thumbnail;
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)NativeMethods.WM_LBUTTONUP)
        {
            // 关闭按钮偶尔会被缩略图宿主盖住：命中右上角关闭区域时仍执行关闭
            if (IsInCloseArea())
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Clicked?.Invoke(this, EventArgs.Empty);
            }

            handled = true;
        }

        return IntPtr.Zero;
    }

    private bool IsInCloseArea()
    {
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT point)) return false;
        return point.X >= _closeLeft && point.X < _closeLeft + CloseButtonSize &&
               point.Y >= _closeTop && point.Y < _closeTop + CloseButtonSize;
    }

    private IntPtr CloseWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)NativeMethods.WM_LBUTTONUP)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_thumbnail != IntPtr.Zero)
        {
            NativeMethods.DwmUnregisterThumbnail(_thumbnail);
            _thumbnail = IntPtr.Zero;
        }

        if (_closeSource is not null)
        {
            _closeSource.RemoveHook(CloseWndProc);
            _closeSource.Dispose();
            _closeSource = null;
        }

        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }
    }
}
