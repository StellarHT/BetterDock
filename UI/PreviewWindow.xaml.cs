using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Dock2.Models;
using Dock2.Services;

namespace Dock2.UI;

/// <summary>应用图标的悬停预览面板：展示该应用下全部窗口的实时缩略图。</summary>
public partial class PreviewWindow : Window
{
    private const double CardWidth = 176;
    private const double CardHeight = 126;
    private const double Gap = 8;
    private const double Pad = 12;
    private const double ThumbInset = 2;
    private const double ThumbWidth = CardWidth - ThumbInset * 2;
    private const double ThumbHeight = 92;
    private const int MaxColumns = 6;
    private const double RadiusDip = 14;

    private readonly List<ThumbnailHost> _hosts = new();
    private readonly List<AppWindowInfo> _windows = new();
    private readonly DispatcherTimer _retryTimer;
    private readonly DispatcherTimer _peekPollTimer;
    private readonly DispatcherTimer _closeTimer;
    private PeekWindow? _peek;
    private ThumbnailHost? _peekCandidate;
    private long _peekSince;
    private IntPtr _closingHandle;
    private int _closeStage;
    private int _retryTicks;
    private double _scale = 1.0;
    private bool _chromeApplied;

    public event EventHandler<AppWindowInfo>? WindowClicked;

    public PreviewWindow()
    {
        InitializeComponent();
        RootPanel.RenderTransform = new TranslateTransform(0, 0);
        RootPanel.Opacity = 0;

        // 部分后台窗口的 DWM 表面尚未就绪，注册缩略图会失败；短暂重试直到成功
        _retryTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _retryTimer.Tick += (_, _) => RetryAttach();

        // 轮询光标是否悬停在缩略图上；停留约 350ms 后显示 Peek 预览
        _peekPollTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
        _peekPollTimer.Tick += (_, _) => PollPeek();

        // 关闭窗口的渐进式确认（WM_CLOSE → SC_CLOSE → 同步 WM_CLOSE）
        _closeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
        _closeTimer.Tick += (_, _) => VerifyClose();
    }

    /// <summary>预览面板出现：淡入 + 轻微上滑。</summary>
    private void FadeIn()
    {
        var tt = (TranslateTransform)RootPanel.RenderTransform;
        RootPanel.Opacity = 0;
        tt.Y = 10;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootPanel.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
    }

    public void ShowFor(IReadOnlyList<AppWindowInfo> windows, Rect anchorPx, double dpiScale)
    {
        if (windows.Count == 0) return;

        HidePeek();
        DisposeHosts();
        _windows.Clear();
        _windows.AddRange(windows);
        _scale = dpiScale > 0 ? dpiScale : 1.0;

        int columns = Math.Min(windows.Count, MaxColumns);
        int rows = (windows.Count + MaxColumns - 1) / MaxColumns;

        double widthDip = Pad * 2 + columns * CardWidth + (columns - 1) * Gap;
        double heightDip = Pad * 2 + rows * CardHeight + (rows - 1) * Gap;

        BuildCards(rows, columns);

        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (!_chromeApplied)
        {
            AcrylicService.ApplyBackdrop(this, true);
            AcrylicService.MakeNoActivate(this);
            _chromeApplied = true;
        }

        double widthPx = widthDip * _scale;
        double heightPx = heightDip * _scale;

        double leftPx = anchorPx.Left + anchorPx.Width / 2 - widthPx / 2;
        double topPx = anchorPx.Top - heightPx - 10;
        ClampToMonitor(anchorPx, ref leftPx, ref topPx, widthPx, heightPx);

        Width = widthDip;
        Height = heightDip;
        Left = leftPx / _scale;
        Top = topPx / _scale;

        if (!IsVisible) Show();

        AcrylicService.ApplyRoundedRegionPx(hwnd, (int)Math.Round(widthPx), (int)Math.Round(heightPx),
            (int)Math.Round(RadiusDip * _scale));

        FadeIn();
        Dispatcher.BeginInvoke(new Action(CreateHosts), DispatcherPriority.Loaded);
    }

