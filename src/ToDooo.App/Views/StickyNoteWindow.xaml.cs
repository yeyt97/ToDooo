using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ToDooo.Helpers;
using ToDooo.Interop;
using ToDooo.Models;
using ToDooo.Services;
using Windows.Graphics;
using Windows.UI;
using WinRT;

namespace ToDooo.Views;

/// <summary>
/// 独立悬浮纯文本便签窗：无边框 WinUI 3 圆角毛玻璃窗体，6 色明暗双套色板，
/// 支持置顶、自由拖拽缩放、独立毛玻璃透明度、300ms 防抖自动落盘。
/// </summary>
public sealed partial class StickyNoteWindow : Window
{
    private readonly StickyNote _note;
    private readonly StickyNoteStore _store;
    private readonly SettingsService _settings;
    private readonly Action<StickyNote> _onCreateNew;
    private readonly Action _onOpenManager;
    private readonly Action<string, string> _onConvertToTodo;
    private readonly Action<StickyNote> _onDelete;
    private readonly Action<string> _onClosed;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private DesktopAcrylicController? _acrylic;
    private SystemBackdropConfiguration? _backdropConfig;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _saveTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _statusTimer;

    // 鼠标移开自动变淡：延迟计时器管「离开多久才淡」，_fadeTimer 管淡入淡出的补间。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _leaveFadeTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _fadeTimer;
    private double? _fadeTarget;
    private double _fadeStartOpacity;
    private long _fadeStartTicks;

    /// <summary>当前的淡化比例（1 = 常显，0.25 = 淡出），毛玻璃浓淡跟着它一起算。</summary>
    private double _fadeScale = 1.0;

    private const double FadedOpacity = 0.25;
    private const int FadeDurationMs = 200;
    private bool _dirty;
    private bool _closing;
    private bool _taskbarPresence;
    private readonly NativeMethods.SUBCLASSPROC _minimizeProc;

    private bool _dragging;
    private NativeMethods.POINT _dragStartCursor;
    private NativeMethods.RECT _dragStartRect;

    private bool _isTopDocked;
    private bool _isCollapsed;
    private int _dockedWorkTop;
    private int _leaveTicks;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dockPollTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _slideTimer;
    private int _slideStartY;
    private int _slideTargetY;
    private long _slideStartTicks;
    private const double SlideDurationMs = 180.0;
    private readonly SolidColorBrush _editorTextBrush = new();

    public string NoteId => _note.Id;

