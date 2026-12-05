using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Dock2.Interop;
using Dock2.Models;
using Dock2.Services;

namespace Dock2.UI;

public partial class MainWindow : Window
{
    private readonly WindowService _windowService = new();
    private readonly IconService _iconService = new();
    private readonly ConfigService _configService = new();
    private readonly DockItemService _dockItems;
    private readonly TaskbarService _taskbar = new();
    private readonly ObservableCollection<DockEntry> _entries = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _hotzoneTimer;
    private readonly DispatcherTimer _retractTimer;
    private readonly DispatcherTimer _dragHoldTimer;

    private const byte VK_S = 0x53;
    private const byte VK_TAB = 0x09;
    private const byte VK_ESCAPE = 0x1B;
    private const string SearchSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string AdvancedSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    private int _searchMode = -1;
    private bool _taskViewVisible = true;
    private bool _searchOpen;

    // 图标长按拖拽排序
    private DockEntry? _dragEntry;
    private FrameworkElement? _dragElement;
    private bool _dragReady;
    private int _dragStartX, _dragStartY;

    private PreviewWindow? _preview;
    private TrayWindow? _tray;
    private TrayIconService? _trayIcon;
    private DockEntry? _hoverEntry;
    private Rect _hoverIconRect;
    private IntPtr _hwnd;
    private IntPtr _primaryMonitor;
    private HwndSource? _source;
    private DispatcherTimer? _displayTimer;
    private int _tick;

    // 布局 / 显示状态（物理像素）
    private bool _layoutReady;
    private bool _maximizedPresent;   // 主屏存在最大化/全屏窗口
    private bool _revealed;           // 最大化时由底部热区唤出

    private int _dockLeftPx, _dockWidthPx, _dockHeightPx;
    private int _visibleTopPx, _hiddenTopPx, _currentTopPx;
    private int _monitorLeftPx, _monitorRightPx, _monitorBottomPx;

    // 平滑动效
    private bool _animating;
    private int _animFrom, _animTo;
    private DateTime _animStart;
    private const double AnimDurationMs = 220;

