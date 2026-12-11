using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using ToDooo.Helpers;
using ToDooo.Interop;
using ToDooo.Models;
using ToDooo.Services;
using ToDooo.ViewModels;
using Windows.Graphics;

namespace ToDooo.Views;

/// <summary>贴在主窗口一侧的独立亚克力日历工具窗，保持主窗尺寸与视觉零抖动。</summary>
public sealed partial class CalendarHostWindow : Window
{
    private const int MinLogicalWidth = 580;
    private const int MinCollapsedLogicalWidth = 400;
    private const int MinLogicalHeight = 460;

    private readonly SettingsService _settings;
    private readonly Action _collapseRequested;
    private readonly IntPtr _hwnd;
    private readonly IntPtr _ownerHwnd;
    private readonly AppWindow _appWindow;
    private DesktopAcrylicController? _acrylic;
    private SystemBackdropConfiguration? _backdropConfig;
    private bool _forceClosing;
    private bool _slideFromRight = true;

    private bool _dragging;
    private NativeMethods.POINT _dragStartCursor;
    private NativeMethods.RECT _dragStartRect;

    private int _resizeHit;
    private NativeMethods.POINT _resizeStartCursor;
    private NativeMethods.RECT _resizeStartRect;

    public CalendarHostWindow(
        MainViewModel viewModel,
        SettingsService settings,
        CalendarSyncService calendarSync,
        IntPtr ownerHwnd,
        Action<TodoItem> editRequested,
        Action<TodoItem, DateTime> rescheduleRequested,
        Action<DateTime> createRequested,
        Action collapseRequested,
        CountdownStore? countdownStore = null,
        Action? openSettingsRequested = null)
    {
        _settings = settings;
        _collapseRequested = collapseRequested;
        _ownerHwnd = ownerHwnd;

        InitializeComponent();
        Root.RequestedTheme = Appearance.ToElementTheme((ThemeMode)settings.Current.ThemeMode);
        ThemePalette.ApplyTextControlPalette(Root.Resources);

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));

        ConfigureWindow(ownerHwnd);

        ElementCompositionPreview.SetIsTranslationEnabled(CalendarPane, true);
        var hostVisual = ElementCompositionPreview.GetElementVisual(ContentHost);
        hostVisual.Clip = hostVisual.Compositor.CreateInsetClip();

        CalendarPane.Attach(
            viewModel,
            settings,
            editRequested,
            rescheduleRequested,
            createRequested,
            shape => Root.SetCursor(shape),
            calendarSync,
            evt => _ = CalendarPane.ShowEventDetailAsync(evt),
            countdownStore: countdownStore);

        CalendarPane.HeaderDragPressed += HeaderDragPressed;
        CalendarPane.HeaderDragMoved += HeaderDragMoved;
        CalendarPane.HeaderDragReleased += HeaderDragReleased;
        CalendarPane.HeaderDragCaptureLost += HeaderDragCaptureLost;
        CalendarPane.RightPanelCollapsedChanged += OnDrawerCollapsedChanged;
        CalendarPane.SetCloseRequested(collapseRequested);
        CalendarPane.SetMaximizeRequested(ToggleMaximize);
        CalendarPane.SetMinimizeRequested(MinimizeCalendar);
        CalendarPane.SetOpenSettingsRequested(openSettingsRequested);

        // 恢复上次退出时的详情侧栏开合状态：重建窗口后左缘、上缘不动，先摆好侧栏再按最终宽度定窗。
        _drawerStateRestored = true;
        CalendarPane.ApplySavedDrawerState(_settings.Current.CalendarDetailsCollapsed);
        _drawerStateRestored = false;
        CalendarPane.HostAppWindow = _appWindow;
        CalendarPane.IsHostTopmost = () =>
            (NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64()
                & NativeMethods.WS_EX_TOPMOST) != 0;

        Root.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(Root_PointerPressed),
            handledEventsToo: true);
        Root.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(Root_PointerMoved),
            handledEventsToo: true);
        Root.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(Root_PointerReleased),
            handledEventsToo: true);

        Root.PointerEntered += Root_PointerEntered;
        Root.PointerExited += Root_PointerExited;

        _appWindow.Closing += (_, args) =>
        {
            if (_forceClosing)
            {
                return;
            }

            args.Cancel = true;
            _collapseRequested();
        };

        Closed += (_, _) =>
        {
            WindowCloak.Cancel(_hwnd, reveal: false);
            WindowAcrylic.DetachAndDispose(ref _acrylic, ref _backdropConfig);
        };
    }

    public CalendarWindow Calendar => CalendarPane;

    public AppWindow WindowInfo => _appWindow;

    public IntPtr Hwnd => _hwnd;

    public bool IsDraggingOrResizing => _dragging || _resizeHit != 0;

    public event EventHandler? DockPointerEntered;
    public event EventHandler? DockPointerExited;
    public event EventHandler? DockPointerPressed;

    public void RefreshTheme()
    {
        Root.RequestedTheme = Appearance.ToElementTheme((ThemeMode)_settings.Current.ThemeMode);
        ThemePalette.ApplyTextControlPalette(Root.Resources);
        ApplyWindowMaterial();
        CalendarPane.RefreshTheme();
    }

    public void JumpToToday() => CalendarPane.JumpToToday();

    public void BringToFront()
    {
        RestoreFromTaskbarIfMinimized();
        Activate();
        NativeMethods.SetForegroundWindow(_hwnd);
    }

    public void ShowNextTo(AppWindow? owner, Action? onShown = null)
    {
        // 重新摆放前先退出最大化 / 最小化，否则下次打开会停在上次的满屏或任务栏状态。
        if (_manualMaximized)
        {
            _manualMaximized = false;
            CalendarPane.SetMaximizedVisual(false);
        }

        RestoreFromTaskbarIfMinimized();

        CalendarPane.JumpToToday();
        var scale = DpiScale.ForOwner(owner, _hwnd);
        NativeMethods.RECT ownerRect;
        if (owner is null || !NativeMethods.GetWindowRect(Win32Interop.GetWindowFromWindowId(owner.Id), out ownerRect))
        {
            var fallback = DisplayArea.GetFromWindowId(owner?.Id ?? _appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            ownerRect = new NativeMethods.RECT
            {
                Left = fallback.X + fallback.Width - (int)Math.Round(340 * scale),
                Top = fallback.Y + 40,
                Right = fallback.X + fallback.Width,
                Bottom = fallback.Y + fallback.Height - 40,
            };
        }

        var area = DisplayArea.GetFromPoint(
            new PointInt32((ownerRect.Left + ownerRect.Right) / 2, ownerRect.Top + 20),
            DisplayAreaFallback.Nearest).WorkArea;

        var logicalWidth = CalendarPane.IsRightPanelCollapsed
            ? Math.Max(MinCollapsedLogicalWidth, _settings.Current.CalendarWidth - CalendarPane.CurrentDrawerWidthLogical)
            : Math.Max(MinLogicalWidth, _settings.Current.CalendarWidth);
        var width = (int)Math.Round(logicalWidth * scale);
        var ownerHeight = owner is null ? 0 : ownerRect.Bottom - ownerRect.Top;
        var minH = (int)Math.Round(MinLogicalHeight * scale);
        var height = Math.Clamp(
            ownerHeight > 0 ? ownerHeight : (int)Math.Round(Math.Max(MinLogicalHeight, _settings.Current.CalendarHeight) * scale),
            Math.Min(minH, area.Height),
            area.Height);
        int x;
        int y;
        bool placedOnLeft;
        var savedX = _settings.Current.CalendarX;
        var savedY = _settings.Current.CalendarY;
        if (savedX is { } sx && savedY is { } sy)
        {
            // 回到上次位置；若显示器拔掉或分辨率/DPI 变化，自动夹取到最近可用显示器的可见工作区。
            var targetArea = DisplayArea.GetFromPoint(
                new PointInt32(sx + width / 2, sy + height / 2),
                DisplayAreaFallback.Nearest).WorkArea;
            width = Math.Min(width, targetArea.Width);
            height = Math.Min(height, targetArea.Height);
            x = Math.Clamp(sx, targetArea.X, targetArea.X + Math.Max(0, targetArea.Width - width));
            y = Math.Clamp(sy, targetArea.Y, targetArea.Y + Math.Max(0, targetArea.Height - height));
            placedOnLeft = false;
        }
        else
        {
            if (owner is null)
            {
                width = Math.Min(width, area.Width);
                height = Math.Min(height, area.Height);
            }
            (x, y, placedOnLeft) = WindowSnap.PlaceNextTo(_hwnd, owner, width, height, preferLeft: false, allowOffscreen: true);
        }
        // 只摆放日历自己，绝不移动主窗口。

        _slideFromRight = placedOnLeft;

        var calVisual = ElementCompositionPreview.GetElementVisual(CalendarPane);
        calVisual.StopAnimation("Translation");
        calVisual.StopAnimation("Opacity");
        calVisual.Opacity = 0f;
        calVisual.Properties.InsertVector3("Translation", new Vector3(_slideFromRight ? 36f : -36f, 0f, 0f));

        CalendarPane.ResetLayoutCache();
        CalendarPane.ApplyThemeOnly();

        WindowCloak.ShowCloaked(
            _hwnd,
            Root,
            DispatcherQueue,
            () =>
            {
                // 日历窗口不置顶：点回待办窗口时它应当能被盖住。
                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeMethods.HWND_NOTOPMOST,
                    x, y, width, height,
                    NativeMethods.SWP_NOACTIVATE);
                _appWindow.Show();
                Activate();
            },
            onRevealed: () =>
            {
                CalendarPane.EnsureRefreshed();
                AnimateSlideIn(onShown);
            });
    }

    public void HideAnimated(Action? onHidden = null)
    {
        SaveCalendarSize();
        var calVisual = ElementCompositionPreview.GetElementVisual(CalendarPane);
        var compositor = calVisual.Compositor;

        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0f),
            new Vector2(1f, 1f));

        var slideAnim = compositor.CreateVector3KeyFrameAnimation();
        slideAnim.Duration = TimeSpan.FromMilliseconds(150);
        slideAnim.InsertKeyFrame(0f, Vector3.Zero);
        slideAnim.InsertKeyFrame(1f, new Vector3(_slideFromRight ? 36f : -36f, 0f, 0f), ease);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.Duration = TimeSpan.FromMilliseconds(130);
        fadeAnim.InsertKeyFrame(0f, 1f);
        fadeAnim.InsertKeyFrame(1f, 0f, ease);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_forceClosing)
            {
                return;
            }

            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
            calVisual.StopAnimation("Translation");
            calVisual.StopAnimation("Opacity");
            calVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            calVisual.Opacity = 1f;
            onHidden?.Invoke();
        });

        calVisual.StartAnimation("Translation", slideAnim);
        calVisual.StartAnimation("Opacity", fadeAnim);
        batch.End();
    }

    public void HideImmediate()
    {
        SaveCalendarSize();
        RestoreFromTaskbarIfMinimized();
        WindowCloak.Cancel(_hwnd, reveal: false);
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
    }

    /// <summary>窗口被收起时不能让它停在最小化：先把任务栏位置还掉再显示出来。</summary>
    private void RestoreFromTaskbarIfMinimized()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        SetTaskbarPresence(false);
    }

    public void ForceClose()
    {
        _forceClosing = true;
        WindowCloak.Cancel(_hwnd, reveal: false);
        Close();
    }

    private void AnimateSlideIn(Action? onCompleted)
    {
        var calVisual = ElementCompositionPreview.GetElementVisual(CalendarPane);
        var compositor = calVisual.Compositor;

        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1f),
            new Vector2(0.3f, 1f));

        var slideAnim = compositor.CreateVector3KeyFrameAnimation();
        slideAnim.Duration = TimeSpan.FromMilliseconds(200);
        slideAnim.InsertKeyFrame(0f, new Vector3(_slideFromRight ? 36f : -36f, 0f, 0f));
        slideAnim.InsertKeyFrame(1f, Vector3.Zero, ease);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.Duration = TimeSpan.FromMilliseconds(160);
        fadeAnim.InsertKeyFrame(0f, 0f);
        fadeAnim.InsertKeyFrame(1f, 1f, ease);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => onCompleted?.Invoke());

        calVisual.StartAnimation("Translation", slideAnim);
        calVisual.StartAnimation("Opacity", fadeAnim);
        batch.End();
    }

    private void ConfigureWindow(IntPtr ownerHwnd)
    {
        _appWindow.Title = "日历";
        _appWindow.IsShownInSwitchers = false;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            // 允许最大化：标题栏上的按钮和 Win+↑ 都走这一条。
            presenter.IsMaximizable = true;
            // 允许最小化：最小化时临时借一个任务栏位置。
            presenter.IsMinimizable = true;
        }

        var style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style &= ~(NativeMethods.WS_THICKFRAME | NativeMethods.WS_DLGFRAME
            | NativeMethods.WS_CAPTION | NativeMethods.WS_BORDER);
        // 无边框窗口也要 WS_MAXIMIZEBOX，否则系统的 Win+↑ 根本不会给这个窗口发 SC_MAXIMIZE。
        style |= NativeMethods.WS_MAXIMIZEBOX | NativeMethods.WS_MINIMIZEBOX;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));
        InstallMaximizeHook();

        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        // 不把日历设成待办窗口的“拥有窗口”：被拥有的窗口在 Windows 里永远浮在拥有者之上，
        // 那样任何 z 序调整都无效，点待办窗口时日历也会一直压在上面。

        var round = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var noBorder = NativeMethods.DWMWA_COLOR_NONE;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));

        ExtendsContentIntoTitleBar = false;
        ApplyWindowMaterial();
    }

    private bool _manualMaximized;
    private NativeMethods.RECT _restoreRect;
    private NativeMethods.SUBCLASSPROC? _maximizeProc;

    /// <summary>
    /// 接管最大化：无边框窗口交给系统 Maximize 会铺满整个屏幕（连任务栏一起盖住），
    /// 所以自己按「工作区」摆放。Win+↑ / Win+↓ 走 SC_MAXIMIZE / SC_RESTORE，同样落到这里。
    /// </summary>
    private void InstallMaximizeHook()
    {
        _maximizeProc = MaximizeWndProc;
        NativeMethods.SetWindowSubclass(_hwnd, _maximizeProc, (UIntPtr)1, IntPtr.Zero);
    }

    private IntPtr MaximizeWndProc(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (msg == NativeMethods.WM_SYSCOMMAND)
        {
            var command = (int)(wParam.ToInt64() & 0xFFF0);
            if (command == NativeMethods.SC_MAXIMIZE)
            {
                MaximizeToWorkArea();
                return IntPtr.Zero;
            }

            if (command == NativeMethods.SC_RESTORE && _manualMaximized && !NativeMethods.IsIconic(hWnd))
            {
                // 只有「从我们自己最大化」的还原才拦；从任务栏点回来的还原交给系统默认处理。
                RestoreFromMaximize();
                return IntPtr.Zero;
            }

            if (command == NativeMethods.SC_MINIMIZE)
            {
                MinimizeCalendar();
                return IntPtr.Zero;
            }
        }

        // 还原时不光要退出最小化，还要把任务栏位置还掉。AppWindow.Changed 对这种窗口
        // 不会报 presenter 变化（只在尺寸变化时来一次），所以直接听 WM_SIZE。
        if (msg == NativeMethods.WM_SIZE)
        {
            var minimized = wParam.ToInt64() == NativeMethods.SIZE_MINIMIZED;
            if (_taskbarPresence != minimized)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_forceClosing && NativeMethods.IsIconic(_hwnd) == minimized && NativeMethods.IsWindowVisible(_hwnd))
                    {
                        SetTaskbarPresence(minimized);
                    }
                });
            }
        }

        return NativeMethods.DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private void ToggleMaximize()
    {
        if (_manualMaximized)
        {
            RestoreFromMaximize();
        }
        else
        {
            MaximizeToWorkArea();
        }
    }

    /// <summary>
    /// 最小化：日历平时是工具窗（不在任务栏也不在 Alt+Tab 里），最小化前先借一个任务栏位置，
    /// 否则点下去就再也找不回来了。还原时再把位置还掉。
    /// </summary>
    private void MinimizeCalendar()
    {
        if (_settings.Current.CalendarTrayEnabled)
        {
            _collapseRequested();
            return;
        }

        if (_appWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        RestoreFromMaximize();
        SetTaskbarPresence(true);
        presenter.Minimize();
    }

    /// <summary>工具窗默认不进任务栏；只在最小化期间显示。</summary>
    private void SetTaskbarPresence(bool desired)
    {
        if (_taskbarPresence == desired || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _taskbarPresence = desired;
        _appWindow.IsShownInSwitchers = desired;

        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        if (desired)
        {
            exStyle &= ~NativeMethods.WS_EX_TOOLWINDOW;
            exStyle |= NativeMethods.WS_EX_APPWINDOW;
        }
        else
        {
            exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
            exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        }

        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        if (!desired)
        {
            TaskbarTab.Remove(_hwnd);
            return;
        }

        if (NativeMethods.IsIconic(_hwnd))
        {
            TaskbarTab.PromoteMinimizedWindow(_hwnd);
            return;
        }

        // 仅在进入最小化之前刷新窗口可见性，让任务栏识别新的窗口样式。
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
    }

    private bool _taskbarPresence;

    private void MaximizeToWorkArea()
    {
        if (_manualMaximized || _hwnd == IntPtr.Zero ||
            !NativeMethods.GetWindowRect(_hwnd, out var current))
        {
            return;
        }

        _restoreRect = current;
        var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        _manualMaximized = true;
        NativeMethods.SetWindowPos(
            _hwnd, IntPtr.Zero, area.X, area.Y, area.Width, area.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        CalendarPane.SetMaximizedVisual(true);
    }

    private void RestoreFromMaximize()
    {
        if (!_manualMaximized)
        {
            return;
        }

        _manualMaximized = false;
        NativeMethods.SetWindowPos(
            _hwnd, IntPtr.Zero, _restoreRect.Left, _restoreRect.Top,
            _restoreRect.Right - _restoreRect.Left, _restoreRect.Bottom - _restoreRect.Top,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        CalendarPane.SetMaximizedVisual(false);
    }

    private void ApplyWindowMaterial()
    {
        var dark = Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var darkFlag = dark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

        if (_acrylic is null)
        {
            _backdropConfig = new SystemBackdropConfiguration
            {
                IsInputActive = true,
                Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light,
            };
            _acrylic = WindowAcrylic.Apply(
                this, Appearance.TintForOpacity(_settings.Current.WindowOpacity), dark, _backdropConfig,
                (Appearance.TintMode)Math.Clamp(_settings.Current.WindowTintMode, 0, Appearance.TintCount - 1), _settings.Current.CustomTintColor);
            return;
        }

        WindowAcrylic.ApplyTint(_acrylic, Appearance.TintForOpacity(_settings.Current.WindowOpacity), dark,
            (Appearance.TintMode)Math.Clamp(_settings.Current.WindowTintMode, 0, Appearance.TintCount - 1), _settings.Current.CustomTintColor);
        if (_backdropConfig is not null)
        {
            _backdropConfig.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        }
    }

    /// <summary>
    /// 淡出：把整窗内容层（含卡片底色）的不透明度降下来，
    /// 让窗口后面的东西透出来；毛玻璃底色同步变薄。
    /// </summary>
    private void ApplyFadeOpacity(double value)
    {
        Root.Opacity = value;
        var dark = Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var baseOpacity = _settings.Current.WindowOpacity;
        // 淡到 0.25 时把底色也压薄，透出窗口后面的内容。
        var faded = baseOpacity * Math.Clamp(value, 0.15, 1.0);
        if (_acrylic is not null)
        {
            WindowAcrylic.ApplyTint(_acrylic, Appearance.TintForOpacity(faded), dark,
                (Appearance.TintMode)Math.Clamp(_settings.Current.WindowTintMode, 0, Appearance.TintCount - 1),
                _settings.Current.CustomTintColor);
        }
    }

    /// <summary>记住日历窗口位置，下次打开回到原处。</summary>
    public void SaveCalendarPosition()
    {
        // 最大化时的坐标是整屏工作区，记下来会让下次一开窗就铺满。
        if (_manualMaximized || _hwnd == IntPtr.Zero || NativeMethods.IsIconic(_hwnd) ||
            !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        _settings.Current.CalendarX = rect.Left;
        _settings.Current.CalendarY = rect.Top;
        _settings.Save();
    }

    /// <summary>
    /// 判断坐标是否落在虚拟桌面范围内。这里用 GetSystemMetrics 而不是 DisplayArea.FindAll：
    /// 后者在当前非打包环境下枚举会抛 InvalidCastException，导致打开日历直接闪退。
    /// </summary>
    private static bool IsPointOnAnyDisplay(int x, int y)
    {
        var left = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var top = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        var height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

        return x >= left && x < left + width && y >= top && y < top + height;
    }

    public void SaveCalendarSize()
    {
        // 最大化尺寸不写进设置，否则还原后再开窗就是满屏。
        if (_manualMaximized || _hwnd == IntPtr.Zero || NativeMethods.IsIconic(_hwnd) ||
            !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        var scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
        var width = (int)Math.Round((rect.Right - rect.Left) / scale);
        var height = (int)Math.Round((rect.Bottom - rect.Top) / scale);
        var minLogicalW = CalendarPane.IsRightPanelCollapsed ? MinCollapsedLogicalWidth : MinLogicalWidth;
        if (width >= minLogicalW && height >= MinLogicalHeight)
        {
            var fullWidth = CalendarPane.IsRightPanelCollapsed
                ? width + (int)Math.Round(CalendarPane.CurrentDrawerWidthLogical)
                : width;
            _settings.Current.CalendarWidth = Math.Max(MinLogicalWidth, fullWidth);
            _settings.Current.CalendarHeight = height;
        }

        if (!_drawerStateSaved)
        {
            _settings.Current.CalendarDetailsCollapsed = CalendarPane.IsRightPanelCollapsed;
        }

        _settings.Save();
    }

    private bool _drawerStateRestored;
    private bool _drawerStateSaved;

    private void OnDrawerCollapsedChanged(object? sender, bool collapsed)
    {
        if (!_drawerStateRestored)
        {
            _settings.Current.CalendarDetailsCollapsed = collapsed;
            _settings.Save();
            _drawerStateSaved = true;
        }

        if (_hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        var scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
        var drawerPx = (int)Math.Round(CalendarPane.CurrentDrawerWidthLogical * scale);
        var height = rect.Bottom - rect.Top;
        var currentW = rect.Right - rect.Left;

        // 抽屉在窗口左侧：保持左缘和上缘不动，只向右伸缩宽度，窗口绝不整体平移。
        var minW = (int)Math.Round((collapsed ? MinCollapsedLogicalWidth : MinLogicalWidth) * scale);
        var targetW = collapsed
            ? Math.Max(minW, currentW - drawerPx)
            : Math.Max(minW, currentW + drawerPx);

        ResizeForDrawer(rect.Left, rect.Top, targetW, height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>
    /// 抽屉开合的统一收口：左右两侧走完全相同的路径。
    /// 曾经给左缘移动单独加过 SWP_NOCOPYBITS，那会强制整窗重绘，正是左侧闪的来源。
    /// </summary>
    private void ResizeForDrawer(int left, int top, int width, int height, uint flags)
    {
        var moved = NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, left, top, width, height, flags);
        TraceDrawerWindowRect($"resize-return moved={moved}");

        // 用改完之后的客户区宽度作为「布局已到位」的目标值。
        var scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
        var clientWidth = NativeMethods.GetClientRect(_hwnd, out var client)
            ? (client.Right - client.Left) / scale
            : width / scale;
        CalendarPane.AwaitDrawerResize(clientWidth);
        SaveCalendarSize();
    }

    private void TraceDrawerWindowRect(string stage)
    {
        if (NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            CalendarPane.TraceDrawerToggle($"{stage} rect={rect.Left},{rect.Top},{rect.Right - rect.Left}x{rect.Bottom - rect.Top}");
        }
    }

    private void HeaderDragPressed(object? sender, PointerRoutedEventArgs e)
    {
        // 最大化时不给拖也不给拉边：先还原再操作，免得把窗口拖成半截。
        if (_manualMaximized)
        {
            return;
        }

        if (Helpers.WindowDragHelper.TryBeginTouchDrag(_hwnd, Root, Root, e))
        {
            return;
        }

        if (!Helpers.WindowDragHelper.IsPrimaryPointerPressed(Root, e) ||
            !Helpers.WindowDragHelper.TryGetScreenPoint(_hwnd, Root, e, out _dragStartCursor) ||
            !NativeMethods.GetWindowRect(_hwnd, out _dragStartRect))
        {
            return;
        }

        // 标题栏压在最上面的 8px 上：按下点落在缩放边缘时要去缩放，不能开始拖窗口。
        // 这一步在根节点之前触发并会捕获指针，不在这里分流的话顶边和上面两个角永远拖不动。
        var hit = EdgeHit(e.GetCurrentPoint(Root).Position);
        if (hit != 0)
        {
            _resizeHit = hit;
            _resizeStartCursor = _dragStartCursor;
            _resizeStartRect = _dragStartRect;
            Root.CapturePointer(e.Pointer);
            UpdateResizeCursor(e.GetCurrentPoint(Root).Position);
            e.Handled = true;
            return;
        }

        _dragging = Root.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void HeaderDragMoved(object? sender, PointerRoutedEventArgs e)
    {
        var width = _dragStartRect.Right - _dragStartRect.Left;
        var height = _dragStartRect.Bottom - _dragStartRect.Top;

        // 触屏拖动也走同一套边缘吸附逻辑。
        if (Helpers.WindowDragHelper.TryMoveTouchDrag(_hwnd, Root, e, (tx, ty) =>
            {
                var (sx, sy) = WindowSnap.SnapDragged(
                    _hwnd, tx, ty, width, height, IntPtr.Zero, allowOffscreen: true);
                NativeMethods.SetWindowPos(
                    _hwnd, IntPtr.Zero, sx, sy, width, height,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }))
        {
            return;
        }

        if (!_dragging || !Helpers.WindowDragHelper.TryGetScreenPoint(_hwnd, Root, e, out var cursor))
        {
            return;
        }

        var candidateX = _dragStartRect.Left + cursor.X - _dragStartCursor.X;
        var candidateY = _dragStartRect.Top + cursor.Y - _dragStartCursor.Y;

        // 窗口之间互不捆绑：拖动只保留屏幕边缘吸附，不吸附主窗口。
        // 允许把日历拖到屏幕外（多屏或临时遮挡时有用），只保留屏幕边缘吸附。
        var (x, y) = WindowSnap.SnapDragged(
            _hwnd, candidateX, candidateY, width, height, IntPtr.Zero, allowOffscreen: true);
        NativeMethods.SetWindowPos(
            _hwnd, IntPtr.Zero, x, y, width, height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        e.Handled = true;
    }

    private void HeaderDragReleased(object? sender, PointerRoutedEventArgs e)
    {
        if (Helpers.WindowDragHelper.TryEndTouchDrag(_hwnd, e))
        {
            SaveCalendarPosition();
            return;
        }

        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        Root.ReleasePointerCapture(e.Pointer);
        SaveCalendarPosition();
        e.Handled = true;
    }

    private void HeaderDragCaptureLost(object? sender, PointerRoutedEventArgs e)
    {
        Helpers.WindowDragHelper.CancelTouchDrag(_hwnd);
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
    }

    private void Root_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        CancelCalendarAutoHideFade();
        AnimateCalendarOpacity(1);
        UpdateResizeCursor(e.GetCurrentPoint(Root).Position);
        DockPointerEntered?.Invoke(this, EventArgs.Empty);
    }

    private void Root_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_resizeHit == 0)
        {
            Root.SetCursor(null);
        }

        if (!_settings.Current.AutoHide)
        {
            CancelCalendarAutoHideFade();
            AnimateCalendarOpacity(1);
        }
        else
        {
            var delay = Math.Clamp(_settings.Current.AutoHideDelaySeconds, 0, 600);
            if (delay == 0)
            {
                AnimateCalendarOpacity(0.25);
            }
            else
            {
                ScheduleCalendarAutoHideFade(TimeSpan.FromSeconds(delay));
            }
        }

        DockPointerExited?.Invoke(this, EventArgs.Empty);
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _calendarAutoHideTimer;

    private void ScheduleCalendarAutoHideFade(TimeSpan delay)
    {
        CancelCalendarAutoHideFade();
        _calendarAutoHideTimer = DispatcherQueue.CreateTimer();
        _calendarAutoHideTimer.Interval = delay;
        _calendarAutoHideTimer.IsRepeating = false;
        _calendarAutoHideTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            _calendarAutoHideTimer = null;
            // 鼠标回到窗口时 PointerEntered 会取消这个计时器，能走到这里说明已经离开满 N 秒。
            if (_settings.Current.AutoHide)
            {
                AnimateCalendarOpacity(0.25);
            }
        };
        _calendarAutoHideTimer.Start();
    }

    private void CancelCalendarAutoHideFade()
    {
        if (_calendarAutoHideTimer is null)
        {
            return;
        }

        _calendarAutoHideTimer.Stop();
        _calendarAutoHideTimer = null;
    }

    private void AnimateCalendarOpacity(double target)
    {
        var alreadyInside = _calendarFadeTarget is not null
            ? Math.Abs(_calendarFadeTarget.Value - target) < 0.01
            : Math.Abs(Root.Opacity - target) < 0.01;
        if (alreadyInside)
        {
            return;
        }

        _calendarFadeTarget = target;
        _calendarFadeStartOpacity = Root.Opacity;
        _calendarFadeStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        // 整窗淡出：XAML 层 + 毛玻璃底色一起变透明，才能看到窗口后面的东西。
        _calendarFadeTimer ??= DispatcherQueue.CreateTimer();
        _calendarFadeTimer.Interval = TimeSpan.FromMilliseconds(16);
        _calendarFadeTimer.IsRepeating = true;
        _calendarFadeTimer.Tick -= CalendarFadeTimer_Tick;
        _calendarFadeTimer.Tick += CalendarFadeTimer_Tick;
        _calendarFadeTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _calendarFadeTimer;
    private double? _calendarFadeTarget;
    private double _calendarFadeStartOpacity;
    private long _calendarFadeStartTicks;
    private const int FadeDurationMs = 200;

    private void CalendarFadeTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (_calendarFadeTarget is not { } target)
            {
                sender.Stop();
                return;
            }

            var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _calendarFadeStartTicks) * 1000.0
                / System.Diagnostics.Stopwatch.Frequency;
            var t = Math.Clamp(elapsedMs / FadeDurationMs, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 3);
            var value = _calendarFadeStartOpacity + (target - _calendarFadeStartOpacity) * eased;
            ApplyFadeOpacity(value);

            if (t >= 1.0)
            {
                sender.Stop();
                ApplyFadeOpacity(target);
                if (Math.Abs(target - 1.0) < 0.01)
                {
                    // 恢复常显时毛玻璃回到设置里的正常透明度。
                    ApplyWindowMaterial();
                }
            }
        }
        catch (Exception ex)
        {
            sender.Stop();
            App.LogException(ex);
        }
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        DockPointerPressed?.Invoke(this, EventArgs.Empty);
        if (!e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var local = e.GetCurrentPoint(Root).Position;
        var hit = EdgeHit(local);
        if (hit == 0)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out _resizeStartCursor) ||
            !NativeMethods.GetWindowRect(_hwnd, out _resizeStartRect))
        {
            return;
        }

        _resizeHit = hit;
        Root.CapturePointer(e.Pointer);
        UpdateResizeCursor(local);
        e.Handled = true;
    }

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var local = e.GetCurrentPoint(Root).Position;
        if (_dragging)
        {
            HeaderDragMoved(sender, e);
            return;
        }

        if (_resizeHit == 0)
        {
            UpdateResizeCursor(local);
            return;
        }

        if (NativeMethods.GetCursorPos(out var cursor))
        {
            var scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
            var minLogicalW = CalendarPane.IsRightPanelCollapsed ? MinCollapsedLogicalWidth : MinLogicalWidth;
            var minWidth = (int)Math.Round(minLogicalW * scale);
            var minHeight = (int)Math.Round(MinLogicalHeight * scale);
            var dx = cursor.X - _resizeStartCursor.X;
            var dy = cursor.Y - _resizeStartCursor.Y;

            var left = _resizeStartRect.Left;
            var top = _resizeStartRect.Top;
            var right = _resizeStartRect.Right;
            var bottom = _resizeStartRect.Bottom;

            if (_resizeHit is NativeMethods.HTLEFT or NativeMethods.HTTOPLEFT or NativeMethods.HTBOTTOMLEFT)
            {
                left = Math.Min(_resizeStartRect.Left + dx, _resizeStartRect.Right - minWidth);
            }

            if (_resizeHit is NativeMethods.HTRIGHT or NativeMethods.HTTOPRIGHT or NativeMethods.HTBOTTOMRIGHT)
            {
                right = Math.Max(_resizeStartRect.Right + dx, _resizeStartRect.Left + minWidth);
            }

            if (_resizeHit is NativeMethods.HTTOP or NativeMethods.HTTOPLEFT or NativeMethods.HTTOPRIGHT)
            {
                top = Math.Min(_resizeStartRect.Top + dy, _resizeStartRect.Bottom - minHeight);
            }

            if (_resizeHit is NativeMethods.HTBOTTOM or NativeMethods.HTBOTTOMLEFT or NativeMethods.HTBOTTOMRIGHT)
            {
                bottom = Math.Max(_resizeStartRect.Bottom + dy, _resizeStartRect.Top + minHeight);
            }

            NativeMethods.SetWindowPos(
                _hwnd, IntPtr.Zero, left, top, right - left, bottom - top,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }

        e.Handled = true;
    }

    private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging)
        {
            HeaderDragReleased(sender, e);
            return;
        }

        if (_resizeHit == 0)
        {
            return;
        }

        _resizeHit = 0;
        Root.ReleasePointerCapture(e.Pointer);
        SaveCalendarSize();
        UpdateResizeCursor(e.GetCurrentPoint(Root).Position);
        e.Handled = true;
    }

    private void Root_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        if (_resizeHit == 0)
        {
            return;
        }

        _resizeHit = 0;
        SaveCalendarSize();
        Root.SetCursor(null);
    }

    private int EdgeHit(Windows.Foundation.Point point)
    {
        const double edge = 8;
        var left = point.X < edge;
        var right = point.X > Root.ActualWidth - edge;
        var top = point.Y < edge;
        var bottom = point.Y > Root.ActualHeight - edge;

        return (left, right, top, bottom) switch
        {
            (true, _, true, _) => NativeMethods.HTTOPLEFT,
            (_, true, true, _) => NativeMethods.HTTOPRIGHT,
            (true, _, _, true) => NativeMethods.HTBOTTOMLEFT,
            (_, true, _, true) => NativeMethods.HTBOTTOMRIGHT,
            (true, _, _, _) => NativeMethods.HTLEFT,
            (_, true, _, _) => NativeMethods.HTRIGHT,
            (_, _, true, _) => NativeMethods.HTTOP,
            (_, _, _, true) => NativeMethods.HTBOTTOM,
            _ => 0,
        };
    }

    private void UpdateResizeCursor(Windows.Foundation.Point point)
    {
        var hit = _resizeHit != 0 ? _resizeHit : EdgeHit(point);
        Root.SetCursor(hit switch
        {
            NativeMethods.HTLEFT or NativeMethods.HTRIGHT => Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast,
            NativeMethods.HTTOP or NativeMethods.HTBOTTOM => Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth,
            NativeMethods.HTTOPLEFT or NativeMethods.HTBOTTOMRIGHT => Microsoft.UI.Input.InputSystemCursorShape.SizeNorthwestSoutheast,
            NativeMethods.HTTOPRIGHT or NativeMethods.HTBOTTOMLEFT => Microsoft.UI.Input.InputSystemCursorShape.SizeNortheastSouthwest,
            _ => null,
        });
    }
}