    public StickyNoteWindow(
        StickyNote note,
        StickyNoteStore store,
        SettingsService settings,
        Action<StickyNote> onCreateNew,
        Action onOpenManager,
        Action<string, string> onConvertToTodo,
        Action<StickyNote> onDelete,
        Action<string> onClosed)
    {
        _note = note;
        _store = store;
        _settings = settings;
        _onCreateNew = onCreateNew;
        _onOpenManager = onOpenManager;
        _onConvertToTodo = onConvertToTodo;
        _onDelete = onDelete;
        _onClosed = onClosed;

        InitializeComponent();
        Root.RequestedTheme = Appearance.ToElementTheme((ThemeMode)settings.Current.ThemeMode);
        // 便签正文及其编辑状态使用独立画刷，不改变应用的共享文字色。
        Root.Resources["TextControlForeground"] = _editorTextBrush;
        Root.Resources["TextControlForegroundFocused"] = _editorTextBrush;
        Root.Resources["TextControlForegroundPointerOver"] = _editorTextBrush;
        ThemePalette.ApplyTextControlPalette(Root.Resources);
        EditorBox.Foreground = _editorTextBrush;

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));

        ConfigureWindow();
        _minimizeProc = MinimizeWndProc;
        NativeMethods.SetWindowSubclass(_hwnd, _minimizeProc, (UIntPtr)1, IntPtr.Zero);
        BuildColorSwatches();
        ApplyVisualTheme();

        EditorBox.FontSize = Math.Clamp(_note.FontSize, 11.0, 22.0);
        EditorBox.Text = _note.Content ?? string.Empty;
        UpdateWordCount();
        UpdateTaskbarMenu();
        SetTaskbarPresence(_note.ShowInTaskbar);

        // 顶栏图标不随窗口失焦变淡：便签常年挂在桌面上，一失焦就灰一片反而更花。
        HeaderBar.Opacity = 1.0;

        // 移开变淡跟待办/日历共用设置页里的那一个开关和延迟秒数。
        Root.PointerEntered += Root_PointerEntered;
        Root.PointerExited += Root_PointerExited;

        _appWindow.Changed += AppWindow_Changed;
        Closed += StickyNoteWindow_Closed;
    }

    public void RefreshTheme()
    {
        Root.RequestedTheme = Appearance.ToElementTheme((ThemeMode)_settings.Current.ThemeMode);
        ApplyVisualTheme();
        if (!_settings.Current.StickyAutoDockTop && _isTopDocked)
        {
            ExitTopDock(restorePosition: true);
        }
    }

    public void RefreshPinState()
    {
        if (!_isTopDocked && _appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = _note.Pinned;
        }

        ApplyVisualTheme();
        CancelHidingIfPinned();
    }

    /// <summary>钉住的便签不参与自动隐藏：撤销待发的淡化，并立刻恢复常显。</summary>
    private void CancelHidingIfPinned()
    {
        if (!_note.Pinned)
        {
            return;
        }

        CancelLeaveFade();
        AnimateNoteOpacity(1.0);
    }

    /// <summary>设置页改了「鼠标移开时变淡」后立即生效：关掉就把已经淡下去的便签拉回常显。</summary>
    public void RefreshAutoHideState()
    {
        if (_settings.Current.AutoHide)
        {
            return;
        }

        CancelLeaveFade();
        AnimateNoteOpacity(1.0);
    }

    public void FocusEditor()
    {
        RestoreIfMinimized();
        Activate();
        EditorBox.Focus(FocusState.Programmatic);
        EditorBox.SelectionStart = EditorBox.Text.Length;
    }

    /// <summary>在不抢占当前窗口/浮层焦点的前提下，将便签提到最前（若已贴边收起则一并展开）。</summary>
    public void BringToFrontNoActivate()
    {
        RestoreIfMinimized();
        if (_isTopDocked && _isCollapsed)
        {
            _isCollapsed = false;
            _leaveTicks = 0;
            AnimateWindowTop(_dockedWorkTop);
        }

        NativeMethods.SetWindowPos(
            _hwnd,
            new IntPtr(0), // HWND_TOP
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private void ConfigureWindow()
    {
        _appWindow.Title = "便签";
        _appWindow.IsShownInSwitchers = false;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
            presenter.IsAlwaysOnTop = _note.Pinned;
        }

        // 无系统标题栏也需要最小化样式，快捷键才能走标准窗口命令。
        var style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE,
            new IntPtr(style | NativeMethods.WS_MINIMIZEBOX));
        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE,
            new IntPtr((exStyle & ~NativeMethods.WS_EX_APPWINDOW) | NativeMethods.WS_EX_TOOLWINDOW));

        var scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
        var w = Math.Max(240, (int)Math.Round(_note.Width * scale));
        var h = Math.Max(220, (int)Math.Round(_note.Height * scale));

        if (_note.X is int x && _note.Y is int y)
        {
            // 按保存位置定位最近可用显示器：屏幕拔掉或分辨率/DPI 变化时自动夹取回可见工作区。
            var work = DisplayArea.GetFromPoint(
                new PointInt32(x + w / 2, y + h / 2),
                DisplayAreaFallback.Nearest).WorkArea;
            w = Math.Min(w, work.Width);
            h = Math.Min(h, work.Height);
            _appWindow.Resize(new SizeInt32(w, h));

            var clampedX = Math.Clamp(x, work.X, work.X + Math.Max(0, work.Width - w));
            var clampedY = Math.Clamp(y, work.Y, work.Y + Math.Max(0, work.Height - h));
            _appWindow.Move(new PointInt32(clampedX, clampedY));
        }
        else
        {
            var work = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            w = Math.Min(w, work.Width);
            h = Math.Min(h, work.Height);
            _appWindow.Resize(new SizeInt32(w, h));

            var cx = work.X + Math.Max(40, (work.Width - w) / 2);
            var cy = work.Y + Math.Max(40, (work.Height - h) / 3);
            _appWindow.Move(new PointInt32(cx, cy));
        }

        var preference = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
    }

    private void RestoreIfMinimized()
    {
        if (NativeMethods.IsIconic(_hwnd))
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }
    }

    private IntPtr MinimizeWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data)
    {
        if (msg == NativeMethods.WM_SYSCOMMAND &&
            (wParam.ToInt64() & 0xFFF0) == NativeMethods.SC_MINIMIZE && !_closing)
        {
            SetTaskbarPresence(true);
        }
        else if (msg == NativeMethods.WM_WINDOWPOSCHANGING)
        {
            TaskbarTab.RedirectIconicPosition(hwnd, lParam);
        }
        else if (msg == NativeMethods.WM_SIZE)
        {
            var minimized = wParam.ToInt64() == NativeMethods.SIZE_MINIMIZED;
            if (minimized)
            {
                _slideTimer?.Stop();
                _leaveTicks = 0;
            }

            if (_taskbarPresence != (_note.ShowInTaskbar || minimized))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closing && NativeMethods.IsWindowVisible(_hwnd))
                    {
                        SetTaskbarPresence(_note.ShowInTaskbar || NativeMethods.IsIconic(_hwnd));
                    }
                });
            }
        }
        else if (msg == NativeMethods.WM_NCDESTROY)
        {
            NativeMethods.RemoveWindowSubclass(hwnd, _minimizeProc, id);
        }

        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private void SetTaskbarPresence(bool desired)
    {
        if (desired)
        {
            UpdateWindowTitleFromContent();
        }

        if (_taskbarPresence == desired)
        {
            return;
        }

        _taskbarPresence = desired;
        _appWindow.IsShownInSwitchers = desired;
        var style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        style = desired
            ? (style & ~NativeMethods.WS_EX_TOOLWINDOW) | NativeMethods.WS_EX_APPWINDOW
            : (style & ~NativeMethods.WS_EX_APPWINDOW) | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(style));

        if (!NativeMethods.IsWindowVisible(_hwnd))
        {
            // 构造期间只配置窗口样式，等调用方正常显示便签。
            return;
        }

        if (!desired)
        {
            // 已还原的窗口不能再 hide/show，否则会丢掉任务栏点击给的前台激活。
            TaskbarTab.Remove(_hwnd);
        }
        else if (NativeMethods.IsIconic(_hwnd))
        {
            TaskbarTab.PromoteMinimizedWindow(_hwnd);
        }
        else
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }
    }

    private void UpdateWindowTitleFromContent()
    {
        const int maxChars = 16;
        var text = EditorBox.Text ?? _note.Content ?? string.Empty;
        string? firstLine = null;
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length > 0)
            {
                firstLine = trimmed;
                break;
            }
        }

        if (string.IsNullOrEmpty(firstLine))
        {
            _appWindow.Title = "便签";
            return;
        }

        _appWindow.Title = firstLine.Length > maxChars
            ? $"{firstLine[..maxChars]}…"
            : firstLine;
    }

    private void BuildColorSwatches()
    {
        ColorSwatchPanel.Children.Clear();
        foreach (var theme in StickyColorTheme.All)
        {
            var isSelected = string.Equals(theme.Key, _note.Color, StringComparison.OrdinalIgnoreCase);
            var dot = new Grid { Width = 22, Height = 22 };
            dot.Children.Add(new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(theme.Swatch),
                BorderBrush = isSelected
                    ? new SolidColorBrush(Colors.White)
                    : new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
            });

            if (isSelected)
            {
                dot.Children.Add(new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            var btn = new Button
            {
                Width = 26,
                Height = 26,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(13),
                Content = dot,
            };
            ToolTipService.SetToolTip(btn, theme.Name);
            btn.Click += (_, _) =>
            {
                _note.Color = theme.Key;
                _store.SaveMeta();
                BuildColorSwatches();
                ApplyVisualTheme();
                ColorButton.Flyout?.Hide();
            };
            ColorSwatchPanel.Children.Add(btn);
        }
    }

    private void ApplyAcrylicTint(double scale)
    {
        if (_acrylic is null)
        {
            return;
        }

        var dark = Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var tintOpacity = (float)Math.Clamp(_settings.Current.StickyOpacity, 0.1, 1.0);
        // 深色下留一点底，不然淡出时字会和桌面糊成一片。
        var effectiveTint = (dark ? Math.Max(tintOpacity, 0.24f) : tintOpacity)
            * (float)Math.Clamp(scale, 0.15, 1.0);

        _acrylic.TintOpacity = Math.Max(effectiveTint, dark ? 0.05f : 0.04f);
        _acrylic.LuminosityOpacity = Math.Clamp(
            (dark ? 0.08f : 0.16f) + effectiveTint * 0.85f,
            dark ? 0.15f : 0.25f,
            0.96f);
    }

    private void Root_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        CancelLeaveFade();
        AnimateNoteOpacity(1.0);
    }

    private void Root_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 拖拽中指针会临时离开窗口，收起/关闭时也不该再变淡；钉住的便签同样不淡。
        if (!_settings.Current.AutoHide || _note.Pinned || _dragging || _isCollapsed || _closing)
        {
            return;
        }

        var delay = Math.Clamp(_settings.Current.AutoHideDelaySeconds, 0, 600);
        if (delay == 0)
        {
            AnimateNoteOpacity(FadedOpacity);
            return;
        }

        ScheduleLeaveFade(TimeSpan.FromSeconds(delay));
    }

    private void ScheduleLeaveFade(TimeSpan delay)
    {
        CancelLeaveFade();
        _leaveFadeTimer = DispatcherQueue.CreateTimer();
        _leaveFadeTimer.Interval = delay;
        _leaveFadeTimer.IsRepeating = false;
        _leaveFadeTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            _leaveFadeTimer = null;
            // 鼠标回来时 Root_PointerEntered 会取消这个计时器，能走到这里说明确实离开满 N 秒。
            if (_settings.Current.AutoHide && !_note.Pinned && !_dragging && !_isCollapsed && !_closing)
            {
                AnimateNoteOpacity(FadedOpacity);
            }
        };
        _leaveFadeTimer.Start();
    }

    private void CancelLeaveFade()
    {
        if (_leaveFadeTimer is null)
        {
            return;
        }

        _leaveFadeTimer.Stop();
        _leaveFadeTimer = null;
    }

    private void AnimateNoteOpacity(double target)
    {
        var alreadyInside = _fadeTarget is { } current
            ? Math.Abs(current - target) < 0.01
            : Math.Abs(Root.Opacity - target) < 0.01;
        if (alreadyInside)
        {
            return;
        }

        _fadeTarget = target;
        _fadeStartOpacity = Root.Opacity;
        _fadeStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        // 便签的底色是毛玻璃，只改 XAML 层透明度会留下半透明的彩色块，所以两者一起补间。
        _fadeTimer ??= DispatcherQueue.CreateTimer();
        _fadeTimer.Interval = TimeSpan.FromMilliseconds(16);
        _fadeTimer.IsRepeating = true;
        _fadeTimer.Tick -= FadeTimer_Tick;
        _fadeTimer.Tick += FadeTimer_Tick;
        _fadeTimer.Start();
    }

    private void FadeTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_fadeTarget is not { } target)
        {
            sender.Stop();
            return;
        }

        var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _fadeStartTicks) * 1000.0
            / System.Diagnostics.Stopwatch.Frequency;
        var t = Math.Clamp(elapsedMs / FadeDurationMs, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - t, 3);
        ApplyNoteOpacity(_fadeStartOpacity + (target - _fadeStartOpacity) * eased);

        if (t >= 1.0)
        {
            sender.Stop();
            ApplyNoteOpacity(target);
        }
    }

    private void ApplyNoteOpacity(double value)
    {
        _fadeScale = Math.Clamp(value, 0.0, 1.0);
        Root.Opacity = _fadeScale;
        ApplyAcrylicTint(_fadeScale);
    }

    private void ApplyVisualTheme()
    {
        var dark = Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        _editorTextBrush.Color = dark
            ? Color.FromArgb(255, 0xD6, 0xD6, 0xD6)
            : ((SolidColorBrush)Application.Current.Resources["TextPrimaryBrush"]).Color;

        var palette = StickyColorTheme.Resolve(_note.Color);
        var surfaceColor = dark ? palette.DarkSurface : palette.LightSurface;

        if (_settings.Current.StickyAcrylicEnabled && DesktopAcrylicController.IsSupported())
        {
            var tint = Color.FromArgb(255, surfaceColor.R, surfaceColor.G, surfaceColor.B);

            if (_acrylic is null)
            {
                _backdropConfig = new SystemBackdropConfiguration
                {
                    IsInputActive = true,
                    Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light,
                };
                _acrylic = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
                _acrylic.AddSystemBackdropTarget(
                    ((object)this).As<Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop>());
                _acrylic.SetSystemBackdropConfiguration(_backdropConfig);
            }
            else if (_backdropConfig is not null)
            {
                _backdropConfig.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
            }

            _acrylic.TintColor = tint;
            _acrylic.FallbackColor = tint;
            ApplyAcrylicTint(_fadeScale);

            SurfaceBorder.Background = new SolidColorBrush(Colors.Transparent);
        }
        else
        {
            WindowAcrylic.DetachAndDispose(ref _acrylic, ref _backdropConfig);
            SurfaceBorder.Background = new SolidColorBrush(Color.FromArgb(255, surfaceColor.R, surfaceColor.G, surfaceColor.B));
        }

        ColorIndicatorDot.Background = new SolidColorBrush(palette.Swatch);

        PinIcon.Glyph = _note.Pinned ? "\uE840" : "\uE718";
        var pinBrush = _note.Pinned
            ? new SolidColorBrush(palette.Swatch)
            : (Brush)Application.Current.Resources["TextSecondaryBrush"];
        PinButton.Foreground = pinBrush;
        PinIcon.Foreground = pinBrush;
        ToolTipService.SetToolTip(PinButton, _note.Pinned ? "取消置顶" : "置顶");
    }

    private bool _editorComposing;

    private void EditorBox_TextCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args) =>
        _editorComposing = true;

    private void EditorBox_TextCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args) =>
        _editorComposing = false;

    private void EditorBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Tab && !_editorComposing &&
            !IsKeyDown(Windows.System.VirtualKey.Shift) && !IsKeyDown(Windows.System.VirtualKey.Control) &&
            !IsKeyDown(Windows.System.VirtualKey.Menu))
        {
            e.Handled = true;
            var start = EditorBox.SelectionStart;
            EditorBox.SelectedText = "\t";
            EditorBox.Select(start + 1, 0);
            return;
        }

        if (e.Key != Windows.System.VirtualKey.Enter || _editorComposing || EditorBox.SelectionLength != 0 ||
            IsKeyDown(Windows.System.VirtualKey.Shift) ||
            StickyNumberedList.Enter(EditorBox.Text, EditorBox.SelectionStart) is not { } edit)
        {
            return;
        }

        e.Handled = true;
        EditorBox.Select(edit.Start, edit.Length);
        EditorBox.SelectedText = edit.Replacement;
        EditorBox.Select(edit.Start + edit.Replacement.Length, 0);
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void EditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _note.Content = EditorBox.Text;
        _dirty = true;
        UpdateWordCount();

        _saveTimer ??= DispatcherQueue.CreateTimer();
        _saveTimer.Stop();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(300);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick -= SaveTimer_Tick;
        _saveTimer.Tick += SaveTimer_Tick;
        _saveTimer.Start();
    }

    private void SaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        FlushSave();
    }

    private void FlushSave()
    {
        if (!_dirty)
        {
            return;
        }

        _dirty = false;

        // 写盘成功才说「已保存」：之前是无条件报成功，磁盘满时会骗用户。
        var saved = _store.SaveContent(_note);
        if (!_closing)
        {
            ShowStatus(saved ? "已保存" : "保存失败");
        }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Opacity = 0.85;

        _statusTimer ??= DispatcherQueue.CreateTimer();
        _statusTimer.Stop();
        _statusTimer.Interval = TimeSpan.FromSeconds(1.8);
        _statusTimer.IsRepeating = false;
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
    }

    private void StatusTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        StatusText.Opacity = 0;
    }

    private void AdjustFontSize(double delta)
    {
        var next = Math.Clamp(Math.Round((EditorBox.FontSize + delta) * 2) / 2, 11.0, 22.0);
        EditorBox.FontSize = next;
        _note.FontSize = next;
        _store.SaveMeta(notify: false);
        ShowStatus($"字号 {next:0.#}");
    }

    private void UpdateWordCount()
    {
        var len = EditorBox.Text.Replace("\r", string.Empty).Replace("\n", string.Empty).Length;
        WordCountText.Text = len == 0 ? "空白" : $"{len} 字";
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closing || NativeMethods.IsIconic(_hwnd))
        {
            return;
        }

        if (args.DidPositionChange && !_isCollapsed && _slideTimer?.IsRunning != true)
        {
            _note.X = sender.Position.X;
            _note.Y = sender.Position.Y;
            _store.SaveMeta(notify: false);
        }

        if (args.DidSizeChange)
        {
            var scale = Math.Max(1.0, NativeMethods.GetDpiForWindow(_hwnd) / 96.0);
            _note.Width = Math.Max(240, (int)Math.Round(sender.Size.Width / scale));
            _note.Height = Math.Max(220, (int)Math.Round(sender.Size.Height / scale));
            _store.SaveMeta(notify: false);
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _note.Pinned = !_note.Pinned;
        // 处于顶部收起/滑出状态时强制保持置顶，等窗口移离顶边后再按 _note.Pinned 生效。
        if (!_isTopDocked && _appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = _note.Pinned;
        }

        ApplyVisualTheme();
        CancelHidingIfPinned();
        _store.SaveMeta();
    }

    private void UpdateTaskbarMenu()
    {
        ShowInTaskbarIcon.Glyph = _note.ShowInTaskbar ? "\uE890" : "\uED1A";
        ShowInTaskbarMenuItem.Text = _note.ShowInTaskbar ? "从任务栏隐藏" : "在任务栏显示";
    }

    private void ShowInTaskbar_Click(object sender, RoutedEventArgs e)
    {
        _note.ShowInTaskbar = !_note.ShowInTaskbar;
        UpdateTaskbarMenu();
        _store.SaveMeta(notify: false);
        SetTaskbarPresence(_note.ShowInTaskbar || NativeMethods.IsIconic(_hwnd));
    }

    private void NewNoteButton_Click(object sender, RoutedEventArgs e) => _onCreateNew(_note);

    private void ConvertToTodo_Click(object sender, RoutedEventArgs e)
    {
        var selected = EditorBox.SelectedText?.Trim();
        var source = !string.IsNullOrEmpty(selected) ? selected : EditorBox.Text;
        var lines = source.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            ShowStatus("便签为空");
            return;
        }

        var title = lines[0].Trim();
        var note = lines.Length > 1 ? string.Join("\n", lines.Skip(1)).Trim() : string.Empty;
        if (title.Length > 0)
        {
            _onConvertToTodo(title, note);
            ShowStatus("已添加到待办");
        }
    }

    private void OpenManager_Click(object sender, RoutedEventArgs e) => _onOpenManager();

    private void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        _closing = true;
        _saveTimer?.Stop();
        _onDelete(_note);
        Close();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            SetTaskbarPresence(true);
            presenter.Minimize();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(EditorBox.Text))
        {
            DeleteNote_Click(sender, e);
            return;
        }

        _note.Visible = false;
        _store.SaveMeta();
        Close();
    }

    private void NewNoteAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _onCreateNew(_note);
    }

    private void CloseNoteAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CloseButton_Click(this, new RoutedEventArgs());
    }

    private void ZoomInAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        AdjustFontSize(1.0);
    }

    private void ZoomOutAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        AdjustFontSize(-1.0);
    }

    private void ZoomResetAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        AdjustFontSize(14.0 - EditorBox.FontSize);
    }

    private void StickyNoteWindow_Closed(object sender, WindowEventArgs args)
    {
        _closing = true;
        _saveTimer?.Stop();
        _dockPollTimer?.Stop();
        _slideTimer?.Stop();
        FlushSave();
        WindowAcrylic.DetachAndDispose(ref _acrylic, ref _backdropConfig);
        _onClosed(_note.Id);
    }

    private void HeaderBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _slideTimer?.Stop();
        if (Helpers.WindowDragHelper.TryBeginTouchDrag(_hwnd, Root, (UIElement)sender, e))
        {
            return;
        }

        if (!Helpers.WindowDragHelper.IsPrimaryPointerPressed((UIElement)sender, e) ||
            !Helpers.WindowDragHelper.TryGetScreenPoint(_hwnd, Root, e, out _dragStartCursor) ||
            !NativeMethods.GetWindowRect(_hwnd, out _dragStartRect))
        {
            return;
        }

        _dragging = ((UIElement)sender).CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void HeaderBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (Helpers.WindowDragHelper.TryMoveTouchDrag(_hwnd, Root, e))
        {
            return;
        }

        if (!_dragging)
        {
            return;
        }

        if (Helpers.WindowDragHelper.TryGetScreenPoint(_hwnd, Root, e, out var cursor))
        {
            NativeMethods.SetWindowPos(
                _hwnd, IntPtr.Zero,
                _dragStartRect.Left + cursor.X - _dragStartCursor.X,
                _dragStartRect.Top + cursor.Y - _dragStartCursor.Y,
                _dragStartRect.Right - _dragStartRect.Left,
                _dragStartRect.Bottom - _dragStartRect.Top,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }

        e.Handled = true;
    }

    private void HeaderBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (Helpers.WindowDragHelper.TryEndTouchDrag(_hwnd, e))
        {
            EvaluateTopDockAfterDrag();
            return;
        }

        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        EvaluateTopDockAfterDrag();
        e.Handled = true;
    }

    private void HeaderBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = _dragging;
        _dragging = false;
        Helpers.WindowDragHelper.CancelTouchDrag(_hwnd);
        if (wasDragging)
        {
            EvaluateTopDockAfterDrag();
        }
    }

    private void EvaluateTopDockAfterDrag()
    {
        if (_closing || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        var display = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        var workTop = display.WorkArea.Y;

        if (_settings.Current.StickyAutoDockTop && rect.Top <= workTop + 8)
        {
            EnterTopDock(workTop);
        }
        else if (_isTopDocked && rect.Top > workTop + 12)
        {
            ExitTopDock(restorePosition: false);
        }
    }

    private void EnterTopDock(int workTop)
    {
        _isTopDocked = true;
        _isCollapsed = false;
        _dockedWorkTop = workTop;
        _leaveTicks = 0;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
        }

        SetWindowTop(workTop);

        _dockPollTimer ??= DispatcherQueue.CreateTimer();
        _dockPollTimer.Interval = TimeSpan.FromMilliseconds(80);
        _dockPollTimer.IsRepeating = true;
        _dockPollTimer.Tick -= DockPollTimer_Tick;
        _dockPollTimer.Tick += DockPollTimer_Tick;
        _dockPollTimer.Start();
    }

    private void ExitTopDock(bool restorePosition)
    {
        _isTopDocked = false;
        _dockPollTimer?.Stop();

        if (_isCollapsed && restorePosition)
        {
            _isCollapsed = false;
            AnimateWindowTop(_dockedWorkTop);
        }
        else
        {
            _isCollapsed = false;
            _slideTimer?.Stop();
        }

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = _note.Pinned;
        }
    }

    private void DockPollTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_isTopDocked || _dragging || _closing || NativeMethods.IsIconic(_hwnd))
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt) || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        const int PeekStripPx = 6;
        if (_isCollapsed)
        {
            if (pt.X >= rect.Left && pt.X <= rect.Right && pt.Y <= _dockedWorkTop + 10)
            {
                _isCollapsed = false;
                _leaveTicks = 0;
                if (_appWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsAlwaysOnTop = true;
                }

                AnimateWindowTop(_dockedWorkTop);
            }
        }
        else
        {
            var flyoutOpen = ColorButton.Flyout?.IsOpen == true;
            var inside = pt.X >= rect.Left && pt.X <= rect.Right &&
                         pt.Y >= _dockedWorkTop && pt.Y <= rect.Bottom;
            if (inside || flyoutOpen)
            {
                _leaveTicks = 0;
            }
            else
            {
                _leaveTicks++;
                if (_leaveTicks >= 3)
                {
                    _isCollapsed = true;
                    _leaveTicks = 0;
                    var height = rect.Bottom - rect.Top;
                    AnimateWindowTop(_dockedWorkTop - Math.Max(0, height - PeekStripPx));
                }
            }
        }
    }

    private void AnimateWindowTop(int targetY)
    {
        if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        if (rect.Top == targetY)
        {
            _slideTimer?.Stop();
            return;
        }

        _slideStartY = rect.Top;
        _slideTargetY = targetY;
        _slideStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        _slideTimer ??= DispatcherQueue.CreateTimer();
        _slideTimer.Interval = TimeSpan.FromMilliseconds(10);
        _slideTimer.IsRepeating = true;
        _slideTimer.Tick -= SlideTimer_Tick;
        _slideTimer.Tick += SlideTimer_Tick;
        _slideTimer.Start();
    }

    private void SlideTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_closing || _dragging || NativeMethods.IsIconic(_hwnd))
        {
            sender.Stop();
            return;
        }

        var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _slideStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var t = Math.Clamp(elapsedMs / SlideDurationMs, 0.0, 1.0);
        // Cubic ease-out：起步快、落点轻柔。
        var eased = 1.0 - Math.Pow(1.0 - t, 3);
        var currentY = (int)Math.Round(_slideStartY + (_slideTargetY - _slideStartY) * eased);
        SetWindowTop(currentY);

        if (t >= 1.0)
        {
            sender.Stop();
        }
    }

    private void SetWindowTop(int y)
    {
        if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        NativeMethods.SetWindowPos(
            _hwnd, IntPtr.Zero,
            rect.Left, y,
            rect.Right - rect.Left,
            rect.Bottom - rect.Top,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }
}