    public MainWindow()
    {
        InitializeComponent();

        _dockItems = new DockItemService(_windowService, _iconService, _configService);
        IconList.ItemsSource = _entries;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _uiTimer.Tick += OnUiTick;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1200) };
        _refreshTimer.Tick += (_, _) => RefreshEntries();

        _hoverTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(220) };
        _hoverTimer.Tick += OnHoverTimer;

        // 底部热区检测（最大化时唤出 Dock）
        _hotzoneTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(30) };
        _hotzoneTimer.Tick += OnHotzoneTick;

        // 鼠标离开后 1.5s 收回
        _retractTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1500) };
        _retractTimer.Tick += OnRetractTick;

        // 左键长按约 0.42s 进入拖拽排序
        _dragHoldTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(420) };
        _dragHoldTimer.Tick += OnDragHoldTick;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        ContentRendered += (_, _) =>
        {
            // 窗口可见后再应用一次亚克力，确保 DWM 材质生效
            AcrylicService.ApplyBackdrop(this, false);
            ApplyLayout();
        };
        SizeChanged += (_, _) => ApplyLayout();
        Closing += OnClosing;
    }

    // ---------------- 生命周期 ----------------

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        AcrylicService.ApplyBackdrop(this, false);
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

    /// <summary>分辨率/缩放切换会连续收到多条消息，去抖后再重新布局。</summary>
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

        // 直接吸附到新的屏幕坐标，避免沿用旧分辨率下的位置
        _layoutReady = false;
        ApplyLayout();
        HidePreview();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _taskbar.Hide();
        UpdateTaskbarItemSettings();
        RefreshEntries();
        ApplyLayout();
        _maximizedPresent = IsMaximizedWindowPresent();

        _tray = new TrayWindow();
        _tray.ExitRequested += (_, _) => ExitApplication();
        _tray.Show();

        // 系统通知区域图标（出现在“显示隐藏的图标”中）
        _trayIcon = new TrayIconService();
        _trayIcon.OpenRequested += (_, _) => RevealDock();
        _trayIcon.ExitRequested += (_, _) => ExitApplication();
        // 等托盘自身布局完成后再设定初始显隐，避免位置竞态
        Dispatcher.BeginInvoke(new Action(() => _tray.SetVisible(!_maximizedPresent, animate: false)),
            DispatcherPriority.Loaded);

        _uiTimer.Start();
        _refreshTimer.Start();
        _hotzoneTimer.Start();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        EndDrag(commit: false);
        StopAllTimers();
        CloseTrayIcon();
        CloseTray();
        HidePreview();
        _taskbar.Show();
    }

    private void StopAllTimers()
    {
        _uiTimer.Stop();
        _refreshTimer.Stop();
        _hoverTimer.Stop();
        _hotzoneTimer.Stop();
        _retractTimer.Stop();
        _dragHoldTimer.Stop();
        if (_animating)
        {
            CompositionTarget.Rendering -= OnAnimFrame;
            _animating = false;
        }
    }

    // ---------------- 布局 / 定位 / 滑入滑出动画 ----------------

    private void ApplyLayout()
    {
        if (_hwnd == IntPtr.Zero) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double widthPx = ActualWidth * dpi.DpiScaleX;
        double heightPx = ActualHeight * dpi.DpiScaleY;
        if (widthPx <= 1 || heightPx <= 1) return;

        _dockWidthPx = (int)Math.Round(widthPx);
        _dockHeightPx = (int)Math.Round(heightPx);

        AcrylicService.ApplyRoundedRegion(this, ActualHeight / 2);

        if (_primaryMonitor == IntPtr.Zero) return;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(_primaryMonitor, ref info)) return;

        _monitorLeftPx = info.rcMonitor.Left;
        _monitorRightPx = info.rcMonitor.Right;
        _monitorBottomPx = info.rcMonitor.Bottom;

        _dockLeftPx = (int)Math.Round(info.rcMonitor.Left + (info.rcMonitor.Width - widthPx) / 2.0);
        _visibleTopPx = (int)Math.Round(info.rcMonitor.Bottom - heightPx - 6);
        _hiddenTopPx = info.rcMonitor.Bottom;

        SyncPosition(animate: _layoutReady);
        _layoutReady = true;
    }

    /// <summary>当前应当处于的纵向位置：普通窗口常驻可见；最大化时仅在热区唤出时可见。</summary>
    private int ComputeTargetTop() => !_maximizedPresent || _revealed ? _visibleTopPx : _hiddenTopPx;

    private void SyncPosition(bool animate)
    {
        int target = ComputeTargetTop();

        if (!animate || !_layoutReady)
        {
            SetDockPos(_dockLeftPx, target);
            _currentTopPx = target;
            return;
        }

        if (_currentTopPx != target)
        {
            AnimateTopTo(target);
        }
        else
        {
            // 纵向未变，仅校正水平居中（尺寸变化时）
            SetDockPos(_dockLeftPx, _currentTopPx);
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
            SetDockPos(_dockLeftPx, _animTo);
            _currentTopPx = _animTo;
            return;
        }

        double eased = 1 - Math.Pow(1 - t, 3); // easeOutCubic
        int top = (int)Math.Round(_animFrom + (_animTo - _animFrom) * eased);
        SetDockPos(_dockLeftPx, top);
        _currentTopPx = top;
    }

    /// <summary>按物理像素定位并始终置顶（不抢焦点），定期调用可防止 Dock 被覆盖后“消失”。</summary>
    private void SetDockPos(int leftPx, int topPx)
    {
        if (_hwnd == IntPtr.Zero) return;
        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, leftPx, topPx, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    // ---------------- 托盘窗口联动 ----------------

    /// <summary>托盘与 Dock 保持一致的显示/隐藏状态（最大化时同步收回）。</summary>
    private void SyncTray()
    {
        _tray?.SetVisible(!_maximizedPresent || _revealed, animate: _layoutReady);
    }

    /// <summary>点击托盘应用图标：唤出 Dock。</summary>
    private void RevealDock()
    {
        if (_maximizedPresent)
        {
            _revealed = true;
            _retractTimer.Stop();
            SyncPosition(animate: true);
            SyncTray();
        }
        else
        {
            SetDockPos(_dockLeftPx, _currentTopPx);
        }
    }

    private void CloseTrayIcon()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    private void CloseTray()
    {
        if (_tray == null) return;
        _tray.Stop();
        _tray.Close();
        _tray = null;
    }

    // ---------------- 图标数据 ----------------

    private void RefreshEntries()
    {
        // 拖拽排序期间不要用后台刷新打断用户操作
        if (_dragEntry is not null) return;

        List<DockEntry> desired;
        try
        {
            desired = _dockItems.Build();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[BetterDock] 枚举窗口失败: " + ex);
            return;
        }

        for (int i = 0; i < desired.Count; i++)
        {
            if (i >= _entries.Count)
            {
                _entries.Add(desired[i]);
                continue;
            }

            if (ReferenceEquals(_entries[i], desired[i])) continue;

            int existing = _entries.IndexOf(desired[i]);
            if (existing >= 0)
            {
                _entries.Move(existing, i);
            }
            else
            {
                _entries.Insert(i, desired[i]);
            }
        }

        while (_entries.Count > desired.Count)
        {
            _entries.RemoveAt(_entries.Count - 1);
        }

        UpdateActiveState();
    }

    private void UpdateActiveState()
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        foreach (DockEntry entry in _entries)
        {
            entry.IsActive = foreground != IntPtr.Zero && entry.Windows.Any(w => w.Handle == foreground);
        }
    }

    // ---------------- 定时器 ----------------

    private void OnUiTick(object? sender, EventArgs e)
    {
        _tick++;
        _searchOpen = IsWindowsSearchForeground();
        if (_tick % 4 == 0)
        {
            UpdateTaskbarItemSettings();
        }

        if (_tick % 6 == 0)
        {
            _taskbar.EnsureHidden();
        }

        bool maxNow = IsMaximizedWindowPresent();
        if (maxNow != _maximizedPresent)
        {
            _maximizedPresent = maxNow;
            if (!maxNow)
            {
                _revealed = false;
                _retractTimer.Stop();
            }
            else
            {
                HidePreview();
            }

            SyncPosition(animate: true);
            SyncTray();
        }
        else if (!_maximizedPresent || _revealed)
        {
            // 可见状态下定期重新置顶，防止被其它窗口覆盖导致“消失”
            SetDockPos(_dockLeftPx, _currentTopPx);
            _tray?.BringToFront();
        }

        UpdateActiveState();
        CheckPreviewCursor();
    }

    /// <summary>判断主屏是否存在最大化/全屏窗口（排除桌面与任务栏窗口）。</summary>
    private bool IsMaximizedWindowPresent()
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;

        IntPtr root = NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero || root == _hwnd) return false;

        NativeMethods.GetWindowThreadProcessId(root, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;

        // 桌面 / 任务栏铺满全屏，不能当作“最大化应用”，否则点击桌面、最小化/关闭窗口后 Dock 会错误地消失
        var sb = new StringBuilder(64);
        NativeMethods.GetClassName(root, sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls == "Progman" || cls == "WorkerW" ||
            cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
            cls == "Shell_CharmWindow")
        {
            return false;
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(root, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero || monitor != _primaryMonitor) return false;

        if (NativeMethods.IsZoomed(root)) return true;

        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return false;
        if (!NativeMethods.GetWindowRect(root, out NativeMethods.RECT rect)) return false;

        return rect.Left <= info.rcMonitor.Left && rect.Top <= info.rcMonitor.Top &&
               rect.Right >= info.rcMonitor.Right && rect.Bottom >= info.rcMonitor.Bottom;
    }

    private void OnHotzoneTick(object? sender, EventArgs e)
    {
        if (!_maximizedPresent) return;
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT p)) return;

        bool overDock = NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT r) &&
                        p.X >= r.Left - 3 && p.X <= r.Right + 3 &&
                        p.Y >= r.Top - 3 && p.Y <= r.Bottom + 3;

        bool atBottom = p.X >= _monitorLeftPx && p.X <= _monitorRightPx &&
                        p.Y >= _monitorBottomPx - 3;

        bool wantReveal = overDock || atBottom;
        if (wantReveal)
        {
            if (!_revealed)
            {
                _revealed = true;
                _retractTimer.Stop();
                SyncPosition(animate: true);
                SyncTray();
            }
            else
            {
                _retractTimer.Stop();
            }
        }
        else if (_revealed && !_retractTimer.IsEnabled)
        {
            _retractTimer.Start();
        }
    }

    private void OnRetractTick(object? sender, EventArgs e)
    {
        _retractTimer.Stop();
        _revealed = false;
        HidePreview();
        SyncPosition(animate: true);
        SyncTray();
    }

    // ---------------- 图标交互 ----------------

    private void Icon_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_dragEntry is not null) return;
        if (sender is not FrameworkElement element || element.DataContext is not DockEntry entry) return;

        _hoverEntry = entry;
        _hoverIconRect = GetScreenRectPx(element);
        _hoverTimer.Stop();

        if (entry.Windows.Count > 0)
        {
            _hoverTimer.Start();
        }
        else
        {
            HidePreview();
        }
    }

    private void Icon_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverTimer.Stop();
    }

    private void OnHoverTimer(object? sender, EventArgs e)
    {
        _hoverTimer.Stop();
        if (_hoverEntry is null || _hoverEntry.Windows.Count == 0) return;
        ShowPreview(_hoverEntry);
    }

    private void Icon_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is not FrameworkElement element || element.DataContext is not DockEntry entry) return;
        if (string.IsNullOrWhiteSpace(entry.ExePath) && entry.Windows.Count == 0) return;

        _dragEntry = entry;
        _dragElement = element;
        _dragReady = false;

        if (NativeMethods.GetCursorPos(out NativeMethods.POINT point))
        {
            _dragStartX = point.X;
            _dragStartY = point.Y;
        }

        // 长按期间不显示缩略图预览
        _hoverTimer.Stop();
        HidePreview();

        _dragHoldTimer.Stop();
        _dragHoldTimer.Start();
    }

    private void OnDragHoldTick(object? sender, EventArgs e)
    {
        _dragHoldTimer.Stop();
        if (_dragEntry is null || _dragElement is null) return;
        if (Mouse.LeftButton != MouseButtonState.Pressed || IsPointerMovedTooFar())
        {
            CancelPendingDrag();
            return;
        }

        if (!IconList.CaptureMouse())
        {
            CancelPendingDrag();
            return;
        }

        _dragReady = true;
        _hoverTimer.Stop();
        HidePreview();
        _dragElement.Opacity = 0.65;
        _dragElement.Cursor = Cursors.SizeAll;
    }

    private void IconList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragEntry is null) return;

        if (!_dragReady)
        {
            if (e.LeftButton != MouseButtonState.Pressed || IsPointerMovedTooFar())
            {
                CancelPendingDrag();
            }

            return;
        }

        ReorderDragByCursor(e);
    }

    private void IconList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragReady) return;
        EndDrag(commit: true);
        e.Handled = true;
    }

    private void IconList_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragReady) EndDrag(commit: true);
    }

    /// <summary>拖动过程中根据光标位置实时调整图标顺序。</summary>
    private void ReorderDragByCursor(MouseEventArgs e)
    {
        if (_dragEntry is null) return;
        int from = _entries.IndexOf(_dragEntry);
        if (from < 0) return;

        Point cursor = e.GetPosition(IconList);
        int insertAt = _entries.Count;

        for (int i = 0; i < _entries.Count; i++)
        {
            if (IconList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container) continue;

            GeneralTransform transform = container.TransformToAncestor(IconList);
            Point origin = transform.Transform(new Point(0, 0));
            double center = origin.X + container.ActualWidth / 2;
            if (cursor.X < center)
            {
                insertAt = i;
                break;
            }
        }

        int target = insertAt > from ? insertAt - 1 : insertAt;
        if (target >= 0 && target != from)
        {
            _entries.Move(from, target);
        }
    }

    private bool IsPointerMovedTooFar()
    {
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT point)) return false;
        int dx = point.X - _dragStartX;
        int dy = point.Y - _dragStartY;
        return dx * dx + dy * dy > 36;
    }

    private void CancelPendingDrag()
    {
        if (_dragReady) return;
        _dragHoldTimer.Stop();

        if (_dragElement is not null)
        {
            _dragElement.Opacity = 1;
            _dragElement.Cursor = Cursors.Hand;
        }

        _dragEntry = null;
        _dragElement = null;
    }

    private void EndDrag(bool commit)
    {
        bool wasDragging = _dragReady;
        _dragReady = false;
        _dragHoldTimer.Stop();

        if (_dragElement is not null)
        {
            _dragElement.Opacity = 1;
            _dragElement.Cursor = Cursors.Hand;
        }

        DockEntry? entry = _dragEntry;
        _dragEntry = null;
        _dragElement = null;

        if (IconList.IsMouseCaptured)
        {
            IconList.ReleaseMouseCapture();
        }

        if (wasDragging && commit && entry is not null)
        {
            _dockItems.SaveOrder(_entries);
        }
    }

    private void Icon_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not DockEntry entry) return;

        if (_dragReady)
        {
            EndDrag(commit: true);
            return;
        }

        CancelPendingDrag();

        _hoverTimer.Stop();
        HidePreview();

        if (entry.Windows.Count > 0)
        {
            IntPtr foreground = NativeMethods.GetForegroundWindow();

            // 只有一个窗口：已在前台则最小化，否则恢复/激活（与 Win11 任务栏一致）
            if (entry.Windows.Count == 1)
            {
                AppWindowInfo only = entry.Windows[0];
                if (!NativeMethods.IsIconic(only.Handle) && foreground == only.Handle)
                {
                    NativeMethods.ShowWindow(only.Handle, NativeMethods.SW_MINIMIZE);
                    UpdateActiveState();
                    return;
                }
            }

            AppWindowInfo? target = entry.Windows.FirstOrDefault(w => w.Handle == foreground)
                                    ?? entry.Windows.FirstOrDefault(w => NativeMethods.IsIconic(w.Handle))
                                    ?? entry.Windows[0];
            _windowService.Activate(target.Handle);
            UpdateActiveState();
        }
        else if (!string.IsNullOrWhiteSpace(entry.ExePath))
        {
            // 应用仍在运行但窗口被隐藏（任务管理器“最小化时隐藏”、托盘应用等）：先尝试还原它
            IntPtr hidden = _windowService.FindHiddenWindowForProcess(entry.ExePath);
            if (hidden != IntPtr.Zero && _windowService.Activate(hidden))
            {
                UpdateActiveState();
                return;
            }

            Launch(entry);
        }
    }

    private void Icon_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement element || element.DataContext is not DockEntry entry) return;
        ShowIconMenu(element, entry);
    }

    private void ShowIconMenu(FrameworkElement anchor, DockEntry entry)
    {
        var menu = new ContextMenu
        {
            Style = TryFindResource("MenuStyle") as Style,
            PlacementTarget = anchor,
            Placement = PlacementMode.Top,
        };

        if (!string.IsNullOrWhiteSpace(entry.ExePath))
        {
            menu.Items.Add(CreateMenuItem("启动新实例", () => Launch(entry)));
        }

        if (entry.Windows.Count > 0)
        {
            menu.Items.Add(CreateMenuItem("关闭全部窗口", () =>
            {
                foreach (AppWindowInfo window in entry.Windows.ToList())
                {
                    _windowService.CloseWindow(window.Handle);
                }
            }));
        }

        if (entry.IsPinned)
        {
            menu.Items.Add(CreateMenuItem("从 Dock 取消固定", () =>
            {
                _dockItems.Unpin(entry);
                RefreshEntries();
            }));
        }
        else
        {
            menu.Items.Add(CreateMenuItem("固定到 Dock", () =>
            {
                _dockItems.Pin(entry);
                RefreshEntries();
            }));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("退出 BetterDock", ExitApplication));

        menu.IsOpen = true;
    }

    private MenuItem CreateMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        if (TryFindResource("MenuItemStyle") is Style style)
        {
            item.Style = style;
        }

        item.Click += (_, _) => action();
        return item;
    }

    // ---------------- 预览面板 ----------------

    private void ShowPreview(DockEntry entry)
    {
        _preview ??= CreatePreviewWindow();
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _preview.ShowFor(entry.Windows.ToList(), _hoverIconRect, scale);
    }

    private PreviewWindow CreatePreviewWindow()
    {
        var preview = new PreviewWindow();
        preview.WindowClicked += (_, window) =>
        {
            HidePreview();
            _windowService.Activate(window.Handle);
            UpdateActiveState();
        };
        return preview;
    }

    private void HidePreview()
    {
        _preview?.HidePreview();
    }

    private void CheckPreviewCursor()
    {
        if (_preview is null || !_preview.IsVisible) return;
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT point)) return;

        bool inIcon = point.X >= _hoverIconRect.Left - 4 && point.X <= _hoverIconRect.Right + 4 &&
                      point.Y >= _hoverIconRect.Top - 4 && point.Y <= _hoverIconRect.Bottom + 4;

        bool inPopup = false;
        IntPtr previewHandle = new WindowInteropHelper(_preview).Handle;
        if (previewHandle != IntPtr.Zero && NativeMethods.GetWindowRect(previewHandle, out NativeMethods.RECT rect))
        {
            inPopup = point.X >= rect.Left && point.X <= rect.Right && point.Y >= rect.Top && point.Y <= rect.Bottom;
        }

        if (!inIcon && !inPopup)
        {
            HidePreview();
        }
    }

    // ---------------- 启动 / 系统 ----------------

    private void Launch(DockEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ExePath)) return;
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = entry.ExePath,
                UseShellExecute = true,
            };

            if (!string.IsNullOrWhiteSpace(entry.Arguments))
            {
                info.Arguments = entry.Arguments;
            }

            Process.Start(info);

            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                RefreshEntries();
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法启动“{entry.Name}”：\n{ex.Message}", "BetterDock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StartButton_Click(object sender, MouseButtonEventArgs e)
    {
        OpenWindowsStart();
    }

    private void SearchPill_Click(object sender, MouseButtonEventArgs e)
    {
        // 搜索已打开：再次点击收起。
        // 点击 Dock 本身可能已让搜索面板自动收起，此时只更新状态、不要重新弹出。
        if (IsWindowsSearchForeground())
        {
            SendEscape();
            _searchOpen = false;
            return;
        }

        if (_searchOpen)
        {
            _searchOpen = false;
            return;
        }

        SendWinHotkey(VK_S); // Win + S → Windows 搜索
        _searchOpen = true;
    }

    /// <summary>当前前台窗口是否为 Windows 搜索（SearchHost.exe）。</summary>
    private static bool IsWindowsSearchForeground()
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;

        NativeMethods.GetWindowThreadProcessId(foreground, out uint pid);
        string? path = WindowService.TryGetProcessPath(pid);
        if (string.IsNullOrEmpty(path)) return false;

        return string.Equals(Path.GetFileName(path), "SearchHost.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static void SendEscape()
    {
        NativeMethods.keybd_event(VK_ESCAPE, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(VK_ESCAPE, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private void TaskViewButton_Click(object sender, MouseButtonEventArgs e)
    {
        SendWinHotkey(VK_TAB); // Win + Tab → 任务视图
    }

    private static void OpenWindowsStart()
    {
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private static void SendWinHotkey(byte vk)
    {
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(vk, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(vk, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_LWIN, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    // ---------------- 任务栏项设置（搜索 / 任务视图） ----------------

    /// <summary>
    /// 跟随系统“设置 → 个性化 → 任务栏 → 任务栏项”：
    /// SearchboxTaskbarMode：0 隐藏 / 1 仅图标 / 2 搜索框 / 3 图标和标签；
    /// ShowTaskViewButton：1 显示、0 隐藏，注册表缺失时视为显示。
    /// </summary>
    private void UpdateTaskbarItemSettings()
    {
        int searchMode = ReadSearchMode();
        if (searchMode != _searchMode)
        {
            _searchMode = searchMode;
            ApplySearchMode(searchMode);
        }

        bool showTaskView = ReadShowTaskViewButton();
        if (showTaskView != _taskViewVisible)
        {
            _taskViewVisible = showTaskView;
            TaskViewButton.Visibility = showTaskView ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ApplySearchMode(int mode)
    {
        switch (mode)
        {
            case 0: // 隐藏
                SearchBox.Visibility = Visibility.Collapsed;
                SearchIconButton.Visibility = Visibility.Collapsed;
                break;

            case 1: // 仅搜索图标
                SearchBox.Visibility = Visibility.Collapsed;
                SearchIconButton.Visibility = Visibility.Visible;
                break;

            case 2: // 搜索框：更宽，内容左对齐
                SearchBox.Width = 160;
                SearchContent.HorizontalAlignment = HorizontalAlignment.Left;
                SearchContent.Margin = new Thickness(14, 0, 14, 0);
                SearchIconButton.Visibility = Visibility.Collapsed;
                SearchBox.Visibility = Visibility.Visible;
                break;

            default: // 图标和标签：紧凑胶囊，内容居中
                SearchBox.Width = 112;
                SearchContent.HorizontalAlignment = HorizontalAlignment.Center;
                SearchContent.Margin = new Thickness(0);
                SearchIconButton.Visibility = Visibility.Collapsed;
                SearchBox.Visibility = Visibility.Visible;
                break;
        }
    }

    private static int ReadSearchMode()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SearchSettingsKey);
            return key?.GetValue("SearchboxTaskbarMode") is int mode ? Math.Clamp(mode, 0, 3) : 3;
        }
        catch
        {
            return 3;
        }
    }

    private static bool ReadShowTaskViewButton()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AdvancedSettingsKey);
            return key?.GetValue("ShowTaskViewButton") is not int value || value != 0;
        }
        catch
        {
            return true;
        }
    }

    private Rect GetScreenRectPx(FrameworkElement element)
    {
        Point topLeft = element.PointToScreen(new Point(0, 0));
        DpiScale dpi = VisualTreeHelper.GetDpi(element);
        return new Rect(topLeft.X, topLeft.Y, element.ActualWidth * dpi.DpiScaleX, element.ActualHeight * dpi.DpiScaleY);
    }

    // ---------------- 右键菜单 ----------------

    private void MenuRefresh_Click(object sender, RoutedEventArgs e) => RefreshEntries();

    private void MenuReloadPinned_Click(object sender, RoutedEventArgs e)
    {
        _dockItems.ReloadConfig();
        RefreshEntries();
    }

    private void MenuOpenConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_configService.ConfigPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "BetterDock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DockMenu_Opened(object sender, RoutedEventArgs e)
    {
        StartupMenuItem.IsChecked = StartupService.IsEnabled;
    }

    private void MenuStartup_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartupMenuItem.IsChecked;
        try
        {
            StartupService.SetEnabled(enable);
        }
        catch (Exception ex)
        {
            StartupMenuItem.IsChecked = !enable;
            MessageBox.Show($"设置开机自启动失败：\n{ex.Message}", "BetterDock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void ExitApplication()
    {
        StopAllTimers();
        CloseTrayIcon();
        CloseTray();
        HidePreview();
        _taskbar.Show();
        Application.Current.Shutdown();
    }
}