    /// <summary>预览面板消失：淡出 + 轻微下滑后再隐藏窗口。</summary>
    public void HidePreview()
    {
        HidePeek();
        DisposeHosts();
        if (!IsVisible) return;

        var tt = (TranslateTransform)RootPanel.RenderTransform;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var opacity = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
        opacity.Completed += (_, _) =>
        {
            Hide();
            RootPanel.Opacity = 0;
        };

        RootPanel.BeginAnimation(UIElement.OpacityProperty, opacity);
        tt.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(10, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
    }

    private static void ClampToMonitor(Rect anchorPx, ref double leftPx, ref double topPx, double widthPx, double heightPx)
    {
        var point = new Interop.NativeMethods.POINT
        {
            X = (int)anchorPx.Left + (int)(anchorPx.Width / 2),
            Y = (int)anchorPx.Top,
        };

        IntPtr monitor = Interop.NativeMethods.MonitorFromPoint(point, Interop.NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new Interop.NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Interop.NativeMethods.MONITORINFO>() };
        if (monitor == IntPtr.Zero || !Interop.NativeMethods.GetMonitorInfo(monitor, ref info)) return;

        double minLeft = info.rcWork.Left + 8;
        double maxLeft = info.rcWork.Right - widthPx - 8;
        leftPx = Math.Max(minLeft, Math.Min(leftPx, maxLeft));

        double minTop = info.rcWork.Top + 8;
        topPx = Math.Max(minTop, topPx);
        if (topPx + heightPx > info.rcWork.Bottom - 4)
        {
            topPx = info.rcWork.Bottom - heightPx - 4;
        }
    }

    private void BuildCards(int rows, int columns)
    {
        CardPanel.Children.Clear();
        int index = 0;

        for (int row = 0; row < rows; row++)
        {
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, row == 0 ? 0 : Gap, 0, 0),
            };

            for (int col = 0; col < columns && index < _windows.Count; col++, index++)
            {
                bool lastInRow = col == columns - 1;
                rowPanel.Children.Add(CreateCard(_windows[index], lastInRow));
            }

            CardPanel.Children.Add(rowPanel);
        }
    }

    private static FrameworkElement CreateCard(AppWindowInfo window, bool lastInRow)
    {
        var card = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x27)),
            Margin = new Thickness(0, 0, lastInRow ? 0 : Gap, 0),
            ClipToBounds = true,
        };

        var title = new TextBlock
        {
            Text = window.Title,
            Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(ThumbInset + 2, 0, ThumbInset + 2, 7),
        };

        var grid = new Grid();
        grid.Children.Add(title);
        card.Child = grid;
        return card;
    }

    private void CreateHosts()
    {
        DisposeHosts();
        if (!IsVisible) return;

        IntPtr parent = new WindowInteropHelper(this).Handle;
        if (parent == IntPtr.Zero) return;
        if (!Interop.NativeMethods.GetWindowRect(parent, out Interop.NativeMethods.RECT popupRect)) return;

        int thumbWidth = (int)Math.Round(ThumbWidth * _scale);
        int thumbHeight = (int)Math.Round(ThumbHeight * _scale);

        for (int i = 0; i < _windows.Count; i++)
        {
            int col = i % MaxColumns;
            int row = i / MaxColumns;

            int x = popupRect.Left + (int)Math.Round((Pad + col * (CardWidth + Gap) + ThumbInset) * _scale);
            int y = popupRect.Top + (int)Math.Round((Pad + row * (CardHeight + Gap) + ThumbInset) * _scale);

            var host = new ThumbnailHost();
            AppWindowInfo window = _windows[i];
            host.Window = window;
            host.Clicked += (_, _) =>
            {
                // 点击缩略图是要显示该窗口，不能让 Peek 的“临时还原”把它再最小化
                _peek?.HidePeek(false);
                WindowClicked?.Invoke(this, window);
            };
            host.CloseRequested += (_, _) => CloseWindow(window);

            if (host.Create(parent, x, y, thumbWidth, thumbHeight, window.Handle))
            {
                _hosts.Add(host);
            }
            else
            {
                host.Dispose();
            }
        }

        if (_hosts.Exists(h => !h.IsAttached))
        {
            _retryTicks = 0;
            _retryTimer.Start();
        }

        if (_hosts.Count > 0)
        {
            _peekCandidate = null;
            _peekPollTimer.Start();
        }
    }

    /// <summary>重试注册尚未就绪的缩略图（最多约 5 秒）。</summary>
    private void RetryAttach()
    {
        bool pending = false;
        foreach (ThumbnailHost host in _hosts)
        {
            if (host.IsAttached) continue;
            if (!host.TryAttach()) pending = true;
        }

        if (!pending || ++_retryTicks >= 20) _retryTimer.Stop();
    }

    /// <summary>关闭该窗口（与 Win11 预览右上角 × 一致，只关这一个窗口）。</summary>
    private void CloseWindow(AppWindowInfo window)
    {
        _peek?.HidePeek(false);
        HidePreview();

        if (!WindowService.IsWindowAlive(window.Handle)) return;

        _closingHandle = window.Handle;
        _closeStage = 0;
        Interop.NativeMethods.PostMessage(window.Handle, Interop.NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        _closeTimer.Stop();
        _closeTimer.Start();
    }

    /// <summary>确认窗口是否已关闭；未关闭时逐级升级关闭方式。</summary>
    private void VerifyClose()
    {
        _closeTimer.Stop();
        if (!WindowService.IsWindowAlive(_closingHandle))
        {
            _closingHandle = IntPtr.Zero;
            return;
        }

        _closeStage++;
        if (_closeStage == 1)
        {
            WindowService.SendSystemClose(_closingHandle);
            _closeTimer.Start();
        }
        else if (_closeStage == 2)
        {
            WindowService.SendCloseBlocking(_closingHandle);
        }
        else
        {
            _closingHandle = IntPtr.Zero;
        }
    }

    // ---------------- Peek 预览 ----------------

    /// <summary>光标停留在某个缩略图上约 350ms 后显示 Peek；离开即隐藏。</summary>
    private void PollPeek()
    {
        if (!IsVisible)
        {
            HidePeek();
            return;
        }

        if (!Interop.NativeMethods.GetCursorPos(out Interop.NativeMethods.POINT point)) return;

        ThumbnailHost? hovered = _hosts.FirstOrDefault(h => h.IsAttached && h.ContainsCursor(point));
        if (hovered is null)
        {
            _peekCandidate = null;
            HidePeek();
            return;
        }

        if (!ReferenceEquals(hovered, _peekCandidate))
        {
            _peekCandidate = hovered;
            _peekSince = Environment.TickCount64;
            HidePeek();
            return;
        }

        if (Environment.TickCount64 - _peekSince < 350) return;
        AppWindowInfo? window = hovered.Window;
        if (window is null) return;
        if (_peek is not null && _peek.IsVisible && _peek.Target == window.Handle) return;

        // 覆盖层压在预览面板之下：预览缩略图、Dock、托盘仍然可见
        IntPtr below = new WindowInteropHelper(this).Handle;

        _peek ??= new PeekWindow();
        _peek.ShowPeek(window.Handle, below);
    }

    private void HidePeek()
    {
        _peek?.HidePeek();
    }

    private void DisposeHosts()
    {
        _peekPollTimer.Stop();
        _peekCandidate = null;
        HidePeek();
        _retryTimer.Stop();

        foreach (ThumbnailHost host in _hosts)
        {
            host.Dispose();
        }

        _hosts.Clear();
    }
}
