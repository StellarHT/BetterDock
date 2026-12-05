using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Dock2.Interop;
using Dock2.Services;

namespace Dock2.UI;

/// <summary>右下角悬浮托盘：系统图标 + 时钟，点击唤起 Win11 自带快速设置 / 日历面板。</summary>
public partial class TrayWindow : Window
{
    private const byte VK_A = 0x41;
    private const byte VK_B = 0x42;
    private const byte VK_N = 0x4E;
    private const byte VK_RETURN = 0x0D;

    public event EventHandler? ExitRequested;

    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _statusTimer;

    private IntPtr _hwnd;
    private IntPtr _primaryMonitor;
    private HwndSource? _source;
    private DispatcherTimer? _displayTimer;
    private bool _layoutReady;
    private bool _visible = true;

    private int _leftPx, _visibleTopPx, _hiddenTopPx, _currentTopPx;

    private bool _openingOverflow;
    private bool _animating;
    private int _animFrom, _animTo;
    private DateTime _animStart;
    private const double AnimDurationMs = 220;

    public TrayWindow()
    {
        InitializeComponent();

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        // 网络 / 电池状态每 4 秒刷新一次
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += (_, _) => UpdateStatus();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        ContentRendered += (_, _) =>
        {
            AcrylicService.ApplyBackdrop(this, true);
            ApplyLayout();
        };
        SizeChanged += (_, _) => ApplyLayout();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        AcrylicService.ApplyBackdrop(this, true);
        AcrylicService.MakeNoActivate(this);

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        var origin = new NativeMethods.POINT { X = 0, Y = 0 };
        _primaryMonitor = NativeMethods.MonitorFromPoint(origin, NativeMethods.MONITOR_DEFAULTTOPRIMARY);

        Dispatcher.BeginInvoke(new Action(ApplyLayout), DispatcherPriority.Loaded);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == NativeMethods.WM_DISPLAYCHANGE || (uint)msg == NativeMethods.WM_DPICHANGED)
        {
            ScheduleDisplayChange();
        }

        return IntPtr.Zero;
    }

    private void ScheduleDisplayChange()
    {
        if (_displayTimer == null)
        {
            _displayTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(300),
            };
            _displayTimer.Tick += (_, _) =>
            {
                _displayTimer!.Stop();
                OnDisplayChanged();
            };
        }

        _displayTimer.Stop();
        _displayTimer.Start();
    }

    private void OnDisplayChanged()
    {
        var origin = new NativeMethods.POINT { X = 0, Y = 0 };
        _primaryMonitor = NativeMethods.MonitorFromPoint(origin, NativeMethods.MONITOR_DEFAULTTOPRIMARY);

        if (_animating)
        {
            CompositionTarget.Rendering -= OnAnimFrame;
            _animating = false;
        }

        _layoutReady = false;
        ApplyLayout();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateClock();
        UpdateStatus();
        _clockTimer.Start();
        _statusTimer.Start();
    }

    /// <summary>由主窗口驱动：与 Dock 保持一致的显示/隐藏（含平滑动效）。</summary>
    public void SetVisible(bool visible, bool animate)
    {
        if (visible == _visible && animate) return;
        _visible = visible;
        SyncPosition(animate);
    }

    // ---------------- 布局 / 定位 ----------------

    private void ApplyLayout()
    {
        if (_hwnd == IntPtr.Zero) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double widthPx = ActualWidth * dpi.DpiScaleX;
        double heightPx = ActualHeight * dpi.DpiScaleY;
        if (widthPx <= 1 || heightPx <= 1) return;

        AcrylicService.ApplyRoundedRegion(this, ActualHeight / 2);

        if (_primaryMonitor == IntPtr.Zero) return;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(_primaryMonitor, ref info)) return;

        _leftPx = (int)Math.Round(info.rcMonitor.Right - widthPx - 8);
        _visibleTopPx = (int)Math.Round(info.rcMonitor.Bottom - heightPx - 8);
        _hiddenTopPx = info.rcMonitor.Bottom;

        SyncPosition(animate: _layoutReady);
        _layoutReady = true;
    }

    private int ComputeTargetTop() => _visible ? _visibleTopPx : _hiddenTopPx;

    private void SyncPosition(bool animate)
    {
        int target = ComputeTargetTop();
        if (!animate || !_layoutReady)
        {
            SetPos(_leftPx, target);
            _currentTopPx = target;
            return;
        }

        if (_currentTopPx != target)
        {
            AnimateTopTo(target);
        }
        else
        {
            SetPos(_leftPx, _currentTopPx);
        }
    }

    private void AnimateTopTo(int targetTopPx)
    {
        if (NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT r)) _currentTopPx = r.Top;
        if (targetTopPx == _currentTopPx) return;

        _animFrom = _currentTopPx;
        _animTo = targetTopPx;
        _animStart = DateTime.UtcNow;

        if (!_animating)
        {
            _animating = true;
            CompositionTarget.Rendering += OnAnimFrame;
        }
    }

    private void OnAnimFrame(object? sender, EventArgs e)
    {
        double t = (DateTime.UtcNow - _animStart).TotalMilliseconds / AnimDurationMs;
        if (t >= 1.0)
        {
            CompositionTarget.Rendering -= OnAnimFrame;
            _animating = false;
            SetPos(_leftPx, _animTo);
            _currentTopPx = _animTo;
            return;
        }

        double eased = 1 - Math.Pow(1 - t, 3);
        int top = (int)Math.Round(_animFrom + (_animTo - _animFrom) * eased);
        SetPos(_leftPx, top);
        _currentTopPx = top;
    }

    private void SetPos(int leftPx, int topPx)
    {
        if (_hwnd == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, leftPx, topPx, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>维持置顶（不抢焦点），供主窗口定期调用防止被覆盖。</summary>
    public void BringToFront()
    {
        if (_hwnd == IntPtr.Zero) return;
        SetPos(_leftPx, _currentTopPx);
    }

    public void Stop()
    {
        _clockTimer.Stop();
        _statusTimer.Stop();
        if (_animating)
        {
            CompositionTarget.Rendering -= OnAnimFrame;
            _animating = false;
        }
    }

    // ---------------- 时钟 ----------------

    private void UpdateClock()
    {
        DateTime now = DateTime.Now;
        DateTimeFormatInfo fmt = CultureInfo.CurrentCulture.DateTimeFormat;

        // 跟随系统：短时间格式 + 是否显示秒（系统设置 ShowSecondsInSystemClock）
        string pattern = fmt.ShortTimePattern;
        if (ShowSecondsInSystemClock() && !pattern.Contains("ss", StringComparison.Ordinal))
        {
            pattern = pattern.Replace("mm", "mm:ss");
        }

        TimeText.Text = now.ToString(pattern, CultureInfo.CurrentCulture);
        DateText.Text = now.ToString(fmt.ShortDatePattern, CultureInfo.CurrentCulture);
    }

    private static bool ShowSecondsInSystemClock()
    {
        try
        {
            object? value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                "ShowSecondsInSystemClock", null);
            return value is int n && n != 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------------- 网络 / 电池状态 ----------------

    private void UpdateStatus()
    {
        NetworkKind kind = TrayStatusService.GetNetworkKind();
        NetworkWlanText.Visibility = kind == NetworkKind.Wlan ? Visibility.Visible : Visibility.Collapsed;
        NetworkEthernetText.Visibility = kind == NetworkKind.Ethernet ? Visibility.Visible : Visibility.Collapsed;
        NetworkOffGrid.Visibility = kind == NetworkKind.None ? Visibility.Visible : Visibility.Collapsed;

        bool hasBattery = TrayStatusService.HasBattery();
        BatteryBorder.Visibility = hasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (hasBattery)
        {
            int percent = TrayStatusService.BatteryPercent();
            bool charging = TrayStatusService.IsCharging();
            string level = percent >= 0 ? $"电池 {percent}%" : "电池";
            BatteryBorder.ToolTip = charging ? level + "（充电中）" : level;
        }
    }

    // ---------------- 点击：唤起 Win11 自带面板 ----------------

    private void QuickSettings_Click(object sender, MouseButtonEventArgs e)
    {
        SendWinHotkey(VK_A); // Win + A → 快速设置
    }

    private void Clock_Click(object sender, MouseButtonEventArgs e)
    {
        SendWinHotkey(VK_N); // Win + N → 日历 / 通知中心
    }

    /// <summary>点击 ^：Win+B 聚焦系统托盘，再按 Enter 打开溢出窗口；失败则延时 5 秒重试。</summary>
    private async void TrayChevron_Click(object sender, MouseButtonEventArgs e)
    {
        if (_openingOverflow) return;
        _openingOverflow = true;
        try
        {
            if (await TryOpenOverflowAsync(400)) return;
            if (await TryOpenOverflowAsync(5000)) return;

            MessageBox.Show(this,
                "无法自动打开系统托盘溢出窗口。\n请按 Win+B 后按 Enter，或点击任务栏右下角的 ^ 图标。",
                "BetterDock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _openingOverflow = false;
        }
    }

    private static async Task<bool> TryOpenOverflowAsync(int enterDelayMs)
    {
        SendWinHotkey(VK_B);
        await Task.Delay(enterDelayMs);

        NativeMethods.keybd_event(VK_RETURN, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(VK_RETURN, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

        for (int i = 0; i < 8; i++)
        {
            await Task.Delay(150);
            if (IsOverflowOpen()) return true;
        }
        return false;
    }

    private static bool IsOverflowOpen()
    {
        IntPtr hwnd = NativeMethods.FindWindow("TopLevelWindowForOverflowXamlIsland", null);
        return hwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(hwnd);
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    private static void SendWinHotkey(byte vk)
    {
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(vk, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(vk, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }
}
