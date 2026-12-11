using System.Collections.Specialized;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ToDooo.Helpers;
using ToDooo.Models;
using ToDooo.Services;
using ToDooo.ViewModels;
using Windows.UI;

namespace ToDooo.Views;

/// <summary>月历面板：嵌在主窗口左侧展开，按截止日期归组现有待办，点条目先查看详情，可再进入编辑。</summary>
public sealed partial class CalendarWindow : UserControl
{
    private const int DefaultLogicalWidth = 820;
    private const int DefaultDrawerLogicalWidth = 260;
    private const int DefaultLogicalHeight = 560;
    private const int MinLogicalWidth = 580;
    private const int MinCollapsedLogicalWidth = 400;
    private const int MinLogicalHeight = 440;

    /// <summary>侧栏与日历之间那条竖向分隔条占的宽度。</summary>
    // 11 而不是 10：里面那根 3px 的手柄居中后左右各 4px，
    // 都是整数；10 的话偏移 3.5px 会被布局取整成 4/3，看着就偏了。
    private const double DrawerSplitterWidth = 11;

    /// <summary>拖动分隔条时侧栏和日历各自的最小宽度（DIP）。</summary>
    private const double MinDrawerDragWidth = 200;
    private const double MinCalendarDragWidth = 360;

    private MainViewModel? _viewModel;
    private SettingsService? _settings;
    private CalendarSyncService? _calendarSync;
    private Action<TodoItem>? _editRequested;
    private Action<TodoItem, DateTime>? _rescheduleRequested;
    private Action<DateTime>? _createRequested;
    private Action<Microsoft.UI.Input.InputSystemCursorShape?>? _setCursor;
    private Action<CalendarEvent>? _eventRequested;
    private CountdownStore? _countdownStore;
    private const string DragKey = "ToDoooCalendarTask";

    // 月视图里跨日色条与单日 chip 共用同一组左缘度量，保证竖线中心、正文左缘完全对齐。
    private const double GridEventSlotWidth = 9;
    private const double GridEventGap = 4;
    private const double GridEventStripeWidth = 2.5;
    private CalendarEntry? _draggedEntry;

    /// <summary>正在格子间拖动的单次日程；与待办分开存，便于 Drop 时分辨对象类型。</summary>
    private CalendarEvent? _draggedEvent;

    /// <summary>拖起日程时鼠标下的那一天（跨日日程用来决定落在哪一天）。</summary>
    private DateTime? _draggedEventDate;

    private bool _previewOpen;

    /// <summary>当前窗口内要显示的事件，按开始时间排序；由同步结果填充。</summary>
    private List<CalendarEvent> _events = new();

    /// <summary>日历列表快照：筛选菜单靠它渲染，避免菜单弹出时同步读库卡住 UI 线程。</summary>
    private List<CalendarSource> _calendarSources = [];
    private bool _calendarSourcesRefreshing;
    private bool _calendarSourcesDirty;
    private bool _filtersFlyoutOpen;
    private CancellationTokenSource? _syncCts;

    private enum CalendarViewMode
    {
        Month = 0,
        Day = 1,
    }

    private DateTime _month;
    private DateTime _selected;
    private CalendarViewMode _viewMode = CalendarViewMode.Month;
    private CalendarViewMode _builtViewMode = CalendarViewMode.Month;
    private ScrollViewer? _activeScroll;
    private DateTime _monthGridStart;
    private int _monthLoadedWeeks;
    private double _monthRowStride;
    private DateTime _streamStart;
    private int _streamCount;
    private bool _suppressScrollSync;
    private DateTime? _pendingJumpDate;
    private double? _restoreScrollOffset;
    private bool _activeScrollReady;
    private double _lastLayoutWidth;
    private double _lastLayoutHeight;

    /// <summary>上一次 DaysGrid 真正布局后得到的有效高度，用于重建瞬间兜底，避免行高跳变。</summary>
    private double _lastStableDaysHeight;
    private bool _rightPanelCollapsed;

    /// <summary>窗口被手动拖窄到这个宽度以下时自动收起侧栏；之后不会自动展开，只能手动点开。</summary>
    private const double AutoCollapseWidthLogical = 580;
    private double? _calendarWidthDuringDrawerResize;
    private double? _pendingDrawerResizeWidth;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _drawerResizeFallback;
    private double _savedDrawerLogicalWidth = DefaultDrawerLogicalWidth;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragMonthNavTimer;
    private int _dragMonthNavDelta;
    private readonly List<(DateTime Date, Border Cell, bool InScope)> _cells = new();

    public event EventHandler<PointerRoutedEventArgs>? HeaderDragPressed;
    public event EventHandler<PointerRoutedEventArgs>? HeaderDragMoved;
    public event EventHandler<PointerRoutedEventArgs>? HeaderDragReleased;
    public event EventHandler<PointerRoutedEventArgs>? HeaderDragCaptureLost;
    public event EventHandler<bool>? RightPanelCollapsedChanged;

    /// <summary>宿主窗口是否处于置顶（贴边停靠时是）。日程弹窗要跟着置顶，否则会被日历盖住。</summary>
    public Func<bool>? IsHostTopmost { get; set; }
    public Microsoft.UI.Windowing.AppWindow? HostAppWindow { get; set; }

    public bool IsRightPanelCollapsed => _rightPanelCollapsed;

    public bool IsPreviewOpen => _previewOpen;

    public double CurrentDrawerWidthLogical => _savedDrawerLogicalWidth;

    public CalendarWindow()
    {
        InitializeComponent();
        ElementCompositionPreview.SetIsTranslationEnabled(RightPanelGrid, true);
        var drawerHostVisual = ElementCompositionPreview.GetElementVisual(RightDrawerHost);
        drawerHostVisual.Clip = drawerHostVisual.Compositor.CreateInsetClip();

        var today = DateTime.Today;
        _month = new DateTime(today.Year, today.Month, 1);
        _selected = today;
        BuildWeekdayHeader();
        Root.LayoutUpdated += (_, _) => TraceDrawerToggle("layout");
    }

    public void Attach(
        MainViewModel viewModel,
        SettingsService settings,
        Action<TodoItem> editRequested,
        Action<TodoItem, DateTime> rescheduleRequested,
        Action<DateTime> createRequested,
        Action<Microsoft.UI.Input.InputSystemCursorShape?> setCursor,
        CalendarSyncService? calendarSync = null,
        Action<CalendarEvent>? eventRequested = null,
        CountdownStore? countdownStore = null)
    {
        if (_viewModel is not null)
        {
            _viewModel.Items.CollectionChanged -= OnItemsChanged;
            _viewModel.DataChanged -= OnViewModelDataChanged;
        }

        if (_calendarSync is not null)
        {
            _calendarSync.EventsChanged -= OnCalendarEventsChanged;
            _calendarSync.SyncingChanged -= OnCalendarSyncingChanged;
            _calendarSync.StatusChanged -= OnCalendarSyncStatusChanged;
            _calendarSync.Repository.SourceVisibilityChanged -= OnSourceVisibilityChanged;
        }

        _viewModel = viewModel;
        _settings = settings;
        if (settings.Current.CalendarDrawerWidth is >= MinDrawerDragWidth and <= 640)
        {
            _savedDrawerLogicalWidth = settings.Current.CalendarDrawerWidth;
        }
        _editRequested = editRequested;
        _rescheduleRequested = rescheduleRequested;
        _createRequested = createRequested;
        _setCursor = setCursor;
        _calendarSync = calendarSync;
        _eventRequested = eventRequested;
        if (countdownStore is not null && !ReferenceEquals(_countdownStore, countdownStore))
        {
            if (_countdownStore is not null)
            {
                _countdownStore.Changed -= OnCountdownStoreChanged;
            }

            _countdownStore = countdownStore;
            _countdownStore.Changed += OnCountdownStoreChanged;
        }
        _viewMode = settings.Current.CalendarViewMode >= 1
            ? CalendarViewMode.Day
            : CalendarViewMode.Month;

        _viewModel.Items.CollectionChanged += OnItemsChanged;
        _viewModel.DataChanged += OnViewModelDataChanged;
        WireCountdownDrops();
        if (_calendarSync is not null)
        {
            _calendarSync.EventsChanged += OnCalendarEventsChanged;
            _calendarSync.SyncingChanged += OnCalendarSyncingChanged;
            _calendarSync.StatusChanged += OnCalendarSyncStatusChanged;
            _calendarSync.Repository.SourceVisibilityChanged += OnSourceVisibilityChanged;
            SetSyncSpinner(_calendarSync.IsSyncing);
            UpdateSyncPendingIndicator();
            RefreshCalendarSourcesAsync();
        }

        RefreshTheme();

        if (_calendarSync is not null)
        {
            DispatcherQueue.TryEnqueue(() => _ = SyncAndRefreshAsync());
        }
    }

    private void OnCalendarSyncingChanged(object? sender, bool syncing) =>
        DispatcherQueue.TryEnqueue(() => SetSyncSpinner(syncing));

    /// <summary>后台同步失败或恢复时刷新同步按钮的提示，不必等用户再点一次。</summary>
    private void OnCalendarSyncStatusChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() => UpdateSyncPendingIndicator());

    /// <summary>同步时让同步图标匀速旋转，充当「菊花」进度。</summary>
    private void SetSyncSpinner(bool spinning)
    {
        if (SyncIcon is null || SyncButton is null || SyncSpinnerHost is null)
        {
            return;
        }

        // 旋转的是一个固定 16×16 的宿主，圆心恒为几何中心，避免首次布局未完成时绕左上角乱甩。
        var visual = ElementCompositionPreview.GetElementVisual(SyncSpinnerHost);
        SyncButton.IsEnabled = !spinning;
        if (!spinning)
        {
            visual.StopAnimation("RotationAngleInDegrees");
            visual.RotationAngleInDegrees = 0f;
            return;
        }

        visual.CenterPoint = new Vector3(8f, 8f, 0);
        var spin = visual.Compositor.CreateScalarKeyFrameAnimation();
        spin.Duration = TimeSpan.FromMilliseconds(900);
        spin.InsertKeyFrame(0f, 0f);
        spin.InsertKeyFrame(1f, 360f);
        spin.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
        visual.StartAnimation("RotationAngleInDegrees", spin);
    }

    private void SyncButton_Click(object sender, RoutedEventArgs e) => _ = RefreshCalendarAsync();

    /// <summary>
    /// 有待补传的改动时，在同步图标右下角点一个橙色小圆点，悬停可看原因。
    /// 不再弹窗：拖几条日程就该安静地排队，而不是每次都打断操作。
    /// </summary>
    private void UpdateSyncPendingIndicator(string? reason = null)
    {
        if (SyncPendingDot is null || SyncButton is null || _calendarSync is null)
        {
            return;
        }

        var pending = _calendarSync.PendingCount;
        _syncPendingReason = pending > 0
            ? (_calendarSync.LastPushError ?? reason ?? _syncPendingReason ??
               "有改动还没同步到云端，稍后会自动重试。")
            : null;

        SyncPendingDot.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;

        var lines = new List<string>();
        if (pending > 0)
        {
            lines.Add($"{_syncPendingReason}\n待同步 {pending} 项");
        }

        // 后台同步失败时不弹框，把原因放在这里：鼠标移到同步按钮上就能看到。
        if (_calendarSync.LastFailure is { } failure)
        {
            lines.Add($"最近一次同步失败：{failure.Message}");
        }

        var tip = lines.Count == 0 ? "同步日历" : string.Join("\n", lines);
        ToolTipService.SetToolTip(SyncButton, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(SyncButton, tip);
    }

    private string? _syncPendingReason;

    private Action? _closeRequested;

    public void SetCloseRequested(Action closeRequested) => _closeRequested = closeRequested;

    /// <summary>按上次保存的状态摆放详情侧栏（不带动画，也不通知宿主改变窗口宽度）。</summary>
    public void ApplySavedDrawerState(bool collapsed)
    {
        if (collapsed == _rightPanelCollapsed)
        {
            return;
        }

        if (collapsed)
        {
            var drawerWidth = LeftColumn.Width.Value;
            if (drawerWidth > 0)
            {
                _savedDrawerLogicalWidth = drawerWidth;
            }

            _rightPanelCollapsed = true;
            RightPanelToggleIcon.Glyph = "\uE90D";
            RightPanelToggleButton.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RightPanelToggleButton, "展开详情");
            RightDrawerHost.Visibility = Visibility.Collapsed;
            ApplyDrawerColumnWidths(0);
            return;
        }

        _rightPanelCollapsed = false;
        RightPanelToggleIcon.Glyph = "\uE90D";
        RightPanelToggleButton.Foreground = (Brush)Application.Current.Resources["AccentBrush"];
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RightPanelToggleButton, "收起详情");
        RightDrawerHost.Visibility = Visibility.Visible;
        ApplyDrawerColumnWidths(_savedDrawerLogicalWidth);
    }

    private void CloseCalendar_Click(object sender, RoutedEventArgs e) => _closeRequested?.Invoke();

    private Action? _maximizeRequested;
    private Action? _minimizeRequested;

    /// <summary>最大化按钮交给宿主窗口去切：日历面板自己不知道窗口句柄。</summary>
    public void SetMaximizeRequested(Action action) => _maximizeRequested = action;

    /// <summary>最小化同样交给宿主窗口：最小化时要顺带借一个任务栏位置。</summary>
    public void SetMinimizeRequested(Action action) => _minimizeRequested = action;

    private void MaximizeCalendar_Click(object sender, RoutedEventArgs e) => _maximizeRequested?.Invoke();

    private void MinimizeCalendar_Click(object sender, RoutedEventArgs e) => _minimizeRequested?.Invoke();

    /// <summary>双击标题栏最大化 / 还原，和普通 Windows 窗口一致。</summary>
    private void HeaderBar_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // 双击在按钮上时不接管，免得连点关闭/翻月被当成最大化。
        if (e.OriginalSource is FrameworkElement { } source && IsInsideButton(source))
        {
            return;
        }

        _maximizeRequested?.Invoke();
        e.Handled = true;
    }

    private static bool IsInsideButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ButtonBase)
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    /// <summary>最大化按钮是切换式的：图标与提示跟着窗口状态走。</summary>
    public void SetMaximizedVisual(bool maximized)
    {
        if (MaximizeCalendarIcon is null)
        {
            return;
        }

        MaximizeCalendarIcon.Glyph = maximized ? "\uE923" : "\uE922";
        var label = maximized ? "还原" : "最大化";
        AutomationProperties.SetName(MaximizeCalendarButton, label);
        ToolTipService.SetToolTip(MaximizeCalendarButton, label);
    }

    private void OnCalendarEventsChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            LoadCachedEvents();
            RefreshCalendarSourcesAsync();
            QueueRefreshIfVisible();
        });

    /// <summary>从缓存取回「整块可滚动缓冲」内的事件，而不是只取当前这一个月。</summary>
    private void LoadCachedEvents()
    {
        if (_calendarSync is null)
        {
            _events = new List<CalendarEvent>();
            return;
        }

        try
        {
            var (from, to) = CalendarMonthWindow.For(_monthGridStart, _monthLoadedWeeks, _month, _pendingJumpDate, FirstDayOfWeek());
            _events = _calendarSync.LoadEvents(from, to);
        }
        catch
        {
            // 缓存读取失败时日历照常显示待办，不影响主流程
            _events = new List<CalendarEvent>();
        }
    }

    private DateTime _syncedRangeStart;
    private DateTime _syncedRangeEnd;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scrollSyncDebounce;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scrollMonthHintTimer;

    private void ShowScrollMonthHint()
    {
        var mode = _settings?.Current.CalendarScrollMonthHintMode ?? 1;
        // 仅 mode == 1 使用滚动时的顶部胶囊；mode >= 2 为随各月日历滚动的背景水印。
        if (_viewMode != CalendarViewMode.Month || mode != 1)
        {
            return;
        }

        if (ScrollMonthHintPill is not null && ScrollMonthHintText is not null)
        {
            ScrollMonthHintText.Text = $"{_month:yyyy 年 M 月}";
            ScrollMonthHintPill.Visibility = Visibility.Visible;
        }

        if (_scrollMonthHintTimer is null)
        {
            _scrollMonthHintTimer = DispatcherQueue.CreateTimer();
            _scrollMonthHintTimer.Interval = TimeSpan.FromMilliseconds(650);
            _scrollMonthHintTimer.IsRepeating = false;
            _scrollMonthHintTimer.Tick += (_, _) =>
            {
                if (ScrollMonthHintPill is not null)
                {
                    ScrollMonthHintPill.Visibility = Visibility.Collapsed;
                }
            };
        }

        _scrollMonthHintTimer.Stop();
        _scrollMonthHintTimer.Start();
    }
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _shimmerTimer;
    private LinearGradientBrush? _shimmerBrush;
    private double _shimmerPhase;
    private readonly List<(Grid Host, UIElement Skeleton)> _activeSkeletons = new();

    private void ScheduleScrollSync()
    {
        if (_calendarSync is null || !_calendarSync.IsConfigured)
        {
            return;
        }

        if (_scrollSyncDebounce is null)
        {
            _scrollSyncDebounce = DispatcherQueue.CreateTimer();
            _scrollSyncDebounce.Interval = TimeSpan.FromMilliseconds(260);
            _scrollSyncDebounce.IsRepeating = false;
            _scrollSyncDebounce.Tick += (_, _) => _ = SyncAndRefreshAsync(showSkeleton: true);
        }

        _scrollSyncDebounce.Stop();
        _scrollSyncDebounce.Start();
    }

    private void ShowMonthLoadingSkeleton(DateTime month)
    {
        ClearMonthLoadingSkeleton();
        if (_viewMode != CalendarViewMode.Month)
        {
            return;
        }

        var dark = _settings is null || Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var baseColor = dark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00);
        var sheenColor = dark ? Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x38, 0x00, 0x00, 0x00);

        _shimmerPhase = -0.35;
        _shimmerBrush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0.5),
            EndPoint = new Windows.Foundation.Point(1, 0.5),
            GradientStops =
            {
                new GradientStop { Color = baseColor, Offset = 0 },
                new GradientStop { Color = sheenColor, Offset = 0 },
                new GradientStop { Color = baseColor, Offset = 0.25 },
            },
        };

        var scale = GetUiScale();
        var barHeight = Math.Round(13 * scale);
        foreach (var (date, cell, _) in _cells)
        {
            if (date.Year != month.Year || date.Month != month.Month)
            {
                continue;
            }

            if (cell.Child is not Grid content || content.Children.Count > 1)
            {
                continue;
            }

            // 留白格子放 1~2 条灰色圆角骨架条，不同日期长度错开，看起来像正在刷日程。
            var panel = new StackPanel
            {
                Spacing = Math.Round(4 * scale),
                Margin = new Thickness(0, Math.Round(5 * scale), 0, 0),
                IsHitTestVisible = false,
            };
            var right1 = (date.Day % 3) switch { 0 => 6, 1 => 14, _ => 22 };
            panel.Children.Add(new Border
            {
                Height = barHeight,
                Margin = new Thickness(0, 0, right1, 0),
                CornerRadius = new CornerRadius(3.5),
                Background = _shimmerBrush,
            });
            if (date.Day % 2 == 0)
            {
                var right2 = (date.Day % 4 == 0) ? 26 : 16;
                panel.Children.Add(new Border
                {
                    Height = barHeight,
                    Margin = new Thickness(0, 0, right2, 0),
                    CornerRadius = new CornerRadius(3.5),
                    Background = _shimmerBrush,
                });
            }

            Grid.SetRow(panel, 1);
            content.Children.Add(panel);
            _activeSkeletons.Add((content, panel));
        }

        if (_activeSkeletons.Count == 0)
        {
            return;
        }

        if (_shimmerTimer is null)
        {
            _shimmerTimer = DispatcherQueue.CreateTimer();
            _shimmerTimer.Interval = TimeSpan.FromMilliseconds(33);
            _shimmerTimer.IsRepeating = true;
            _shimmerTimer.Tick += (_, _) =>
            {
                if (_shimmerBrush is null || _shimmerBrush.GradientStops.Count < 3)
                {
                    return;
                }

                _shimmerPhase += 0.055;
                if (_shimmerPhase > 1.35)
                {
                    _shimmerPhase = -0.35;
                }

                _shimmerBrush.GradientStops[0].Offset = Math.Clamp(_shimmerPhase - 0.25, 0, 1);
                _shimmerBrush.GradientStops[1].Offset = Math.Clamp(_shimmerPhase, 0, 1);
                _shimmerBrush.GradientStops[2].Offset = Math.Clamp(_shimmerPhase + 0.25, 0, 1);
            };
        }

        _shimmerTimer.Start();
    }

    private void ClearMonthLoadingSkeleton()
    {
        _shimmerTimer?.Stop();
        foreach (var (host, skeleton) in _activeSkeletons)
        {
            host.Children.Remove(skeleton);
        }

        _activeSkeletons.Clear();
        _shimmerBrush = null;
    }

    /// <summary>
    /// 同步远端并刷新。窗口默认覆盖锚点前后 12 个月。
    /// <paramref name="userInitiated"/> 为 true 表示用户主动点了同步：这种情况失败必须弹框说清楚，
    /// 后台自动同步则安静失败，交给托盘感叹号和悬浮提示。
    /// </summary>
    private async Task SyncAndRefreshAsync(bool showSkeleton = false, bool userInitiated = false)
    {
        if (_calendarSync is null || !_calendarSync.IsConfigured)
        {
            LoadCachedEvents();
            QueueRefreshIfVisible();
            if (userInitiated)
            {
                await ShowMessageAsync("日历同步尚未连接",
                    "现在没有可以同步的账号。到「设置 › 日历」填上 Apple ID 和应用专用密码后，再点同步。");
            }

            return;
        }

        _syncCts?.Cancel();
        _syncCts = new CancellationTokenSource();
        var token = _syncCts.Token;

        var targetMonth = _month;
        var (from, to) = CalendarSyncService.DefaultSyncWindow(targetMonth);
        SetSyncSpinner(true);
        if (showSkeleton)
        {
            ShowMonthLoadingSkeleton(targetMonth);
        }

        string? failureMessage = null;
        try
        {
            var result = await _calendarSync.SyncAsync(from, to, null, token);
            if (result.Succeeded)
            {
                _syncedRangeStart = from;
                _syncedRangeEnd = to;
                var (loadFrom, loadTo) = CalendarMonthWindow.For(_monthGridStart, _monthLoadedWeeks, _month, _pendingJumpDate, FirstDayOfWeek());
                var loaded = await Task.Run(() => _calendarSync.LoadEvents(loadFrom, loadTo), token);
                _events = loaded;
                ClearMonthLoadingSkeleton();
                QueueRefreshIfVisible();
            }
            else if (userInitiated && !token.IsCancellationRequested)
            {
                // 被下一轮同步顶掉（切月、窗口关闭）不算失败，别拿「同步已取消」去弹框。
                failureMessage = result.Message;
            }

            // 同步跑完，队列可能已清空：同步更新小点与提示。
            UpdateSyncPendingIndicator();
        }
        catch (OperationCanceledException)
        {
            // 用户切换月份导致取消，忽略
        }
        finally
        {
            if (_syncCts?.Token == token)
            {
                ClearMonthLoadingSkeleton();
                SetSyncSpinner(_calendarSync.IsSyncing);
            }
        }

        // 先收掉转圈再弹框：否则弹框后面那颗菊花还在转，看起来像还在同步。
        if (failureMessage is not null)
        {
            await ShowSyncFailureAsync(failureMessage);
        }
    }

    /// <summary>
    /// 手动同步失败时的说明。密码类错误给一个直接去改的按钮——只说「密码不对」而不给入口，
    /// 用户还得自己去设置里翻。连续点击时只留一个弹框，避免叠一串。
    /// </summary>
    private async Task ShowSyncFailureAsync(string message)
    {
        if (_syncFailureDialogOpen)
        {
            return;
        }

        _syncFailureDialogOpen = true;
        try
        {
            if (_calendarSync?.LastFailure?.NeedsUserAction == true && _openSettingsRequested is not null)
            {
                var dialog = CreateEntryDialog("同步失败",
                    $"{message}\n\n日程仍保存在本机，重新填一个应用专用密码后会自动补上。",
                    "重新输入密码",
                    closeText: "关闭");
                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    _openSettingsRequested();
                }

                return;
            }

            await ShowMessageAsync("同步失败", message);
        }
        finally
        {
            _syncFailureDialogOpen = false;
        }
    }

    private bool _syncFailureDialogOpen;

    private Action? _openSettingsRequested;

    /// <summary>由宿主窗口注入：同步失败弹框里的「重新输入密码」要打开设置页。</summary>
    public void SetOpenSettingsRequested(Action? openSettingsRequested) =>
        _openSettingsRequested = openSettingsRequested;

    public Task RefreshCalendarAsync() => SyncAndRefreshAsync(userInitiated: true);

    /// <summary>供外部（标题栏按钮等）打开某条日程的详情。</summary>
    public Task ShowEventDetailAsync(CalendarEvent evt) => ShowEventPreviewAsync(evt);

    /// <summary>
    /// 在某天新建一条 iCloud 日程。表单交给独立的 CalendarEventDialog，
    /// 创建成功后再回写缓存并刷新日历。
    /// </summary>
    public async Task CreateEventAsync(DateTime date, DateTime? endDate = null)
    {
        if (_calendarSync is null || _settings is null)
        {
            return;
        }

        // 一个日历都没有时先建一个本地日历（默认可见），日程才有地方落。
        if (_calendarSync.Repository.GetSources().Count == 0)
        {
            _calendarSync.Repository.AddLocalSource("我的日历", "#4D8FE3");
        }

        var dialog = new CalendarEventDialog(_settings, _calendarSync, date, initialEndDate: endDate);
        dialog.ShowOver(HostAppWindow, topmost: IsHostTopmost?.Invoke() == true);
        var created = await dialog.Result;
        if (!created || dialog.Draft is not { } draft || dialog.TargetCalendarHref is not { } href)
        {
            return;
        }

        try
        {
            await _calendarSync.CreateEventAsync(href, draft);
            LoadCachedEvents();
            Refresh();
        }
        catch (CalDavPendingException pending)
        {
            LoadCachedEvents();
            Refresh();
            UpdateSyncPendingIndicator(pending.Message);
        }
        catch (CalDavException exception)
        {
            await ShowMessageAsync("新建日程失败", exception.Message);
        }
    }

    public void BeginExternalDrag(
        TodoItem parent,
        SubtaskItem? subtask,
        Windows.ApplicationModel.DataTransfer.DataPackage data)
    {
        _draggedEntry = new CalendarEntry(parent, subtask);
        _draggedEvent = null;
        data.Properties[DragKey] = true;
        data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
    }

    public void EndExternalDrag()
    {
        _draggedEntry = null;
        _draggedEvent = null;
    }

    private double GetUiScale()
    {
        // 日历窗口可以自由缩放，界面字号不应该跟着窗口尺寸忽大忽小，
        // 统一按 1.0 固定，尺寸变化只影响布局（谁被裁掉、谁换行），不影响文字大小。
        return 1.0;
    }

    private double CalendarFontFactor() =>
        Math.Clamp((_settings?.Current.CalendarFontSize ?? 10.0) / 10.0, 0.8, 1.6);

    /// <summary>
    /// 详情抽屉固定在日历右侧，不随吸附方向换边。
    /// 之前按吸附侧把抽屉换到左边，会让左侧吸附时开合走过与右侧不同的窗口几何，
    /// 现在两侧完全同一套布局与路径。
    /// </summary>
    /// <summary>详情抽屉固定在日历左侧：展开时窗口保持左缘不动、向右变宽，不会带动整窗平移。</summary>
    private void ApplyDrawerColumnWidths(double width)
    {
        // 一律取整：小数列宽会让分隔条和日历卡片分别取整，手柄看起来就不居中了。
        width = width > 0 ? Math.Round(width) : 0;
        var drawer = new GridLength(width);
        var calendar = _calendarWidthDuringDrawerResize is { } widthDuringResize
            ? new GridLength(widthDuringResize)
            : new GridLength(1, GridUnitType.Star);
        LeftColumn.Width = drawer;
        // 抽屉收起时把分隔条一起收掉，否则日历左边会多出一条可拖的空白。
        SideSplitterColumn.Width = new GridLength(width > 0 ? DrawerSplitterWidth : 0);
        SideSplitter.Visibility = width > 0 ? Visibility.Visible : Visibility.Collapsed;
        RightColumn.Width = calendar;
    }

    private void ApplyResponsiveMetrics(double scale)
    {
        ApplyDrawerColumnWidths(RightDrawerHost.Visibility == Visibility.Visible ? _savedDrawerLogicalWidth : 0);

        MonthTitle.FontSize = Math.Round(12 * scale, 1);
        MonthTitle.MinWidth = Math.Round(80 * scale);
        SelectedDateText.FontSize = Math.Round(13 * scale, 1);

        foreach (var child in WeekdayRow.Children)
        {
            if (child is TextBlock label)
            {
                label.FontSize = Math.Round(10.5 * scale, 1);
            }
        }
    }

    public void RefreshTheme()
    {
        if (_settings is null)
        {
            return;
        }

        ApplyThemeOnly();
        Refresh();
    }

    private Appearance.TintMode CurrentTintMode() =>
        (Appearance.TintMode)Math.Clamp(_settings?.Current.WindowTintMode ?? 0, 0, Appearance.TintCount - 1);

    public void ApplyThemeOnly()
    {
        if (_settings is null)
        {
            return;
        }

        Root.RequestedTheme = Appearance.ToElementTheme((ThemeMode)_settings.Current.ThemeMode);
        ThemePalette.ApplyTextControlPalette(Root.Resources);
        RightPanelToggleButton.Foreground = (Brush)Application.Current.Resources[
            _rightPanelCollapsed ? "TextSecondaryBrush" : "AccentBrush"];
        UpdateShowTodosVisuals();
        UpdateViewModeVisuals();
    }

    /// <summary>
    /// 两个菜单项都按「勾选 = 显示」表达：待办、已完成待办。
    /// 设置里存的是 CalendarHideCompleted（隐藏完成），这里做一次反向换算。
    /// </summary>
    private void UpdateShowTodosVisuals()
    {
        var showTodos = _settings?.Current.CalendarShowTodos != false;
        var hideCompleted = _settings?.Current.CalendarHideCompleted == true;

        if (ShowTodosMenuItem is not null)
        {
            ShowTodosMenuItem.IsChecked = showTodos;
        }

        if (HideCompletedMenuItem is not null)
        {
            HideCompletedMenuItem.IsChecked = !hideCompleted;
        }

        // 按钮本体只表达「待办是否显示」：显示时用系统强调色（和标题栏其它图标一致），关闭时回到次要色。
        if (CalendarFiltersButton is not null)
        {
            CalendarFiltersButton.Foreground = showTodos
                ? (Brush)Application.Current.Resources["AccentBrush"]
                : (Brush)Application.Current.Resources["TextSecondaryBrush"];
        }
    }

    private void ShowTodos_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null)
        {
            return;
        }

        // ToggleMenuFlyoutItem 点击时已自行翻转，这里以它的状态为准。
        _settings.Current.CalendarShowTodos = ShowTodosMenuItem.IsChecked;
        _settings.Save();
        UpdateShowTodosVisuals();
        Refresh();
    }

    private void HideCompleted_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null)
        {
            return;
        }

        // 勾选表示「显示已完成」，而设置项存的是「隐藏已完成」，需要取反。
        _settings.Current.CalendarHideCompleted = !HideCompletedMenuItem.IsChecked;
        _settings.Save();
        UpdateShowTodosVisuals();
        Refresh();
    }

    /// <summary>
    /// 展开时只同步勾选状态。菜单必须立刻弹出来，这条路径上既不读数据库也不增删菜单项：
    /// 读库可能撞上后台同步，改集合会让正在弹出的菜单重新布局——两种都会把窗口卡住。
    /// </summary>
    private void FiltersFlyout_Opening(object? sender, object e)
    {
        _filtersFlyoutOpen = true;

        // 这里是 WinUI 的弹出回调，抛异常会把整个菜单留在坏状态（之后再也弹不出来），所以兜住。
        try
        {
            UpdateShowTodosVisuals();
            SyncCalendarSourceChecks();
        }
        catch
        {
            // 菜单内容不全总好过弹不出来。
        }
    }

    private void FiltersFlyout_Closed(object? sender, object e)
    {
        _filtersFlyoutOpen = false;

        // 菜单开着的时候来了新日历，等它收起来再重建。
        if (_calendarSourcesDirty)
        {
            _calendarSourcesDirty = false;
            BuildCalendarSourcesMenu();
        }
    }

    /// <summary>
    /// 重新拉一次日历列表。读库丢到线程池：后台同步写库时，UI 线程上的同步读会一直等到
    /// SQLite 超时，表现出来就是点一下菜单整个窗口死住。
    /// </summary>
    private async void RefreshCalendarSourcesAsync()
    {
        if (_calendarSync is null || _calendarSourcesRefreshing)
        {
            return;
        }

        _calendarSourcesRefreshing = true;
        try
        {
            var sources = await Task.Run(() => _calendarSync.Repository.GetSources());
            ApplyCalendarSources(sources);
        }
        catch
        {
            // 读库失败就沿用上一次的快照，菜单不是关键路径。
        }
        finally
        {
            _calendarSourcesRefreshing = false;
        }
    }

    /// <summary>
    /// 只在「日历本身变了」（增删、改名、换色）时重建菜单；单纯的显示开关只改勾选。
    /// 重建会清空 Items，菜单开着的时候不能动，先记下来等收起后再建。
    /// </summary>
    private void ApplyCalendarSources(List<CalendarSource> sources)
    {
        var structureChanged = sources.Count != _calendarSources.Count
            || sources.Zip(_calendarSources).Any(pair =>
                pair.First.Href != pair.Second.Href
                || pair.First.DisplayName != pair.Second.DisplayName
                || pair.First.Color != pair.Second.Color);

        _calendarSources = sources;
        if (!structureChanged)
        {
            SyncCalendarSourceChecks();
            return;
        }

        if (_filtersFlyoutOpen)
        {
            _calendarSourcesDirty = true;
            return;
        }

        BuildCalendarSourcesMenu();
    }

    /// <summary>
    /// 「按日历筛选」子菜单：一个日历一行，行首是对应颜色的圆点，勾选表示显示。
    /// 默认全勾，状态和设置 → 日历里的勾选是同一份数据。
    /// </summary>
    private void BuildCalendarSourcesMenu()
    {
        if (CalendarSourcesMenuItem is null)
        {
            return;
        }

        CalendarSourcesMenuItem.Items.Clear();
        if (_calendarSources.Count == 0)
        {
            CalendarSourcesMenuItem.Items.Add(new MenuFlyoutItem
            {
                Text = "还没有日历",
                IsEnabled = false,
            });
            return;
        }

        foreach (var source in _calendarSources)
        {
            var local = CalendarRepository.IsLocalHref(source.Href);
            var item = new ToggleMenuFlyoutItem
            {
                Text = local ? $"{source.DisplayName}（本地）" : source.DisplayName,
                IsChecked = source.IsVisible,
                Tag = source.Href,
                Icon = BuildCalendarColorDot(source.Color),
            };
            item.Click += CalendarSourceToggle_Click;
            CalendarSourcesMenuItem.Items.Add(item);
        }
    }

    /// <summary>只改勾选，不动集合：弹出过程中改 Items 会引起重排甚至重入。</summary>
    private void SyncCalendarSourceChecks()
    {
        if (CalendarSourcesMenuItem is null)
        {
            return;
        }

        foreach (var entry in CalendarSourcesMenuItem.Items)
        {
            if (entry is not ToggleMenuFlyoutItem { Tag: string href } item)
            {
                continue;
            }

            var source = _calendarSources.FirstOrDefault(candidate => candidate.Href == href);
            if (source is not null)
            {
                item.IsChecked = source.IsVisible;
            }
        }
    }

    /// <summary>菜单行首的实心圆点；用椭圆几何画，颜色取日历自己的颜色。</summary>
    private static PathIcon BuildCalendarColorDot(string colorHex)
    {
        return new PathIcon
        {
            Data = new EllipseGeometry
            {
                Center = new Windows.Foundation.Point(8, 8),
                RadiusX = 6,
                RadiusY = 6,
            },
            Foreground = new SolidColorBrush(ParseCalendarColor(colorHex)),
        };
    }

    private void CalendarSourceToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem { Tag: string href } item || _calendarSync is null)
        {
            return;
        }

        // 点击时菜单项已自行翻转，以它为准；落库后会由 SourceVisibilityChanged 统一刷新两处界面。
        _calendarSync.Repository.SetSourceVisible(href, item.IsChecked);
    }

    /// <summary>日历显示开关在两处被改动（本菜单或设置页），这里把事件和格子重新算一遍。</summary>
    private void OnSourceVisibilityChanged(object? sender, string href)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshCalendarSourcesAsync();
            LoadCachedEvents();
            QueueRefreshIfVisible();
        });
    }

    private void UpdateViewModeVisuals()
    {
        var selectedBrush = (Brush)Application.Current.Resources["SegmentSelectedBrush"];
        var transparentBrush = (Brush)Application.Current.Resources["TransparentBrush"];
        var activeText = (Brush)Application.Current.Resources["TextPrimaryBrush"];
        var mutedText = (Brush)Application.Current.Resources["TextMutedBrush"];

        void Apply(Button button, bool active)
        {
            button.Background = active ? selectedBrush : transparentBrush;
            button.Foreground = active ? activeText : mutedText;
        }

        Apply(MonthViewButton, _viewMode == CalendarViewMode.Month);
        Apply(DayViewButton, _viewMode == CalendarViewMode.Day);

        var (prevName, nextName) = _viewMode == CalendarViewMode.Day
            ? ("上一周", "下一周")
            : ("上个月", "下个月");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PrevNavButton, prevName);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(NextNavButton, nextName);
    }

    public void EnsureRefreshed()
    {
        if (Root.ActualWidth <= 0 || Root.ActualHeight <= 0)
        {
            Refresh();
            return;
        }

        var widthChanged = Math.Abs(Root.ActualWidth - _lastLayoutWidth) >= 4;
        var heightChanged = Math.Abs(Root.ActualHeight - _lastLayoutHeight) >= 4;
        if (!widthChanged && !heightChanged)
        {
            return;
        }

        if (!heightChanged)
        {
            // 只是宽度变了（抽屉开合）：格子随宽度自动重排，不必整块重建，避免白闪。
            _lastLayoutWidth = Root.ActualWidth;
            ApplyResponsiveMetrics(GetUiScale());
            return;
        }

        Refresh();
    }

    public void ResetLayoutCache()
    {
        _lastLayoutWidth = 0;
        _lastLayoutHeight = 0;
    }

    private bool _refreshQueued;

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        QueueRefreshIfVisible();

    private void OnViewModelDataChanged(object? sender, EventArgs e) =>
        QueueRefreshIfVisible();

    private void QueueRefreshIfVisible()
    {
        if (Visibility != Visibility.Visible || _refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _refreshQueued = false;
            if (Visibility == Visibility.Visible)
            {
                Refresh();
            }
        });
    }

    private DayOfWeek _lastFirstDayOfWeek = DayOfWeek.Monday;

    private DayOfWeek FirstDayOfWeek() =>
        (DayOfWeek)Math.Clamp(_settings?.Current.CalendarFirstDayOfWeek ?? (int)DayOfWeek.Monday, 0, 6);

    private void BuildWeekdayHeader()
    {
        WeekdayRow.Children.Clear();
        WeekdayRow.ColumnDefinitions.Clear();

        var first = FirstDayOfWeek();
        _lastFirstDayOfWeek = first;
        var allLabels = new[] { "日", "一", "二", "三", "四", "五", "六" };
        for (var i = 0; i < 7; i++)
        {
            var dow = (DayOfWeek)(((int)first + i) % 7);
            var isWeekend = dow is DayOfWeek.Saturday or DayOfWeek.Sunday;
            WeekdayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var text = new TextBlock
            {
                Text = allLabels[(int)dow],
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources[isWeekend ? "TextMutedBrush" : "TextSecondaryBrush"],
            };
            Grid.SetColumn(text, i);
            WeekdayRow.Children.Add(text);
        }
    }

    public void Refresh() => RefreshCalendar(keepSelectionVisible: false);

    private void RefreshCalendar(bool keepSelectionVisible)
    {
        var viewModel = _viewModel;
        if (viewModel is null || _settings is null)
        {
            return;
        }

        if (_lastFirstDayOfWeek != FirstDayOfWeek())
        {
            BuildWeekdayHeader();
            _monthLoadedWeeks = 0;
            _restoreScrollOffset = null;
        }

        TraceDrawerToggle("full-refresh");

        // 只从「已完成初始定位」的滚动条读取偏移：窗口缩放会连续触发两次重建，        // 此时新滚动条的 VerticalOffset 还是 0，记下来就会跳到缓冲最顶端（看着像格子全空）。
        if (_restoreScrollOffset is null && _pendingJumpDate is null && _activeScrollReady &&
            _activeScroll is not null && _builtViewMode == _viewMode)
        {
            _restoreScrollOffset = _activeScroll.VerticalOffset;
        }

        ApplyResponsiveMetrics(GetUiScale());
        UpdateViewModeVisuals();
        if (Root.ActualWidth > 0 && Root.ActualHeight > 0)
        {
            _lastLayoutWidth = Root.ActualWidth;
            _lastLayoutHeight = Root.ActualHeight;
        }

        // 每次重建都从缓存取一次事件：同步回调可能发生在窗口不可见时，
        // 只靠 EventsChanged 推送会漏掉那一轮，导致格子里没有色条。
        LoadCachedEvents();

        MonthTitle.Text = FormatHeaderTitle();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MonthTitle, MonthTitle.Text);

        var entries = BuildEntries();
        var dated = entries
            .Where(entry => entry.DueAt is not null)
            .GroupBy(entry => entry.DueAt!.Value.Date)
            .ToDictionary(group => group.Key, group => group
                .OrderBy(entry => entry.DueAt)
                .ThenBy(entry => entry.Title)
                .ToList());

        WeekdayRow.Visibility = _viewMode == CalendarViewMode.Month
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_viewMode == CalendarViewMode.Day)
        {
            BuildDayAgendaCells(dated, keepSelectionVisible);
        }
        else
        {
            BuildMonthCells(dated, keepSelectionVisible);
        }

        _builtViewMode = _viewMode;
        _pendingJumpDate = null;
        ShowSelectedDay(dated.TryGetValue(_selected, out var dayEntries) ? dayEntries : new List<CalendarEntry>());

    }

    private string FormatHeaderTitle()
    {
        if (_viewMode == CalendarViewMode.Day)
        {
            return FormatWeekTitle(WeekStart(_selected));
        }

        return $"{_month:yyyy 年 M 月}";
    }

    private static string FormatWeekTitle(DateTime start)
    {
        var end = start.AddDays(6);
        if (start.Year == end.Year && start.Month == end.Month)
        {
            return $"{start:yyyy 年 M 月 d}–{end.Day} 日";
        }

        if (start.Year == end.Year)
        {
            return $"{start:yyyy 年 M/d}–{end:M/d}";
        }

        return $"{start:yyyy/M/d}–{end:yyyy/M/d}";
    }

    private DateTime WeekStart(DateTime date) =>
        CalendarMonthWindow.WeekStart(date, FirstDayOfWeek());

    private List<CalendarEntry> BuildEntries()
    {
        var entries = new List<CalendarEntry>();
        var viewModel = _viewModel;
        if (viewModel is null || _settings?.Current.CalendarShowTodos == false)
        {
            return entries;
        }

        var hideCompleted = _settings?.Current.CalendarHideCompleted == true;
        foreach (var item in viewModel.AllItems)
        {
            if (item.DueAt is not null && (!hideCompleted || !item.IsDone))
            {
                entries.Add(new CalendarEntry(item, null));
            }

            foreach (var subtask in item.Subtasks)
            {
                if (subtask.DueAt is not null && (!hideCompleted || (!item.IsDone && !subtask.IsDone)))
                {
                    entries.Add(new CalendarEntry(item, subtask));
                }
            }
        }

        return entries;
    }

    private sealed record CalendarEntry(TodoItem Parent, SubtaskItem? Subtask)
    {
        public DateTime? DueAt => Subtask is { } subtask ? subtask.DueAt : Parent.DueAt;

        public bool IsDone => Subtask is { } subtask ? subtask.IsDone : Parent.IsDone;

        public bool IsOverdue => !IsDone && DueAt is { } due && due < DateTime.Now;

        public int TagIndex => Parent.TagIndex;

        public string Title => Subtask?.Title ?? Parent.Title;

        public string FullTitle => Subtask is null ? Parent.Title : $"{Parent.Title} › {Subtask.Title}";
    }

    private void BuildMonthCells(Dictionary<DateTime, List<CalendarEntry>> dated, bool keepSelectionVisible)
    {
        var oldRowStride = _monthRowStride;
        DaysGrid.Children.Clear();
        DaysGrid.RowDefinitions.Clear();
        DaysGrid.ColumnDefinitions.Clear();
        _cells.Clear();

        DaysGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        DaysGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 窗口高度不变时行高应保持不变。抽屉开合只改宽度，重建那一帧 DaysGrid 还没布局完，
        // ActualHeight 会短暂为 0，直接用它算会把行高压扁/跳变，所以记住上一次的有效高度。
        var gridHeight = DaysGrid.ActualHeight > 0
            ? DaysGrid.ActualHeight
            : _lastStableDaysHeight > 0
                ? _lastStableDaysHeight
                : Math.Max(MinLogicalHeight, _settings?.Current.CalendarHeight ?? DefaultLogicalHeight) - 104;
        if (DaysGrid.ActualHeight > 0)
        {
            _lastStableDaysHeight = DaysGrid.ActualHeight;
        }

        const double rowSpacing = 4;
        // 行高封顶：窗口拉得很高时一行最多 150，再多就均匀分给各行，
        // 避免单行被拉成一大块空白、色条和条目散在格子里。
        var rowHeight = Math.Clamp(
            Math.Floor((gridHeight - rowSpacing * 5) / 6.0), 46, 150);
        _monthRowStride = rowHeight + rowSpacing;

        var keepExistingBuffer = _pendingJumpDate is null
            && (!keepSelectionVisible || (_selected >= _monthGridStart &&
                (_selected - _monthGridStart).TotalDays < _monthLoadedWeeks * 7))
            && _builtViewMode == CalendarViewMode.Month
            && _monthLoadedWeeks >= 12
            && _monthLoadedWeeks <= 24
            && _month >= _monthGridStart.AddDays(14)
            && _month <= _monthGridStart.AddDays((_monthLoadedWeeks - 6) * 7);

        if (!keepExistingBuffer)
        {
            var anchor = _pendingJumpDate ?? (keepSelectionVisible ? _selected : _month);
            _monthGridStart = CalendarMonthWindow.GridStartFor(anchor, FirstDayOfWeek());
            _monthLoadedWeeks = CalendarMonthWindow.DefaultWeeks;
            _restoreScrollOffset = null;
        }

        // 左右留白与下边距一致（8）；滚动条已隐藏，不再为它预留额外宽度。
        // 用 StackPanel 装每一周，向上/向下扩展时只需增删 6 行，不必整表重建导致卡顿。
        var scrollGutter = 8d;
        var monthGrid = new StackPanel
        {
            Spacing = rowSpacing,
            Padding = new Thickness(scrollGutter, 0, scrollGutter, 0),
        };

        Grid BuildWeekRow(
            DateTime weekStartDate,
            Dictionary<DateTime, List<CalendarEntry>> datedMap,
            double scale,
            double headerHeight,
            double laneHeight,
            double laneStride,
            int maxLanes)
        {
            // 单日的定时日程不以跨日色条呈现，而是和待办一起按时间排进格子。
            var barEvents = _events
                .Where(evt => evt.IsAllDay ||
                    (evt.EndAt ?? evt.StartAt).Date > evt.StartAt.Date)
                .ToList();
            var layout = MonthWeekLayout.Build(barEvents, weekStartDate, maxLanes);

            // 每列实际被事件占掉的槽位：没有日程的天不该为别人的色条空出一行。
            var lanesByColumn = new int[7];
            foreach (var weekBar in layout.Bars)
            {
                for (var c = weekBar.StartColumn; c < weekBar.StartColumn + weekBar.ColumnSpan && c < 7; c++)
                {
                    lanesByColumn[c] = Math.Max(lanesByColumn[c], weekBar.Lane + 1);
                }
            }

            var weekGrid = new Grid { Height = rowHeight, ColumnSpacing = 4 };
            for (var col = 0; col < 7; col++)
            {
                weekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            for (var col = 0; col < 7; col++)
            {
                var date = weekStartDate.AddDays(col);
                var timed = _events
                    .Where(evt => !evt.IsAllDay &&
                        evt.StartAt.Date == date &&
                        (evt.EndAt ?? evt.StartAt).Date == date)
                    .ToList();
                var cell = BuildCell(date, datedMap.TryGetValue(date, out var items) ? items : null,
                    rowHeight, lanesByColumn[col] * laneStride, timed);
                Grid.SetColumn(cell, col);
                weekGrid.Children.Add(cell);
                _cells.Add((date, cell, true));
            }

            // 叠加层的列必须和 weekGrid 完全一致（含 4px 间距），否则色条会错位。
            var overlay = new Grid { Background = null, ColumnSpacing = weekGrid.ColumnSpacing };
            for (var col = 0; col < 7; col++)
            {
                overlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            overlay.RowDefinitions.Add(new RowDefinition { Height = new GridLength(headerHeight) });
            for (var lane = 0; lane < layout.UsedLanes; lane++)
            {
                overlay.RowDefinitions.Add(new RowDefinition { Height = new GridLength(laneStride) });
            }

            foreach (var bar in layout.Bars)
            {
                var barElement = BuildEventBar(bar, laneHeight, scale, weekStartDate);
                Grid.SetRow(barElement, bar.Lane + 1);
                Grid.SetColumn(barElement, bar.StartColumn);
                Grid.SetColumnSpan(barElement, bar.ColumnSpan);
                overlay.Children.Add(barElement);
            }

            Grid.SetRow(overlay, 0);
            Grid.SetColumn(overlay, 0);
            Grid.SetColumnSpan(overlay, 7);
            weekGrid.Children.Add(overlay);
            return weekGrid;
        }

        void AppendWeeks(int startWeekIndex, int weekCount, Dictionary<DateTime, List<CalendarEntry>> datedMap)
        {
            var scale = GetUiScale();
            var headerHeight = Math.Round(21 * scale);
            var laneHeight = Math.Round(15 * scale);
            var laneStride = laneHeight + Math.Round(2 * scale);
            var maxLanes = Math.Clamp((int)Math.Floor((rowHeight - headerHeight - 22 * scale) / laneStride), 0, 3);

            for (var w = 0; w < weekCount; w++)
            {
                var weekStartDate = _monthGridStart.AddDays((startWeekIndex + w) * 7);
                monthGrid.Children.Add(BuildWeekRow(weekStartDate, datedMap, scale, headerHeight, laneHeight, laneStride, maxLanes));
            }
        }

        void PrependWeeks(int weekCount, Dictionary<DateTime, List<CalendarEntry>> datedMap)
        {
            var scale = GetUiScale();
            var headerHeight = Math.Round(21 * scale);
            var laneHeight = Math.Round(15 * scale);
            var laneStride = laneHeight + Math.Round(2 * scale);
            var maxLanes = Math.Clamp((int)Math.Floor((rowHeight - headerHeight - 22 * scale) / laneStride), 0, 3);

            for (var w = 0; w < weekCount; w++)
            {
                var weekStartDate = _monthGridStart.AddDays(w * 7);
                monthGrid.Children.Insert(w, BuildWeekRow(weekStartDate, datedMap, scale, headerHeight, laneHeight, laneStride, maxLanes));
            }
        }

        var watermarkLayer = new Grid { IsHitTestVisible = false };

        void RebuildMonthWatermarks()
        {
            watermarkLayer.Children.Clear();
            if ((_settings?.Current.CalendarScrollMonthHintMode ?? 1) < 2)
            {
                return;
            }

            // 按每行周四归属的年月，算出每个月覆盖的起止行，把大数字直接印在各自月份的网格底层。
            var spans = new Dictionary<(int Year, int Month), (int First, int Last)>();
            for (var w = 0; w < _monthLoadedWeeks; w++)
            {
                var rep = _monthGridStart.AddDays(w * 7 + 3);
                var key = (rep.Year, rep.Month);
                if (spans.TryGetValue(key, out var span))
                {
                    spans[key] = (span.First, w);
                }
                else
                {
                    spans[key] = (w, w);
                }
            }

            var textBrush = (Brush)Application.Current.Resources["TextPrimaryBrush"];
            foreach (var ((year, month), (first, last)) in spans)
            {
                var top = first * _monthRowStride;
                var height = Math.Max(rowHeight, (last - first + 1) * _monthRowStride - rowSpacing);
                var box = new Grid
                {
                    Height = height,
                    Margin = new Thickness(0, top, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsHitTestVisible = false,
                };
                var label = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.09,
                    Spacing = -14,
                    IsHitTestVisible = false,
                };
                label.Children.Add(new TextBlock
                {
                    Text = $"{month}",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 128,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = textBrush,
                });
                label.Children.Add(new TextBlock
                {
                    Text = $"{year}",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 22,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = textBrush,
                });
                box.Children.Add(label);
                watermarkLayer.Children.Add(box);
            }
        }

        AppendWeeks(0, _monthLoadedWeeks, dated);
        RebuildMonthWatermarks();

        var monthScrollRoot = new Grid();
        monthScrollRoot.Children.Add(watermarkLayer);
        monthScrollRoot.Children.Add(monthGrid);

        var scroll = new ScrollViewer
        {
            // 不显示滚动条：格子和左右边距对称，滚动仍可用（滚轮/触控）。
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            // ScrollViewer 的 ZoomMode 默认是 Enabled，Ctrl+滚轮或触控板双指会整块放大，
            // 看着就像字号忽大忽小；日历只需要滚动，不需要缩放。
            ZoomMode = ZoomMode.Disabled,
            Content = monthScrollRoot,
        };
        _activeScroll = scroll;
        _activeScrollReady = false;

        var targetWeek = WeekStart(_month);
        var targetRow = Math.Clamp((int)Math.Round((targetWeek - _monthGridStart).TotalDays / 7.0), 0, Math.Max(0, _monthLoadedWeeks - 6));
        // Keep the same week (and fractional position within it) when row heights change.
        var initialOffset = _restoreScrollOffset is { } savedOffset && oldRowStride > 0
            ? savedOffset / oldRowStride * _monthRowStride
            : targetRow * _monthRowStride;
        var selectedRow = (int)((WeekStart(_selected) - _monthGridStart).TotalDays / 7);
        var revealSelection = keepSelectionVisible && _pendingJumpDate is null &&
            selectedRow >= 0 && selectedRow < _monthLoadedWeeks;
        var selectedRowTop = selectedRow * _monthRowStride;
        _restoreScrollOffset = null;

        var initialApplied = false;
        var extendQueued = false;

        scroll.LayoutUpdated += (_, _) =>
        {
            if (initialApplied || !ReferenceEquals(_activeScroll, scroll) ||
                scroll.ExtentHeight <= 0 || scroll.ViewportHeight <= 0)
            {
                return;
            }

            initialApplied = true;
            _suppressScrollSync = true;
            var offset = revealSelection
                ? OffsetToReveal(initialOffset, selectedRowTop, rowHeight, scroll.ViewportHeight)
                : initialOffset;
            scroll.ChangeView(null, Math.Clamp(offset, 0, scroll.ScrollableHeight), null, true);
            DispatcherQueue.TryEnqueue(() =>
            {
                _suppressScrollSync = false;
                if (ReferenceEquals(_activeScroll, scroll))
                {
                    _activeScrollReady = true;
                }
            });
        };

        scroll.ViewChanged += (_, args) =>
        {
            if (!initialApplied || _suppressScrollSync || _monthRowStride <= 0 || !ReferenceEquals(_activeScroll, scroll))
            {
                return;
            }

            var centerRow = Math.Clamp(
                (int)Math.Floor((scroll.VerticalOffset + scroll.ViewportHeight * 0.45) / _monthRowStride),
                0,
                Math.Max(0, _monthLoadedWeeks - 1));
            var centerDate = _monthGridStart.AddDays(centerRow * 7 + 3);
            var visibleMonth = new DateTime(centerDate.Year, centerDate.Month, 1);
            if (visibleMonth != _month)
            {
                _month = visibleMonth;
                MonthTitle.Text = FormatHeaderTitle();
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MonthTitle, MonthTitle.Text);
                UpdateSelectionVisuals();
                // 滚到已同步窗口之外时防抖触发动态补拉，不要求用户手动点同步。
                if (_syncedRangeEnd == DateTime.MinValue ||
                    _month < _syncedRangeStart.AddMonths(1) ||
                    _month >= _syncedRangeEnd.AddMonths(-1))
                {
                    ScheduleScrollSync();
                }
            }

            ShowScrollMonthHint();

            if (args.IsIntermediate || extendQueued)
            {
                return;
            }

            if (scroll.ScrollableHeight - scroll.VerticalOffset < _monthRowStride * 2.5)
            {
                extendQueued = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    extendQueued = false;
                    if (!ReferenceEquals(_activeScroll, scroll) || _viewMode != CalendarViewMode.Month)
                    {
                        return;
                    }

                    var startIdx = _monthLoadedWeeks;
                    _monthLoadedWeeks += 6;
                    // 新加的这 6 周在原来的事件窗口之外，不重取的话滚下去就是一片空白。
                    LoadCachedEvents();
                    var currentDated = BuildDatedLookup();
                    AppendWeeks(startIdx, 6, currentDated);
                    RebuildMonthWatermarks();
                    UpdateSelectionVisuals();
                });
                return;
            }

            if (scroll.VerticalOffset < _monthRowStride * 2.5)
            {
                extendQueued = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    extendQueued = false;
                    if (!ReferenceEquals(_activeScroll, scroll) || _viewMode != CalendarViewMode.Month)
                    {
                        return;
                    }

                    var oldOffset = scroll.VerticalOffset;
                    _monthGridStart = _monthGridStart.AddDays(-42);
                    _monthLoadedWeeks += 6;
                    LoadCachedEvents();
                    var currentDated = BuildDatedLookup();
                    PrependWeeks(6, currentDated);
                    RebuildMonthWatermarks();
                    UpdateSelectionVisuals();
                    _suppressScrollSync = true;
                    scroll.ChangeView(null, oldOffset + 6 * _monthRowStride, null, disableAnimation: true);
                    _suppressScrollSync = false;
                });
            }
        };

        DaysGrid.Children.Add(scroll);
    }

    private Dictionary<DateTime, List<CalendarEntry>> BuildDatedLookup() =>
        BuildEntries()
            .Where(entry => entry.DueAt is not null)
            .GroupBy(entry => entry.DueAt!.Value.Date)
            .ToDictionary(group => group.Key, group => group
                .OrderBy(entry => entry.DueAt)
                .ThenBy(entry => entry.Title)
                .ToList());

    private static double OffsetToReveal(double offset, double top, double height, double viewport)
    {
        // If a card is taller than the viewport, keep at least its date header visible.
        var visibleHeight = Math.Min(height, viewport);
        return Math.Clamp(offset, top - (viewport - visibleHeight), top);
    }

    private void BuildDayAgendaCells(Dictionary<DateTime, List<CalendarEntry>> dated, bool keepSelectionVisible)
    {
        DaysGrid.Children.Clear();
        DaysGrid.RowDefinitions.Clear();
        DaysGrid.ColumnDefinitions.Clear();
        _cells.Clear();

        DaysGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        DaysGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var scale = GetUiScale();
        var keepExistingBuffer = _pendingJumpDate is null
            && _builtViewMode == CalendarViewMode.Day
            && _streamCount >= 21
            && _selected >= _streamStart.AddDays(7)
            && _selected <= _streamStart.AddDays(_streamCount - 8);

        if (!keepExistingBuffer)
        {
            var anchor = _pendingJumpDate ?? _selected;
            _streamStart = WeekStart(anchor).AddDays(-14);
            _streamCount = 35;
        }

        var stream = new StackPanel
        {
            Spacing = Math.Round(6 * scale),
            Padding = new Thickness(8, 0, 8, 0),
        };

        var weekdayNames = new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
        var dateColWidth = Math.Round(96 * scale);

        Border CreateWeekDayCard(DateTime date, Dictionary<DateTime, List<CalendarEntry>> datedMap)
        {
            var entries = datedMap.TryGetValue(date, out var items) ? items : null;
            var isSelected = date == _selected;
            var isToday = date == DateTime.Today;
            var dayOfWeekIdx = ((int)date.DayOfWeek + 6) % 7;

            var rowGrid = new Grid { ColumnSpacing = Math.Round(10 * scale) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(dateColWidth) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dateStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = Math.Round(6 * scale),
                VerticalAlignment = entries is { Count: > 0 } ? VerticalAlignment.Top : VerticalAlignment.Center,
                Margin = entries is { Count: > 0 } ? new Thickness(0, 4, 0, 0) : new Thickness(0),
            };

            var dateText = new TextBlock
            {
                Text = $"{date:M/d}",
                FontSize = Math.Round(12 * scale * CalendarFontFactor(), 1),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = isToday
                    ? new SolidColorBrush(Colors.White)
                    : (Brush)Application.Current.Resources["TextPrimaryBrush"],
            };

            if (isToday)
            {
                var pill = new Grid();
                pill.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    RadiusX = 10,
                    RadiusY = 10,
                    Fill = (Brush)Application.Current.Resources["AccentBrush"],
                });
                dateText.Margin = new Thickness(7, 2, 7, 2);
                pill.Children.Add(dateText);
                dateStack.Children.Add(pill);
            }
            else
            {
                dateStack.Children.Add(dateText);
            }

            dateStack.Children.Add(new TextBlock
            {
                Text = weekdayNames[dayOfWeekIdx],
                FontSize = Math.Round(11 * scale * CalendarFontFactor(), 1),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources[dayOfWeekIdx >= 5 ? "TextMutedBrush" : "TextSecondaryBrush"],
            });

            rowGrid.Children.Add(dateStack);

            var dayEvents = _events
                .Where(evt =>
                {
                    var start = evt.StartAt.Date;
                    var end = (evt.EndAt ?? evt.StartAt).Date;
                    if (evt.IsAllDay && end <= start)
                    {
                        end = start;
                    }

                    return date >= start && date <= end;
                })
                .ToList();

            if (entries is { Count: > 0 } || dayEvents.Count > 0)
            {
                var itemsPanel = new StackPanel { Spacing = Math.Round(4 * scale) };
                foreach (var dayEvent in dayEvents)
                {
                    itemsPanel.Children.Add(BuildDayEventCard(dayEvent, scale, showCalendarIcon: true, anchorDate: date));
                }

                foreach (var entry in entries ?? new List<CalendarEntry>())
                {
                    itemsPanel.Children.Add(BuildDayEntryCard(entry, scale, compact: true));
                }

                Grid.SetColumn(itemsPanel, 1);
                rowGrid.Children.Add(itemsPanel);
            }
            else
            {
                var emptyText = new TextBlock
                {
                    Text = "无安排",
                    FontSize = Math.Round(11 * scale * CalendarFontFactor(), 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.55,
                    Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
                };
                Grid.SetColumn(emptyText, 1);
                rowGrid.Children.Add(emptyText);
            }

            var quickAddBtn = new Button
            {
                Width = 22,
                Height = 22,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                VerticalAlignment = entries is { Count: > 0 } ? VerticalAlignment.Top : VerticalAlignment.Center,
                Opacity = 0,
                IsHitTestVisible = false,
                Style = (Style)Application.Current.Resources["FlatIconButtonStyle"],
                Content = new FontIcon { Glyph = "\uE710", FontSize = 10 },
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(quickAddBtn, "在此日期新建");
            var quickFlyout = new MenuFlyout();
            AppendCreateItems(quickFlyout, date);
            quickAddBtn.Flyout = quickFlyout;
            Grid.SetColumn(quickAddBtn, 2);
            rowGrid.Children.Add(quickAddBtn);

            // 日视图每一行不再套一层卡片：透明容器只负责命中与拖放，
            // 只有选中/今天才给一点底色，其余日子直接贴着背景排。
            var rowCard = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, Math.Round(7 * scale), 10, Math.Round(7 * scale)),
                Margin = dayOfWeekIdx == 0 ? new Thickness(0, 6, 0, 0) : new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = GetDayRowBackground(isSelected),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                Child = rowGrid,
                AllowDrop = true,
            };
            AttachCellInteractions(rowCard, date, selectable: true);
            rowCard.PointerEntered += (_, _) =>
            {
                quickAddBtn.Opacity = 1;
                quickAddBtn.IsHitTestVisible = true;
            };
            rowCard.PointerExited += (_, _) =>
            {
                quickAddBtn.Opacity = 0;
                quickAddBtn.IsHitTestVisible = false;
            };
            return rowCard;
        }

        Border? scrollTarget = null;
        var targetDate = (_pendingJumpDate ?? _selected).Date;
        for (var i = 0; i < _streamCount; i++)
        {
            var date = _streamStart.AddDays(i);
            var card = CreateWeekDayCard(date, dated);
            stream.Children.Add(card);
            _cells.Add((date, card, true));
            if (date == targetDate)
            {
                scrollTarget = card;
            }
        }

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            ZoomMode = ZoomMode.Disabled,
            Content = stream,
        };
        _activeScroll = scroll;
        _activeScrollReady = false;
        var savedOffset = _restoreScrollOffset;
        _restoreScrollOffset = null;

        var initialApplied = false;
        var extendQueued = false;

        scroll.LayoutUpdated += (_, _) =>
        {
            if (initialApplied || !ReferenceEquals(_activeScroll, scroll) ||
                scroll.ExtentHeight <= 0 || scroll.ViewportHeight <= 0)
            {
                return;
            }

            initialApplied = true;
            _suppressScrollSync = true;
            if (scrollTarget is not null && (keepSelectionVisible || savedOffset is null))
            {
                var pt = scrollTarget.TransformToVisual(stream).TransformPoint(new Windows.Foundation.Point(0, 0));
                var targetOffset = savedOffset is { } previous
                    ? OffsetToReveal(previous, pt.Y, scrollTarget.ActualHeight, scroll.ViewportHeight)
                    : pt.Y;
                scroll.ChangeView(null, Math.Clamp(targetOffset, 0, scroll.ScrollableHeight), null, true);
            }
            else if (savedOffset is { } offset)
            {
                scroll.ChangeView(null, Math.Clamp(offset, 0, scroll.ScrollableHeight), null, true);
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                _suppressScrollSync = false;
                if (ReferenceEquals(_activeScroll, scroll))
                {
                    _activeScrollReady = true;
                }
            });
        };

        scroll.ViewChanged += (_, args) =>
        {
            if (!initialApplied || _suppressScrollSync || _cells.Count == 0 || !ReferenceEquals(_activeScroll, scroll))
            {
                return;
            }

            var probeY = scroll.VerticalOffset + 24;
            foreach (var (d, card, _) in _cells)
            {
                var pos = card.TransformToVisual(stream).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (pos.Y + card.ActualHeight >= probeY)
                {
                    var weekText = FormatWeekTitle(WeekStart(d));
                    if (MonthTitle.Text != weekText)
                    {
                        MonthTitle.Text = weekText;
                        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MonthTitle, weekText);
                    }

                    break;
                }
            }

            if (args.IsIntermediate || extendQueued)
            {
                return;
            }

            if (scroll.ScrollableHeight - scroll.VerticalOffset < 180)
            {
                extendQueued = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    extendQueued = false;
                    if (!ReferenceEquals(_activeScroll, scroll) || _viewMode != CalendarViewMode.Day)
                    {
                        return;
                    }

                    var currentDated = BuildDatedLookup();
                    var appendStart = _streamStart.AddDays(_streamCount);
                    _streamCount += 14;
                    for (var i = 0; i < 14; i++)
                    {
                        var date = appendStart.AddDays(i);
                        var card = CreateWeekDayCard(date, currentDated);
                        stream.Children.Add(card);
                        _cells.Add((date, card, true));
                    }
                });
                return;
            }

            if (scroll.VerticalOffset < 180)
            {
                extendQueued = true;
                var oldOffset = scroll.VerticalOffset;
                DispatcherQueue.TryEnqueue(() =>
                {
                    extendQueued = false;
                    if (!ReferenceEquals(_activeScroll, scroll) || _viewMode != CalendarViewMode.Day)
                    {
                        return;
                    }

                    var oldHeight = stream.ActualHeight;
                    var currentDated = BuildDatedLookup();
                    _streamStart = _streamStart.AddDays(-14);
                    _streamCount += 14;
                    for (var i = 13; i >= 0; i--)
                    {
                        var date = _streamStart.AddDays(i);
                        var card = CreateWeekDayCard(date, currentDated);
                        stream.Children.Insert(0, card);
                        _cells.Insert(0, (date, card, true));
                    }

                    scroll.UpdateLayout();
                    var deltaHeight = stream.ActualHeight - oldHeight;
                    if (deltaHeight > 0)
                    {
                        _suppressScrollSync = true;
                        scroll.ChangeView(null, oldOffset + deltaHeight, null, true);
                        DispatcherQueue.TryEnqueue(() => _suppressScrollSync = false);
                    }
                });
            }
        };

        DaysGrid.Children.Add(scroll);
    }

    /// <summary>日视图里的一条日程：左侧日历色竖条 + 标题 + 时间段，单击看详情。</summary>
    private UIElement BuildDayEventCard(
        CalendarEvent evt, double scale, bool showCalendarIcon = false, DateTime? anchorDate = null)
    {
        var color = ParseCalendarColor(evt.Color);
        var padY = Math.Round((showCalendarIcon ? 6 : 5.5) * scale);

        // 侧栏行与待办行共用 20px 图标位 + 8px 间距 + 3px 色条，标题左缘才能严格对齐。
        var spacing = showCalendarIcon ? 8 : Math.Round(8 * scale);
        var grid = new Grid { ColumnSpacing = spacing };
        if (showCalendarIcon)
        {
            // 图标位与待办圆圈同宽（20px），保证两类条目的标题左缘对齐。
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        }

        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var column = 0;
        if (showCalendarIcon)
        {
            grid.Children.Add(new FontIcon
            {
                Glyph = "\uE787",
                FontSize = Math.Round(12 * scale * CalendarFontFactor(), 1),
                Width = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(color),
            });
            column = 1;
        }

        var bar = new Border
        {
            Width = showCalendarIcon ? 3 : Math.Max(3, Math.Round(3 * scale)),
            CornerRadius = new CornerRadius(1.5),
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(color),
        };
        Grid.SetColumn(bar, column);
        grid.Children.Add(bar);

        var title = new TextBlock
        {
            Text = evt.Summary,
            FontSize = Math.Round((showCalendarIcon ? 12 : 11.5) * scale * CalendarFontFactor(), 1),
            MaxLines = 1,
            TextTrimming = TextTrimming.Clip,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
        };
        EnableTitleDoubleClick(title, () => EditEventAsync(evt));
        Grid.SetColumn(title, column + 1);
        grid.Children.Add(title);

        // 时间放右侧，与待办行的 HH:mm 列对齐。
        var time = new TextBlock
        {
            Text = evt.IsAllDay ? "全天" : evt.StartAt.ToString("HH:mm"),
            FontSize = Math.Round(11 * scale * CalendarFontFactor(), 1),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
        };
        Grid.SetColumn(time, column + 2);
        grid.Children.Add(time);

        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, padY, 8, padY),
            Background = new SolidColorBrush(Color.FromArgb(0x22, color.R, color.G, color.B)),
            CanDrag = true,
        };
        card.Child = grid;
        card.DragStarting += (_, args) =>
        {
            _draggedEntry = null;
            _draggedEvent = evt;
            _draggedEventDate = anchorDate;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        card.DropCompleted += (_, _) => _draggedEvent = null;
        ToolTipService.SetToolTip(card, FormatEventTooltip(evt));
        AttachEventContextFlyout(card, evt, () => anchorDate);
        card.Tapped += async (_, args) =>
        {
            args.Handled = true;
            await ShowEventPreviewAsync(evt);
        };
        return card;
    }

    private UIElement BuildDayEntryCard(CalendarEntry entry, double scale, bool compact = false)
    {        var padY = Math.Round((compact ? 5.5 : 8) * scale);
        var padX = compact ? 8 : 10;
        var row = new Grid
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(padX, padY, padX, padY),
            Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"],
            CanDrag = true,
        };
        row.Tapped += async (_, args) =>
        {
            args.Handled = true;
            await ShowItemPreviewAsync(entry);
        };
        row.PointerEntered += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["HoverBrush"];
        row.PointerExited += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"];
        row.DragStarting += (_, args) =>
        {
            _draggedEntry = entry;
            _draggedEvent = null;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        row.DropCompleted += (_, _) => _draggedEntry = null;
        AttachEntryContextFlyout(row, entry);

        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 勾选圈占满 20px 图标位，与日程行的日历图标同列同宽。
        var check = new CheckBox
        {
            IsChecked = entry.IsDone,
            Style = (Style)Application.Current.Resources["TodoCompletionCheckBoxStyle"],
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, "标记完成");
        check.Tapped += (_, args) => args.Handled = true;
        check.Click += async (_, _) =>
        {
            if (_viewModel is null)
            {
                return;
            }

            var done = check.IsChecked == true;
            if (entry.Subtask is { } subtask)
            {
                _viewModel.SetSubtaskDone(entry.Parent, subtask, done);
                Refresh();
                if (done && !_previewOpen && !entry.Parent.IsDone &&
                    entry.Parent.Subtasks.Count > 0 && entry.Parent.Subtasks.All(s => s.IsDone))
                {
                    await PromptCompleteParentAsync(entry.Parent);
                }
            }
            else
            {
                _viewModel.SetDone(entry.Parent, done);
                Refresh();
            }
        };
        content.Children.Add(check);

        // 竖线：与日程行的色条同一列、同一宽度，文字左缘才能对齐。
        var bar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(1.5),
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(TagColor(entry.TagIndex)),
        };
        Grid.SetColumn(bar, 1);
        content.Children.Add(bar);

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var title = new TextBlock
        {
            Text = entry.Title,
            FontSize = Math.Round(12 * scale * CalendarFontFactor(), 1),
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.Clip,
            Foreground = (Brush)Application.Current.Resources[entry.IsDone ? "TextMutedBrush" : "TextPrimaryBrush"],
            TextDecorations = entry.IsDone
                ? Windows.UI.Text.TextDecorations.Strikethrough
                : Windows.UI.Text.TextDecorations.None,
        };
        EnableEntryTitleEditing(title, entry);
        textStack.Children.Add(title);

        if (entry.Subtask is not null)
        {
            textStack.Children.Add(new TextBlock
            {
                Text = $"\u21B3 {entry.Parent.Title}",
                FontSize = Math.Round(10.5 * scale * CalendarFontFactor(), 1),
                MaxLines = 1,
                TextTrimming = TextTrimming.Clip,
                Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
            });
        }

        var note = entry.Subtask?.Note ?? entry.Parent.Note;
        if (!string.IsNullOrWhiteSpace(note))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = Math.Round(10.5 * scale * CalendarFontFactor(), 1),
                MaxLines = 1,
                TextTrimming = TextTrimming.Clip,
                Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
            });
        }

        Grid.SetColumn(textStack, 2);
        content.Children.Add(textStack);

        var time = new TextBlock
        {
            Text = entry.DueAt?.ToString("HH:mm") ?? string.Empty,
            FontSize = Math.Round(11.5 * scale, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources[entry.IsOverdue ? "OverdueBrush" : "TextMutedBrush"],
        };
        Grid.SetColumn(time, 3);
        content.Children.Add(time);

        row.Children.Add(content);
        return row;
    }

    private async Task PromptCompleteParentAsync(TodoItem parent)
    {
        if (Root.XamlRoot is null || _viewModel is null || _previewOpen ||
            _settings?.Current.PromptToCompleteParentTask != true)
        {
            return;
        }

        _previewOpen = true;
        try
        {
            var dialog = CreateEntryDialog(
                "子任务已全部完成",
                $"「{parent.Title}」的子任务已全部完成，是否同时完成主任务？",
                "完成主任务");
            dialog.CloseButtonText = "暂不";

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                _viewModel.SetDone(parent, true);
                Refresh();
            }
        }
        finally
        {
            _previewOpen = false;
        }
    }

    private Border BuildCell(DateTime date, List<CalendarEntry>? entries, double cellHeight,
        double barsTop = 0, List<CalendarEvent>? timedEvents = null)
    {
        var scale = GetUiScale();
        var inMonth = date.Month == _month.Month;
        var isSelected = date == _selected;
        var isToday = date == DateTime.Today;

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 每条约 18 高：容量按格子实际高度算，上限随高度放开，
        // 否则窗口放大后格子很空、条目却被折成「+N」。
        var maxChips = Math.Clamp(
            (int)Math.Floor((cellHeight - 24 * scale - barsTop) / (18 * scale)), 0, 40);

        var dayHeader = new Grid();
        dayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dayHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dayText = date.Day == 1 ? $"{date.Month}/1" : date.Day.ToString();
        var dayNumberText = new TextBlock
        {
            Text = dayText,
            FontSize = Math.Round(10.5 * scale, 1),
            Margin = new Thickness(2, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = isToday
                ? (Brush)Application.Current.Resources["AccentBrush"]
                : (Brush)Application.Current.Resources[inMonth ? "TextPrimaryBrush" : "TextMutedBrush"],
            FontWeight = isToday
                ? Microsoft.UI.Text.FontWeights.Bold
                : isSelected
                    ? Microsoft.UI.Text.FontWeights.SemiBold
                    : Microsoft.UI.Text.FontWeights.Normal,
        };

        if (isToday)
        {
            // 用「主题色加粗数字 + 今天」标识当前日期，与普通日期同高，不占额外空间也不贴边。
            var todayRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = Math.Round(4 * scale),
                VerticalAlignment = VerticalAlignment.Center,
            };
            todayRow.Children.Add(dayNumberText);
            todayRow.Children.Add(new TextBlock
            {
                Text = "今天",
                FontSize = Math.Round(9.5 * scale, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["AccentBrush"],
                Opacity = 0.85,
            });
            dayHeader.Children.Add(todayRow);
        }
        else
        {
            dayHeader.Children.Add(dayNumberText);
        }

        var chipCount = (entries?.Count ?? 0) + (timedEvents?.Count ?? 0);
        if (chipCount > maxChips)
        {
            var moreBadge = new TextBlock
            {
                Text = $"+{chipCount - maxChips}",
                FontSize = Math.Round(9 * scale, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
            };
            Grid.SetColumn(moreBadge, 1);
            dayHeader.Children.Add(moreBadge);
        }

        content.Children.Add(dayHeader);

        if ((entries is { Count: > 0 }) || (timedEvents is { Count: > 0 }))
        {
            var chips = new StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(0, Math.Round(3 * scale) + barsTop, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetRow(chips, 1);

            // 定时日程在上、待办在下，各自按时间排序。
            var shown = 0;
            foreach (var timed in (timedEvents ?? new List<CalendarEvent>()).OrderBy(e => e.StartAt))
            {
                if (shown++ >= maxChips)
                {
                    break;
                }

                chips.Children.Add(BuildEventChip(timed, scale, date));
            }

            foreach (var entry in entries ?? new List<CalendarEntry>())
            {
                if (shown++ >= maxChips)
                {
                    break;
                }

                chips.Children.Add(BuildChip(entry, scale));
            }

            content.Children.Add(chips);
        }

        var cell = new Border
        {
            CornerRadius = new CornerRadius(6),
            // BorderThickness + Padding 恒为 (6,5,6,5)，切换选中态时不抖动，也不浪费垂直空间。
            Padding = isSelected ? new Thickness(4, 3, 4, 3) : new Thickness(5, 4, 5, 4),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Background = GetCellBackground(isSelected, inMonth),
            BorderBrush = GetCellBorderBrush(isSelected),
            Opacity = inMonth || isSelected ? 1 : 0.62,
            Child = content,
            AllowDrop = true,
        };

        AttachCellInteractions(cell, date, selectable: true);
        return cell;
    }

    /// <summary>
    /// 画一条跨日事件色条。首尾是否圆角取决于它在整段里是否真的起点/终点，
    /// 这样跨周时左右会顶到格子边缘，看起来是连续的一条。
    /// </summary>
    private Border BuildEventBar(EventBar bar, double laneHeight, double scale, DateTime weekStartDate)
    {
        var color = ParseCalendarColor(bar.Event.Color);

        // 苹果原色饱和度高，整块铺满很刺眼。做法与系统日历一致：
        // 底色用低透明度同色，左侧一条实色竖线，文字用近前景色。
        var dark = _settings is null || Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var fill = Color.FromArgb(dark ? (byte)0x2E : (byte)0x24, color.R, color.G, color.B);
        var stripe = Color.FromArgb(0xFF,
            (byte)(color.R * 0.72 + (dark ? 0 : 40)),
            (byte)(color.G * 0.72 + (dark ? 0 : 40)),
            (byte)(color.B * 0.72 + (dark ? 0 : 40)));

        var text = new TextBlock
        {
            Text = bar.Event.Summary,
            FontSize = Math.Round(9.5 * scale * CalendarFontFactor(), 1),
            MaxLines = 1,
            TextTrimming = TextTrimming.Clip,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
        };

        // 与待办 chip、单日日程 chip 共用同一套左缘度量：
        // 格子内容左缘 → 3px 内边距 → 2.5px 竖线 → 4px 间距 → 正文，三者严格重合。
        var gap = Math.Round(GridEventGap * scale);
        var stripeWidth = Math.Max(2, Math.Round(GridEventStripeWidth * scale));
        var stripeHeight = Math.Max(6, laneHeight - Math.Round(4 * scale));

        var stripeBar = new Border
        {
            Width = stripeWidth,
            Height = stripeHeight,
            CornerRadius = new CornerRadius(stripeWidth / 2),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(color),
        };

        var content = new Grid { ColumnSpacing = gap };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(stripeBar);
        EnableTitleDoubleClick(text, () => EditEventAsync(bar.Event));
        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        var radius = Math.Min(4, Math.Round(laneHeight / 4));
        var pill = new Border
        {
            Height = laneHeight,
            CornerRadius = new CornerRadius(radius),
            Padding = new Thickness(Math.Round(3 * scale), 0, Math.Round(3 * scale), 0),
            // 左缘 6 = 格子内边距 5 + 边框 1，与单日 chip 左缘重合；
            // 在本格结束的色条右缘同样留 6，尾部才能与单日 chip 的圆角右缘对齐。
            Margin = new Thickness(6, 0, bar.RoundedEnd ? 6 : 0, 0),
            Background = new SolidColorBrush(fill),
            Child = content,
            CanDrag = true,
        };
        ToolTipService.SetToolTip(pill, FormatEventTooltip(bar.Event));

        // 记录右键落点在色条内的横向位置，用来判断点的是哪一列。
        var barTapX = -1.0;
        pill.RightTapped += (_, args) => barTapX = args.GetPosition(pill).X;
        AttachEventContextFlyout(
            pill, bar.Event, () => ResolveBarDate(barTapX, pill.ActualWidth, bar, weekStartDate));

        // 跨日色条也能拖：拖起时用「按下那一列」当锚点日期，
        // 拖到倒数日框就按那天建倒数日，拖到别的格子就整体平移。
        var barPressX = -1.0;
        pill.PointerPressed += (_, args) => barPressX = args.GetCurrentPoint(pill).Position.X;
        pill.DragStarting += (_, args) =>
        {
            _draggedEntry = null;
            _draggedEvent = bar.Event;
            _draggedEventDate = ResolveBarDate(barPressX, pill.ActualWidth, bar, weekStartDate);
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        pill.DropCompleted += (_, _) => _draggedEvent = null;

        // 色条本身可点击：单击看详情。
        pill.IsHitTestVisible = true;
        pill.Tapped += async (_, args) =>
        {
            args.Handled = true;
            await ShowEventPreviewAsync(bar.Event);
        };
        return pill;
    }

    /// <summary>日程右键菜单：编辑 / 删除，图标与其它菜单保持一致。</summary>
    private void AttachEventContextFlyout(
        FrameworkElement host, CalendarEvent evt, Func<DateTime?>? anchorDate = null)
    {
        var flyout = new MenuFlyout();

        var edit = new MenuFlyoutItem
        {
            Text = "编辑",
            Icon = new FontIcon { Glyph = "" },
        };
        edit.Click += (_, _) => _ = EditEventAsync(evt);
        flyout.Items.Add(edit);

        var countdown = new MenuFlyoutItem
        {
            Text = "创建为倒数日",
            Icon = new FontIcon { Glyph = "\uE916" },
        };
        countdown.Click += (_, _) =>
        {
            // 直接用日程的标题和日期建倒数日，不弹框、也不弹撤销浮窗
            // （倒数日删起来就是右键一下，撤销条反而碍事）。
            // 跨日日程用「用户点的那一天」，而不是日程开始那天。
            if (_countdownStore is null)
            {
                return;
            }

            SetRightPanelCollapsed(false);
            var target = (anchorDate?.Invoke() ?? evt.StartAt).Date;
            _countdownStore.Create(evt.Summary, target);
        };
        flyout.Items.Add(countdown);

        var delete = new MenuFlyoutItem
        {
            Text = "删除",
            Icon = new FontIcon { Glyph = "" },
        };
        delete.Click += (_, _) => _ = DeleteEventAsync(evt);
        flyout.Items.Add(delete);

        host.ContextFlyout = flyout;
    }

    private static string FormatEventTooltip(CalendarEvent evt)
    {
        var header = evt.IsAllDay
            ? evt.StartAt.ToString("M月d日") + "（全天）"
            : evt.StartAt.ToString("M月d日 HH:mm");
        return string.IsNullOrWhiteSpace(evt.Location)
            ? $"{evt.Summary}\n{header}"
            : $"{evt.Summary}\n{header}\n{evt.Location}";
    }

    /// <summary>
    /// 苹果的日历色多数是中等饱和度的亮色（亮黄、亮红），直接压白字看不清。
    /// 按相对亮度决定用深色还是浅色文字，保证在任意日历色上都读得清。
    /// </summary>

    /// <summary>把 #RRGGBBAA（苹果的格式）转成 Color，认不出来就用强调色。</summary>
    private static Color ParseCalendarColor(string value)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                var hex = value.TrimStart('#');
                if (hex.Length == 8)
                {
                    var r = Convert.ToByte(hex[..2], 16);
                    var g = Convert.ToByte(hex.Substring(2, 2), 16);
                    var b = Convert.ToByte(hex.Substring(4, 2), 16);
                    return Color.FromArgb(0xFF, r, g, b);
                }

                if (hex.Length == 6)
                {
                    return Color.FromArgb(0xFF,
                        Convert.ToByte(hex[..2], 16),
                        Convert.ToByte(hex.Substring(2, 2), 16),
                        Convert.ToByte(hex.Substring(4, 2), 16));
                }
            }
        }
        catch
        {
            // 颜色串异常时退回强调色
        }

        return (Application.Current.Resources["AccentBrush"] as SolidColorBrush)?.Color
            ?? Color.FromArgb(0xFF, 0x4D, 0x8F, 0xE3);
    }

    /// <summary>侧栏右键弹出「创建日程 / 创建待办」菜单；条目自身已处理的右键不会冒泡到这里。</summary>
    private void RightPanel_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.Handled || sender is not FrameworkElement anchor)
        {
            return;
        }

        e.Handled = true;
        var flyout = new MenuFlyout();
        AppendCreateItems(flyout, _selected);
        flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = e.GetPosition(anchor),
        });
    }

    /// <summary>「创建日程 / 创建待办」两项，格子右键菜单和日视图加号共用。</summary>
    private void AppendCreateItems(MenuFlyout flyout, DateTime date)
    {
        var createEvent = new MenuFlyoutItem
        {
            Text = "创建日程",
            Icon = new FontIcon { Glyph = "" },
        };
        createEvent.Click += (_, _) =>
        {
            _selected = date;
            UpdateSelectionVisuals();
            _ = CreateEventAsync(date);
        };
        flyout.Items.Add(createEvent);

        var createTodo = new MenuFlyoutItem
        {
            Text = "创建待办",
            Icon = new FontIcon { Glyph = "" },
        };
        createTodo.Click += (_, _) =>
        {
            _selected = date;
            UpdateSelectionVisuals();
            _createRequested?.Invoke(date);
        };
        flyout.Items.Add(createTodo);

    }

    /// <summary>格子右键菜单：新建两项 + 分隔线 + 打开侧栏。</summary>
    private MenuFlyout BuildCellCreateFlyout(DateTime date)
    {
        var flyout = new MenuFlyout();
        AppendCreateItems(flyout, date);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var openDrawer = new MenuFlyoutItem
        {
            Text = "打开侧栏",
            Icon = new FontIcon { Glyph = "" },
        };
        openDrawer.Click += (_, _) =>
        {
            _selected = date;
            UpdateSelectionVisuals();
            SetRightPanelCollapsed(false);
        };
        flyout.Items.Add(openDrawer);

        return flyout;
    }

    /// <summary>
    /// 日视图选中行的底色。不用整块矩形，改成极淡的强调色微光：
    /// 亮度比周围只高一点点，不会像灰白卡片那样跳出来。
    /// </summary>
    private static Brush GetDayRowBackground(bool selected)
    {
        if (!selected)
        {
            return new SolidColorBrush(Colors.Transparent);
        }

        var dark = Application.Current.Resources["TextPrimaryBrush"] is SolidColorBrush primary &&
            primary.Color.R > 0xC0;
        return new SolidColorBrush(dark
            ? Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x0A, 0x00, 0x00, 0x00));
    }

    private bool IsInCurrentScope(DateTime date) =>
        _viewMode != CalendarViewMode.Month || date.Month == _month.Month;

    private DateTime? _rangeDragStart;
    private DateTime? _rangeDragEnd;

    /// <summary>
    /// 判断这次按下是否落在格子里的可拖动条目上（日程色条 / chip / 待办行）。
    /// 是的话就不该启动「拖动框选日期区间新建日程」。
    /// </summary>
    private static bool IsPressInsideDraggableItem(object? originalSource, DependencyObject stopAt)
    {
        var node = originalSource as DependencyObject;
        while (node is not null && !ReferenceEquals(node, stopAt))
        {
            if (node is UIElement { CanDrag: true })
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    private void AttachCellInteractions(Border cell, DateTime date, bool selectable)
    {
        var normalBrush = selectable
            ? GetCellBackground(date == _selected, IsInCurrentScope(date))
            : (Brush)Application.Current.Resources["ItemCardBrush"];

        cell.Tag = date;
        if (selectable)
        {
            cell.PointerPressed += (_, args) =>
            {
                if (_viewMode != CalendarViewMode.Month)
                {
                    return;
                }

                // 按在格子里的条目（日程色条 / 待办 chip）上是要拖条目本身，
                // 不能把它当成「框选多天新建日程」的起点。
                if (IsPressInsideDraggableItem(args.OriginalSource, cell))
                {
                    return;
                }

                if (args.GetCurrentPoint(cell).Properties.IsLeftButtonPressed)
                {
                    _rangeDragStart = date;
                    _rangeDragEnd = date;
                }
            };

            cell.PointerReleased += (_, _) =>
            {
                if (_rangeDragStart is not { } start || _rangeDragEnd is not { } end)
                {
                    return;
                }

                _rangeDragStart = null;
                _rangeDragEnd = null;
                if (start == end)
                {
                    UpdateSelectionVisuals();
                    return;
                }

                var from = start < end ? start : end;
                var to = start < end ? end : start;
                _selected = from;
                UpdateSelectionVisuals();
                // 等本次 PointerReleased 结束、日历窗完成聚焦后再弹新建框，避免新建框被日历窗压到后面。
                DispatcherQueue.TryEnqueue(() => _ = CreateEventAsync(from, to));
            };

            cell.Tapped += (sender, _) =>
            {
                if (sender is not FrameworkElement { Tag: DateTime tapped })
                {
                    return;
                }

                _selected = tapped;

                if (_viewMode == CalendarViewMode.Month &&
                    (tapped.Year != _month.Year || tapped.Month != _month.Month))
                {
                    _month = new DateTime(tapped.Year, tapped.Month, 1);
                    MonthTitle.Text = FormatHeaderTitle();
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MonthTitle, MonthTitle.Text);
                }

                UpdateSelectionVisuals();
                if (!_rightPanelCollapsed)
                {
                    ShowDetailsForSelected();
                }
            };

            cell.ContextFlyout = BuildCellCreateFlyout(date);

            cell.PointerEntered += (_, args) =>
            {
                if (_viewMode == CalendarViewMode.Day)
                {
                    return;
                }

                if (_rangeDragStart is not null)
                {
                    if (args.GetCurrentPoint(cell).Properties.IsLeftButtonPressed)
                    {
                        _rangeDragEnd = date;
                        UpdateSelectionVisuals();
                        return;
                    }

                    // 鼠标在窗口外松开了，清掉残留的框选态。
                    _rangeDragStart = null;
                    _rangeDragEnd = null;
                    UpdateSelectionVisuals();
                }

                cell.Background = (Brush)Application.Current.Resources["HoverBrush"];
            };
            cell.PointerExited += (_, _) =>
            {
                if (_rangeDragStart is not null)
                {
                    return;
                }

                cell.Background = _viewMode == CalendarViewMode.Day
                    ? GetDayRowBackground(date == _selected)
                    : GetCellBackground(date == _selected, IsInCurrentScope(date));
            };
        }

        cell.DragOver += (_, args) =>
        {
            args.AcceptedOperation = args.DataView.Properties.ContainsKey(DragKey)
                ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move
                : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            args.DragUIOverride.IsCaptionVisible = false;
            args.DragUIOverride.IsGlyphVisible = false;
            cell.Background = (Brush)Application.Current.Resources["HoverBrush"];
        };

        cell.DragLeave += (_, _) =>
            cell.Background = selectable
                ? (_viewMode == CalendarViewMode.Day
                    ? GetDayRowBackground(date == _selected)
                    : GetCellBackground(date == _selected, IsInCurrentScope(date)))
                : normalBrush;

        cell.Drop += async (sender, args) =>
        {
            cell.Background = selectable
                ? (_viewMode == CalendarViewMode.Day
                    ? GetDayRowBackground(date == _selected)
                    : GetCellBackground(date == _selected, IsInCurrentScope(date)))
                : normalBrush;
            if (sender is not FrameworkElement { Tag: DateTime target })
            {
                return;
            }

            args.Handled = true;

            // 倒数日拖到某一天：直接改到那天，并做个日期跳动动画。
            if (_draggedCountdownId is { } countdownId)
            {
                _draggedCountdownId = null;
                MoveCountdownToDate(countdownId, target.Date);
                return;
            }

            // 单次日程：按原时长整体平移到目标日期，时间点不变。
            if (_draggedEvent is { } draggedEvent)
            {
                _draggedEvent = null;
                if (draggedEvent.StartAt.Date == target.Date)
                {
                    return;
                }

                await MoveEventToDateAsync(draggedEvent, target.Date);
                return;
            }

            if (_draggedEntry is not { } entry || _viewModel is null)
            {
                return;
            }

            _draggedEntry = null;

            if (entry.Subtask is { } subtask)
            {
                if (subtask.DueAt is null)
                {
                    var dueAt = await PromptForTimeAsync(target);
                    if (dueAt is { } value)
                    {
                        _viewModel.SetSubtaskDue(entry.Parent, subtask, value);
                        Refresh();
                    }

                    return;
                }

                var next = target.Date + subtask.DueAt.Value.TimeOfDay;
                _viewModel.SetSubtaskDue(entry.Parent, subtask, next);
                Refresh();
                return;
            }

            if (entry.Parent.DueAt is null)
            {
                // 没有日期时间：直接弹时间选择器，选好点确定就把日期+时间一起落库。
                var dueAt = await PromptForTimeOnlyAsync(target);
                if (dueAt is { } value)
                {
                    _viewModel.ScheduleAt(entry.Parent, value);
                    Refresh();
                }

                return;
            }

            _rescheduleRequested?.Invoke(entry.Parent, target);
            Refresh();
        };
    }

    /// <summary>把单次日程整体挪到目标日期：起止平移相同天数，保留原时刻与时长。</summary>
    private async Task MoveEventToDateAsync(CalendarEvent evt, DateTime targetDate)
    {
        if (_calendarSync is null || _settings is null)
        {
            return;
        }

        var shift = targetDate.Date - evt.StartAt.Date;
        if (shift == TimeSpan.Zero)
        {
            return;
        }

        var draft = new CalendarSyncService.CalendarEventDraft
        {
            Summary = evt.Summary,
            Start = evt.StartAt + shift,
            End = (evt.EndAt ?? evt.StartAt.AddMinutes(30)) + shift,
            AllDay = evt.IsAllDay,
            Location = evt.Location,
            Notes = evt.Notes,
            Url = evt.Url,
            Categories = evt.Categories,
            Busy = evt.IsBusy,
            Class = evt.Class,
            Priority = evt.Priority,
            RRule = evt.RRule,
        };

        try
        {
            if (!string.IsNullOrEmpty(evt.RRule) || evt.RecurrenceId is not null)
            {
                await _calendarSync.UpdateOccurrenceAsync(evt, draft);
            }
            else
            {
                _calendarSync.UpdateEventDeferred(evt, draft);
            }

            LoadCachedEvents();
            Refresh();
        }
        catch (CalDavPendingException pending)
        {
            LoadCachedEvents();
            Refresh();
            UpdateSyncPendingIndicator(pending.Message);
        }
        catch (CalDavException exception)
        {
            await ShowMessageAsync("移动失败", exception.Message);
        }
    }

    private void UpdateSelectionVisuals()
    {
        var hasDragRange = _rangeDragStart is { } rs && _rangeDragEnd is { } re && rs != re;
        var rangeMin = hasDragRange ? (_rangeDragStart!.Value < _rangeDragEnd!.Value ? _rangeDragStart.Value : _rangeDragEnd.Value) : DateTime.MinValue;
        var rangeMax = hasDragRange ? (_rangeDragStart!.Value < _rangeDragEnd!.Value ? _rangeDragEnd.Value : _rangeDragStart.Value) : DateTime.MinValue;
        SolidColorBrush? rangeFill = null;
        if (hasDragRange && Application.Current.Resources["AccentBrush"] is SolidColorBrush accent)
        {
            var c = accent.Color;
            rangeFill = new SolidColorBrush(Color.FromArgb(0x36, c.R, c.G, c.B));
        }

        foreach (var (date, cell, _) in _cells)
        {
            var inScope = IsInCurrentScope(date);
            var isSelected = date == _selected;
            var inDragRange = hasDragRange && date >= rangeMin && date <= rangeMax;

            // 日视图的行不是卡片：只有选中态给淡底色，不画边框、不改透明度。
            if (_viewMode == CalendarViewMode.Day)
            {
                cell.Background = GetDayRowBackground(isSelected);
                cell.BorderBrush = new SolidColorBrush(Colors.Transparent);
                cell.Opacity = 1;
                continue;
            }

            var highlighted = isSelected || inDragRange;
            cell.Background = inDragRange && rangeFill is not null
                ? rangeFill
                : GetCellBackground(isSelected, inScope);
            cell.BorderBrush = GetCellBorderBrush(highlighted);
            cell.BorderThickness = new Thickness(highlighted ? 2 : 1);
            cell.Padding = highlighted ? new Thickness(4, 3, 4, 3) : new Thickness(5, 4, 5, 4);
            cell.Opacity = inScope || highlighted ? 1 : 0.62;
        }
    }

    private void ShowDetailsForSelected()
    {
        var entries = BuildEntries()
            .Where(entry => entry.DueAt is not null && entry.DueAt.Value.Date == _selected)
            .OrderBy(entry => entry.DueAt)
            .ThenBy(entry => entry.Title)
            .ToList();
        ShowSelectedDay(entries);
    }

    private static Brush GetCellBackground(bool selected, bool inMonth) =>
        (Brush)Application.Current.Resources[
            selected ? "SegmentSelectedBrush" : inMonth ? "ItemCardBrush" : "TransparentBrush"];

    private static Brush GetCellBorderBrush(bool selected)
    {
        if (selected && Application.Current.Resources["AccentBrush"] is SolidColorBrush accent)
        {
            var c = accent.Color;
            return new SolidColorBrush(Color.FromArgb(0xCC, c.R, c.G, c.B));
        }

        // Adjacent-month dates keep an outline too; the cell's existing opacity makes it subtler.
        return (Brush)Application.Current.Resources["LayerStrokeBrush"];
    }

    /// <summary>
    /// 格子里的定时日程：用「淡色填充 + 细圆头色条」的胶囊，和待办的空心圆区分开，
    /// 但仍按时间与待办混排。
    /// </summary>
    private UIElement BuildEventChip(CalendarEvent evt, double scale, DateTime? anchorDate = null)
    {
        var color = ParseCalendarColor(evt.Color);
        var dark = _settings is null || Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var fill = Color.FromArgb(dark ? (byte)0x33 : (byte)0x26, color.R, color.G, color.B);

        var grid = new Grid { ColumnSpacing = Math.Round(GridEventGap * scale) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new Border
        {
            Width = Math.Max(2, Math.Round(GridEventStripeWidth * scale)),
            Margin = new Thickness(0, Math.Round(1.5 * scale), 0, Math.Round(1.5 * scale)),
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(color),
        });

        var title = new TextBlock
        {
            Text = evt.Summary,
            FontSize = Math.Round(9.5 * scale * CalendarFontFactor(), 1),
            MaxLines = 1,
            TextTrimming = TextTrimming.Clip,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
        };
        EnableTitleDoubleClick(title, () => EditEventAsync(evt));
        SetTitleToolTip(title, FormatEventTooltip(evt));
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(4),
            // 左内边距 4 + 色条 + 间距，正好等于待办圆环（色条宽 + 4）占的宽度，
            // 两类条目的文字左缘因此严格重合。
            Padding = new Thickness(4, 1, 3, 1),
            Background = new SolidColorBrush(fill),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CanDrag = true,
            Child = grid,
        };
        chip.DragStarting += (_, args) =>
        {
            _draggedEntry = null;
            _draggedEvent = evt;
            _draggedEventDate = anchorDate;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        chip.DropCompleted += (_, _) => _draggedEvent = null;
        chip.Tapped += async (_, args) =>
        {
            args.Handled = true;
            await ShowEventPreviewAsync(evt);
        };
        AttachEventContextFlyout(chip, evt, () => anchorDate);
        return chip;
    }

    private UIElement BuildChip(CalendarEntry entry, double scale)
    {
        // iOS 日历样式：空心圆 + 文字，没有底色；子任务同样处理，只多缩进一点。
        var tagColor = TagColor(entry.TagIndex);

        var grid = new Grid
        {
            ColumnSpacing = Math.Round(GridEventGap * scale),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 圆环宽度固定取跨日色条槽位，保证三类条目的正文左缘一致。
        var ringSize = Math.Max(6, Math.Round(GridEventStripeWidth * scale) + 4);
        grid.Children.Add(new Border
        {
            Width = ringSize,
            Height = ringSize,
            CornerRadius = new CornerRadius(ringSize / 2),
            BorderThickness = new Thickness(Math.Max(1, Math.Round(1.1 * scale, 1))),
            BorderBrush = new SolidColorBrush(tagColor),
            Background = new SolidColorBrush(Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var title = new TextBlock
        {
            Text = entry.Title,
            FontSize = Math.Round(9.5 * scale * CalendarFontFactor(), 1),
            MaxLines = 1,
            TextTrimming = TextTrimming.Clip,
            TextAlignment = TextAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextDecorations = entry.IsDone ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
        };
        EnableEntryTitleEditing(title, entry);
        SetTitleToolTip(title, entry.FullTitle);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var chip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(0, 1, 2, 1),
            Background = new SolidColorBrush(Colors.Transparent),
            Opacity = entry.IsDone ? 0.55 : 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CanDrag = true,
            Child = grid,
        };
        chip.DragStarting += (_, args) =>
        {
            _draggedEntry = entry;
            _draggedEvent = null;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        chip.DropCompleted += (_, _) => _draggedEntry = null;
        chip.Tapped += async (_, args) =>
        {
            args.Handled = true;
            await ShowItemPreviewAsync(entry);
        };
        AttachEntryContextFlyout(chip, entry);

        return chip;
    }

    /// <summary>
    /// 跨日色条覆盖多列，右键点在哪一列就用那天做日期：
    /// 弹出菜单前记下点击位置，落点按「点在第几列」换算。
    /// </summary>
    private static DateTime ResolveBarDate(
        double localX, double width, EventBar bar, DateTime weekStartDate)
    {
        var span = Math.Max(1, bar.ColumnSpan);
        if (localX < 0 || width <= 0)
        {
            return weekStartDate.AddDays(bar.StartColumn);
        }

        var columnOffset = (int)Math.Floor(localX / (width / span));
        columnOffset = Math.Clamp(columnOffset, 0, span - 1);
        return weekStartDate.AddDays(bar.StartColumn + columnOffset);
    }

    private void AttachEntryContextFlyout(FrameworkElement host, CalendarEntry entry)
    {
        var flyout = new MenuFlyout();

        var edit = new MenuFlyoutItem
        {
            Text = "编辑",
            Icon = new FontIcon { Glyph = "" },
        };
        edit.Click += (_, _) => _editRequested?.Invoke(entry.Parent);
        flyout.Items.Add(edit);

        var delete = new MenuFlyoutItem
        {
            Text = "删除",
            Icon = new FontIcon { Glyph = "" },
        };
        delete.Click += async (_, _) => await DeleteCalendarEntryAsync(entry);
        flyout.Items.Add(delete);

        host.ContextFlyout = flyout;
    }

    private async Task DeleteCalendarEntryAsync(CalendarEntry entry)
    {
        if (Root.XamlRoot is null || _viewModel is null || _previewOpen)
        {
            return;
        }

        _previewOpen = true;
        try
        {
            if (entry.Subtask is { } subtask)
            {
                // 子任务没有撤销路径（重建子任务会丢字段），这一条保留确认框。
                var label = $"{entry.Parent.Title} › {subtask.Title}";
                var dialog = CreateEntryDialog("删除子任务", $"确定删除「{label}」吗？", "删除");
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                _viewModel.DeleteSubtask(entry.Parent, subtask);
            }
            else
            {
                var item = entry.Parent;
                var name = item.Title.Length > 18 ? item.Title[..18] + "…" : item.Title;
                if (_settings?.Current.ConfirmBeforeDelete == true)
                {
                    var dialog = CreateEntryDialog("删除待办", $"确定删除「{name}」吗？", "删除");
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                    {
                        return;
                    }

                    _viewModel.Delete(item);
                }
                else
                {
                    _viewModel.Delete(item);
                    ShowCalendarUndo($"已删除「{name}」", () =>
                    {
                        _viewModel.Restore(new List<TodoItem> { item });
                        Refresh();
                    });
                }
            }

            Refresh();
        }
        finally
        {
            _previewOpen = false;
        }
    }

    private ContentDialog CreateEntryDialog(string title, string message, string primaryText,
        string closeText = "取消")
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = message,
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            DefaultButton = ContentDialogButton.Primary,
        };

        return DialogTheme.Apply(
            dialog,
            Root.RequestedTheme != ElementTheme.Default
                ? Root.RequestedTheme
                : Appearance.ToElementTheme((ThemeMode)(_settings?.Current.ThemeMode ?? 0)),
            CurrentTintMode());
    }

    private static void SetTitleToolTip(DependencyObject target, string title) =>
        ToolTipService.SetToolTip(target, new ToolTip
        {
            Content = new TextBlock
            {
                Text = title,
                MaxWidth = 280,
                TextWrapping = TextWrapping.Wrap,
            },
        });

    private static Color TagColor(int tagIndex)
    {
        if (tagIndex < 0 || tagIndex >= MainViewModel.TagColors.Length)
        {
            return Color.FromArgb(255, 0x8A, 0x8A, 0x92);
        }

        var hex = MainViewModel.TagColors[tagIndex];
        return Color.FromArgb(
            255,
            Convert.ToByte(hex.Substring(1, 2), 16),
            Convert.ToByte(hex.Substring(3, 2), 16),
            Convert.ToByte(hex.Substring(5, 2), 16));
    }

    /// <summary>某天覆盖到的日程（跨日与全天按区间判断）。</summary>
    private IEnumerable<CalendarEvent> EventsForDate(DateTime date) =>
        _events.Where(evt =>
        {
            var start = evt.StartAt.Date;
            var end = (evt.EndAt ?? evt.StartAt).Date;
            if (evt.IsAllDay && end <= start)
            {
                end = start;
            }

            return date >= start && date <= end;
        });

    private void ShowSelectedDay(List<CalendarEntry> entries)
    {
        SelectedDateText.Text = _selected.ToString("M 月 d 日 dddd");
        DetailsPanel.Children.Clear();
        RefreshCountdownPanel();

        var dayEvents = EventsForDate(_selected).ToList();
        if (entries.Count == 0 && dayEvents.Count == 0)
        {
            DetailsPanel.Children.Add(new TextBlock
            {
                Text = "这天没有安排",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
            });
            return;
        }

        var scale = GetUiScale();

        // 日程在上、待办在下，各自按时间排序。
        foreach (var dayEvent in dayEvents.OrderBy(e => e.StartAt))
        {
            DetailsPanel.Children.Add(BuildDayEventCard(dayEvent, scale, showCalendarIcon: true, anchorDate: _selected));
        }

        var parentsDueToday = entries
            .Where(entry => entry.Subtask is null)
            .Select(entry => entry.Parent.Id)
            .ToHashSet();

        foreach (var entry in entries)
        {
            if (entry.Subtask is not null && parentsDueToday.Contains(entry.Parent.Id))
            {
                continue;
            }

            DetailsPanel.Children.Add(BuildDetailRow(entry));

            if (entry.Subtask is null)
            {
                AddSubtaskRows(DetailsPanel, entry.Parent, _selected, undatedOnly: false);
            }
        }
    }

    // ---- 倒数日（日历侧栏下半部分） --------------------------------------------

    private void OnCountdownStoreChanged() =>
        DispatcherQueue.TryEnqueue(RefreshCountdownPanel);

    /// <summary>刷新侧栏下半部分的倒数日列表。</summary>
    private void RefreshCountdownPanel()
    {
        CountdownPanel.Children.Clear();
        if (_countdownStore is null)
        {
            return;
        }

        if (_countdownStore.Items.Count == 0)
        {
            CountdownPanel.Children.Add(new TextBlock
            {
                Text = "还没有倒数日，点右上角 + 新建",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
            });
            return;
        }

        foreach (var item in _countdownStore.Items)
        {
            CountdownPanel.Children.Add(BuildCountdownRow(item));
        }

        PlayCountdownPulseIfNeeded();
    }

    private void NewCountdown_Click(object sender, RoutedEventArgs e) =>
        _ = CreateCountdownAsync(DateTime.Today);

    /// <summary>打开倒数日对话框新建（仅「+」按钮走这里；从日程创建是直接建，不弹框）。</summary>
    private async Task CreateCountdownAsync(DateTime date)
    {
        if (_settings is null || _countdownStore is null)
        {
            return;
        }

        var dialog = new CountdownDialog(_settings, date);
        dialog.ShowOver(HostAppWindow, topmost: IsHostTopmost?.Invoke() == true);
        if (!await dialog.Result || dialog.Result2 is not { } result)
        {
            return;
        }

        _countdownStore.Create(result.Title, result.Date);
    }

    private Grid BuildCountdownRow(Models.CountdownItem item)
    {
        var days = item.DaysFromToday;
        var (prefix, big, suffix) = days switch
        {
            > 0 => ("还有", days.ToString(), "天"),
            0 => (string.Empty, "今天", string.Empty),
            _ => ("已经", Math.Abs(days).ToString(), "天"),
        };
        var accent = days < 0
            ? (Brush)Application.Current.Resources["TextMutedBrush"]
            : (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];

        var row = new Grid
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"],
            ColumnSpacing = 8,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        EnableTitleDoubleClick(title, () => EditCountdownAsync(item));
        info.Children.Add(title);
        info.Children.Add(new TextBlock
        {
            Text = item.TargetDate.ToString("yyyy-MM-dd"),
            FontSize = 10.5,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
        });

        var counter = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
        };

        if (!string.IsNullOrEmpty(prefix))
        {
            counter.Children.Add(new TextBlock
            {
                Text = prefix,
                FontSize = 9.5,
                Foreground = accent,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
            });
        }

        counter.Children.Add(new TextBlock
        {
            Text = big,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Bottom,
        });
        if (!string.IsNullOrEmpty(suffix))
        {
            counter.Children.Add(new TextBlock
            {
                Text = suffix,
                FontSize = 9.5,
                Foreground = accent,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
            });
        }

        Grid.SetColumn(info, 0);
        Grid.SetColumn(counter, 1);
        row.Children.Add(info);
        row.Children.Add(counter);

        // 与日历/待办一致：右键修改、删除；按住可拖动排序。
        row.ContextFlyout = BuildCountdownFlyout(item);
        row.Tag = item.Id;
        row.CanDrag = true;
        row.DragStarting += (_, args) =>
        {
            _draggedEvent = null;
            _draggedEntry = null;
            _draggedCountdownId = item.Id;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        row.DropCompleted += (_, _) => _draggedCountdownId = null;
        row.PointerEntered += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["HoverBrush"];
        row.PointerExited += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"];
        return row;
    }

    private MenuFlyout BuildCountdownFlyout(Models.CountdownItem item)
    {
        var flyout = new MenuFlyout();

        var edit = new MenuFlyoutItem
        {
            Text = "编辑",
            Icon = new FontIcon { Glyph = "\uE70F" },
        };
        edit.Click += (_, _) => _ = EditCountdownAsync(item);
        flyout.Items.Add(edit);

        var delete = new MenuFlyoutItem
        {
            Text = "删除",
            Icon = new FontIcon { Glyph = "\uE74D" },
        };
        delete.Click += async (_, _) => await DeleteCountdownAsync(item);
        flyout.Items.Add(delete);

        return flyout;
    }

    private async Task EditCountdownAsync(Models.CountdownItem item)
    {
        if (_settings is null || _countdownStore is null)
        {
            return;
        }

        var dialog = new CountdownDialog(_settings, item.TargetDate, item);
        dialog.ShowOver(HostAppWindow, topmost: IsHostTopmost?.Invoke() == true);
        if (!await dialog.Result || dialog.Result2 is not { } result)
        {
            return;
        }

        _countdownStore.Update(item.Id, result.Title, result.Date);
    }

    private async Task DeleteCountdownAsync(Models.CountdownItem item)
    {
        if (_settings is null || _countdownStore is null)
        {
            return;
        }

        if (_settings.Current.ConfirmBeforeDelete)
        {
            var dialog = CreateEntryDialog("删除倒数日", $"确定删除「{item.Title}」吗？", "删除");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            _countdownStore.Delete(item.Id);
            return;
        }

        var index = 0;
        for (var i = 0; i < _countdownStore.Items.Count; i++)
        {
            if (_countdownStore.Items[i].Id == item.Id)
            {
                index = i;
                break;
            }
        }

        _countdownStore.Delete(item.Id);
        ShowCalendarUndo($"已删除倒数日「{item.Title}」", () => _countdownStore.Restore(item, index));
    }

    private void MonthView_Click(object sender, RoutedEventArgs e) =>
        SetViewMode(CalendarViewMode.Month);

    private void DayView_Click(object sender, RoutedEventArgs e) =>
        SetViewMode(CalendarViewMode.Day);

    private void SetViewMode(CalendarViewMode mode)
    {
        if (_viewMode == mode)
        {
            return;
        }

        _viewMode = mode;
        if (_settings is not null)
        {
            _settings.Current.CalendarViewMode = (int)mode;
            _settings.Save();
        }

        if (_viewMode != CalendarViewMode.Month &&
            (_selected.Year != _month.Year || _selected.Month != _month.Month))
        {
            var today = DateTime.Today;
            _selected = _month.Year == today.Year && _month.Month == today.Month
                ? today
                : _month;
        }

        _restoreScrollOffset = null;
        _pendingJumpDate = _viewMode == CalendarViewMode.Month ? _month : _selected;
        Refresh();
    }

    private void StepPeriod(int delta, bool animate = true)
    {
        if (_viewMode == CalendarViewMode.Day)
        {
            _selected = _selected.AddDays(delta * 7);
            _month = new DateTime(_selected.Year, _selected.Month, 1);
            var targetWeek = WeekStart(_selected);
            if (TrySmoothScrollToDate(targetWeek, animate))
            {
                MonthTitle.Text = FormatWeekTitle(targetWeek);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MonthTitle, MonthTitle.Text);
                UpdateSelectionVisuals();
                ShowDetailsForSelected();
                return;
            }

            _restoreScrollOffset = null;
            _pendingJumpDate = targetWeek;
            Refresh();
            return;
        }

        _month = _month.AddMonths(delta);
        if (_activeScroll is { } scroll && _monthRowStride > 0)
        {
            var targetWeek = WeekStart(_month);
            var targetRow = (int)Math.Round((targetWeek - _monthGridStart).TotalDays / 7.0);
            if (targetRow >= 0 && targetRow + 5 < _monthLoadedWeeks)
            {
                var targetY = Math.Clamp(targetRow * _monthRowStride, 0, scroll.ScrollableHeight);
                scroll.ChangeView(null, targetY, null, disableAnimation: !animate);
                MonthTitle.Text = FormatHeaderTitle();
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MonthTitle, MonthTitle.Text);
                UpdateSelectionVisuals();
                return;
            }
        }

        _restoreScrollOffset = null;
        _pendingJumpDate = _month;
        Refresh();
    }

    private bool TrySmoothScrollToDate(DateTime date, bool animate = true)
    {
        if (_activeScroll is not { } scroll || _activeScroll.Content is not FrameworkElement root)
        {
            return false;
        }

        foreach (var (d, card, _) in _cells)
        {
            if (d == date)
            {
                var pt = card.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
                scroll.ChangeView(null, Math.Clamp(pt.Y, 0, scroll.ScrollableHeight), null, disableAnimation: !animate);
                return true;
            }
        }

        return false;
    }

    private void PrevMonth_Click(object sender, RoutedEventArgs e) => StepPeriod(-1);

    private void NextMonth_Click(object sender, RoutedEventArgs e) => StepPeriod(1);

    private void PrevMonth_DragOver(object sender, DragEventArgs e) =>
        StartMonthNavDrag(e, -1);

    private void NextMonth_DragOver(object sender, DragEventArgs e) =>
        StartMonthNavDrag(e, 1);

    private void MonthNav_DragLeave(object sender, DragEventArgs e) =>
        StopMonthNavDrag();

    private void StartMonthNavDrag(DragEventArgs e, int delta)
    {
        if (!e.DataView.Properties.ContainsKey(DragKey))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            return;
        }

        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;

        if (_dragMonthNavDelta == delta && _dragMonthNavTimer is { IsRunning: true })
        {
            return;
        }

        _dragMonthNavDelta = delta;
        if (_dragMonthNavTimer is null)
        {
            _dragMonthNavTimer = DispatcherQueue.CreateTimer();
            _dragMonthNavTimer.Tick += (_, _) =>
            {
                if (_dragMonthNavDelta == 0)
                {
                    StopMonthNavDrag();
                    return;
                }

                _dragMonthNavTimer.Interval = TimeSpan.FromMilliseconds(720);
                StepPeriod(_dragMonthNavDelta, animate: false);
            };
        }

        _dragMonthNavTimer.Interval = TimeSpan.FromMilliseconds(520);
        _dragMonthNavTimer.Start();
    }

    private void StopMonthNavDrag()
    {
        _dragMonthNavDelta = 0;
        _dragMonthNavTimer?.Stop();
    }

    private void MonthTitle_Click(object sender, RoutedEventArgs e)
    {
        var pickerYear = _month.Year;
        var flyout = new Flyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom,
        };

        var root = new StackPanel { Spacing = 8, Width = 196 };
        var yearHeader = new Grid();
        yearHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        yearHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        yearHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var prevYear = new Button
        {
            Content = new FontIcon { Glyph = "\uE76B", FontSize = 11 },
            Style = (Style)Application.Current.Resources["FlatIconButtonStyle"],
        };
        var yearText = new TextBlock
        {
            Text = $"{pickerYear} 年",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
        };
        var nextYear = new Button
        {
            Content = new FontIcon { Glyph = "\uE76C", FontSize = 11 },
            Style = (Style)Application.Current.Resources["FlatIconButtonStyle"],
        };
        Grid.SetColumn(yearText, 1);
        Grid.SetColumn(nextYear, 2);
        yearHeader.Children.Add(prevYear);
        yearHeader.Children.Add(yearText);
        yearHeader.Children.Add(nextYear);
        root.Children.Add(yearHeader);

        var monthsGrid = new Grid { RowSpacing = 4, ColumnSpacing = 4 };
        for (var r = 0; r < 3; r++)
        {
            monthsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var c = 0; c < 4; c++)
        {
            monthsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var monthButtons = new List<Button>(12);
        void SyncMonthButtons()
        {
            yearText.Text = $"{pickerYear} 年";
            for (var i = 0; i < monthButtons.Count; i++)
            {
                var selected = pickerYear == _month.Year && (i + 1) == _month.Month;
                monthButtons[i].Background = (Brush)Application.Current.Resources[
                    selected ? "SegmentSelectedBrush" : "TransparentBrush"];
            }
        }

        for (var m = 1; m <= 12; m++)
        {
            var monthValue = m;
            var btn = new Button
            {
                Content = $"{m} 月",
                FontSize = 11,
                Height = 28,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
            };
            btn.Click += (_, _) =>
            {
                _month = new DateTime(pickerYear, monthValue, 1);
                if (_viewMode != CalendarViewMode.Month)
                {
                    var day = Math.Min(_selected.Day, DateTime.DaysInMonth(pickerYear, monthValue));
                    _selected = new DateTime(pickerYear, monthValue, day);
                }

                _restoreScrollOffset = null;
                _pendingJumpDate = _viewMode == CalendarViewMode.Month ? _month : _selected;
                flyout.Hide();
                Refresh();
                // 直接选月跳到已同步窗口之外时，立刻触发动态补拉并展示骨架扫光。
                if (_syncedRangeEnd == DateTime.MinValue ||
                    _month < _syncedRangeStart.AddMonths(1) ||
                    _month >= _syncedRangeEnd.AddMonths(-1))
                {
                    _ = SyncAndRefreshAsync(showSkeleton: true);
                }
            };
            Grid.SetRow(btn, (m - 1) / 4);
            Grid.SetColumn(btn, (m - 1) % 4);
            monthButtons.Add(btn);
            monthsGrid.Children.Add(btn);
        }

        prevYear.Click += (_, _) =>
        {
            pickerYear = Math.Max(2000, pickerYear - 1);
            SyncMonthButtons();
        };
        nextYear.Click += (_, _) =>
        {
            pickerYear = Math.Min(2100, pickerYear + 1);
            SyncMonthButtons();
        };

        SyncMonthButtons();
        root.Children.Add(monthsGrid);
        flyout.Content = root;
        flyout.ShowAt(MonthTitleButton);
    }

    /// <summary>定位并选中今天（日历窗口重新打开或点击「今天」时调用）。</summary>
    public void JumpToToday()
    {
        _selected = DateTime.Today;
        _month = new DateTime(_selected.Year, _selected.Month, 1);
        _restoreScrollOffset = null;
        _pendingJumpDate = _viewMode == CalendarViewMode.Month ? _month : _selected;
        Refresh();
    }

    private void Today_Click(object sender, RoutedEventArgs e) => JumpToToday();

    private void NewTask_Click(object sender, RoutedEventArgs e)
    {
        // 侧栏的加号同样给两个选择，避免只能建待办。
        var flyout = new MenuFlyout();
        AppendCreateItems(flyout, _selected);
        flyout.ShowAt((FrameworkElement)sender, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight,
        });
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Properties.ContainsKey(DragKey))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
        }
    }

    private void Root_Drop(object sender, DragEventArgs e)
    {
        StopMonthNavDrag();
        _draggedEntry = null;
        _draggedEvent = null;
    }

    private long _drawerTraceStarted;
    private string? _lastDrawerLayout;

    internal void TraceDrawerToggle(string stage)
    {
        try
        {
            var path = System.IO.Path.Combine(AppPaths.Root, "calendar-drawer.log");
            if (stage.StartsWith("begin-", StringComparison.Ordinal))
            {
                if (new System.IO.FileInfo(path) is { Exists: true, Length: > 65536 })
                {
                    System.IO.File.WriteAllText(path, string.Empty);
                }

                _drawerTraceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                _lastDrawerLayout = null;
            }

            if (_drawerTraceStarted == 0 ||
                System.Diagnostics.Stopwatch.GetElapsedTime(_drawerTraceStarted).TotalMilliseconds > 700)
            {
                return;
            }

            var origin = CalendarSurface.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point());
            var layout = $"collapsed={_rightPanelCollapsed} " +
                $"root={Root.ActualWidth:F1}x{Root.ActualHeight:F1} cols={LeftColumn.ActualWidth:F1}/{RightColumn.ActualWidth:F1} " +
                $"surface={origin.X:F1},{origin.Y:F1},{CalendarSurface.ActualWidth:F1}x{CalendarSurface.ActualHeight:F1} " +
                $"drawer={RightDrawerHost.ActualWidth:F1} scroll={_activeScroll?.VerticalOffset:F1}";
            if (stage == "layout" && layout == _lastDrawerLayout)
            {
                return;
            }

            _lastDrawerLayout = layout;
            System.IO.File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {stage} {layout}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
        }
    }

    internal void AwaitDrawerResize(double expectedWidth)
    {
        _pendingDrawerResizeWidth = expectedWidth;
        if (Math.Abs(Root.ActualWidth - expectedWidth) < 1)
        {
            FinishDrawerResize();
            return;
        }

        if (_drawerResizeFallback is null)
        {
            _drawerResizeFallback = DispatcherQueue.CreateTimer();
            _drawerResizeFallback.IsRepeating = false;
            _drawerResizeFallback.Interval = TimeSpan.FromMilliseconds(250);
            _drawerResizeFallback.Tick += (_, _) => FinishDrawerResize();
        }

        _drawerResizeFallback.Start();
    }

    private void FinishDrawerResize()
    {
        _drawerResizeFallback?.Stop();
        _pendingDrawerResizeWidth = null;
        _calendarWidthDuringDrawerResize = null;
        ApplyResponsiveMetrics(GetUiScale());
        TraceDrawerToggle("resize-settled");
    }

    private void RightPanelToggle_Click(object sender, RoutedEventArgs e) =>
        SetRightPanelCollapsed(!_rightPanelCollapsed);

    private void SetRightPanelCollapsed(bool collapsed)
    {
        if (_rightPanelCollapsed == collapsed || _calendarWidthDuringDrawerResize is not null)
        {
            return;
        }

        // Win32 bounds arrive before WinUI's next arrange; keep the calendar column stable across that gap.
        var calendarColumn = RightColumn;
        _calendarWidthDuringDrawerResize = calendarColumn.ActualWidth > 0 ? calendarColumn.ActualWidth : null;

        _rightPanelCollapsed = collapsed;
        TraceDrawerToggle(collapsed ? "begin-collapse" : "begin-expand");
        RightPanelToggleIcon.Glyph = "\uE90D";
        RightPanelToggleButton.Foreground = (Brush)Application.Current.Resources[
            collapsed ? "TextSecondaryBrush" : "AccentBrush"];
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            RightPanelToggleButton, collapsed ? "展开详情" : "收起详情");

        var drawerVisual = ElementCompositionPreview.GetElementVisual(RightPanelGrid);
        var compositor = drawerVisual.Compositor;
        drawerVisual.StopAnimation("Translation");
        drawerVisual.StopAnimation("Opacity");

        if (collapsed)
        {
            var fallbackTotal = Root.ActualWidth > 0 ? Root.ActualWidth : DefaultLogicalWidth;
            var drawerWidth = LeftColumn.Width.Value;
            _savedDrawerLogicalWidth = drawerWidth > 0
                ? drawerWidth
                : Math.Round(Math.Clamp(fallbackTotal * 0.31, 210, 380)) + 10;

            var ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.4f, 0f),
                new Vector2(1f, 1f));
            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.Duration = TimeSpan.FromMilliseconds(140);
            slideAnim.InsertKeyFrame(0f, Vector3.Zero);
            slideAnim.InsertKeyFrame(1f, new Vector3(-36f, 0f, 0f), ease);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.Duration = TimeSpan.FromMilliseconds(120);
            fadeAnim.InsertKeyFrame(0f, 1f);
            fadeAnim.InsertKeyFrame(1f, 0f, ease);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_rightPanelCollapsed)
                {
                    return;
                }

                ApplyDrawerColumnWidths(0);
                TraceDrawerToggle("collapse-animation-complete");
                RightDrawerHost.Visibility = Visibility.Collapsed;
                drawerVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                drawerVisual.Opacity = 1f;
                RightPanelCollapsedChanged?.Invoke(this, true);
            });

            drawerVisual.StartAnimation("Translation", slideAnim);
            drawerVisual.StartAnimation("Opacity", fadeAnim);
            batch.End();
            return;
        }

        drawerVisual.Opacity = 0f;
        var startOffset = new Vector3(-36f, 0f, 0f);
        drawerVisual.Properties.InsertVector3("Translation", startOffset);
        RightDrawerHost.Visibility = Visibility.Visible;
        ApplyDrawerColumnWidths(_savedDrawerLogicalWidth);
        RightPanelCollapsedChanged?.Invoke(this, false);

        // 展开时只需保证右栏有内容，不必重建整块月历（那会白闪一下）。
        ShowDetailsForSelected();

        var openEase = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1f),
            new Vector2(0.3f, 1f));
        var openSlide = compositor.CreateVector3KeyFrameAnimation();
        openSlide.Duration = TimeSpan.FromMilliseconds(180);
        openSlide.InsertKeyFrame(0f, startOffset);
        openSlide.InsertKeyFrame(1f, Vector3.Zero, openEase);

        var openFade = compositor.CreateScalarKeyFrameAnimation();
        openFade.Duration = TimeSpan.FromMilliseconds(150);
        openFade.InsertKeyFrame(0f, 0f);
        openFade.InsertKeyFrame(1f, 1f, openEase);

        drawerVisual.StartAnimation("Translation", openSlide);
        drawerVisual.StartAnimation("Opacity", openFade);
    }

    private void HeaderBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
        {
            return;
        }

        HeaderDragPressed?.Invoke(this, e);
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match)
            {
                return match;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }

    private void HeaderBar_PointerMoved(object sender, PointerRoutedEventArgs e) =>
        HeaderDragMoved?.Invoke(this, e);

    private void HeaderBar_PointerReleased(object sender, PointerRoutedEventArgs e) =>
        HeaderDragReleased?.Invoke(this, e);

    private void HeaderBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        HeaderDragCaptureLost?.Invoke(this, e);

    /// <summary>把时间取整到最近的 5 分钟，拖拽落点不需要秒级精度。</summary>
    private static TimeSpan RoundToFiveMinutes(TimeSpan time)
    {
        var minutes = (int)Math.Round(time.TotalMinutes / 5) * 5;
        return TimeSpan.FromMinutes(minutes % (24 * 60));
    }

    /// <summary>拖到没有时间的条目上时，弹窗让用户选一个时间。</summary>
    private async Task<DateTime?> PromptForTimeAsync(DateTime date)
    {
        if (Root.XamlRoot is null)
        {
            return null;
        }

        var theme = Root.RequestedTheme == ElementTheme.Default
            ? Appearance.ToElementTheme((ThemeMode)(_settings?.Current.ThemeMode ?? 0))
            : Root.RequestedTheme;

        var (confirmed, dueAt) = await SubtaskDuePrompt.ShowAsync(
            Root.XamlRoot, theme, date.Date.AddHours(9), "设置时间", CurrentTintMode());
        return confirmed ? dueAt ?? date.Date.AddHours(9) : null;
    }

    /// <summary>拖到某天给无期待办补时间：只选时间，日期用拖到的那天。</summary>
    private async Task<DateTime?> PromptForTimeOnlyAsync(DateTime date)
    {
        if (Root.XamlRoot is null)
        {
            return null;
        }

        var theme = Root.RequestedTheme == ElementTheme.Default
            ? Appearance.ToElementTheme((ThemeMode)(_settings?.Current.ThemeMode ?? 0))
            : Root.RequestedTheme;

        var (confirmed, time) = await SubtaskDuePrompt.ShowTimeAsync(
            Root.XamlRoot, theme, null, "设置时间", CurrentTintMode());
        return confirmed ? date.Date + (time ?? TimeSpan.Zero) : null;
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Visibility != Visibility.Visible)
        {
            return;
        }

        if (_pendingDrawerResizeWidth is { } expectedWidth && Math.Abs(e.NewSize.Width - expectedWidth) < 1)
        {
            FinishDrawerResize();
        }

        // 手动把窗口拖窄到阈值以下：自动收起侧栏，但不联动宿主窗口改尺寸。
        // 之后即使再拖宽也不自动展开，需要用户手动点开关。
        if (!_rightPanelCollapsed &&
            _calendarWidthDuringDrawerResize is null &&
            e.NewSize.Width < AutoCollapseWidthLogical)
        {
            // 这条路径不调整宿主宽度，不会收到 AwaitDrawerResize；直接收起侧栏，
            // 让月历的星号列立即占满客户区，避免把窄窗口下量到的列宽锁住。
            ApplySavedDrawerState(collapsed: true);
        }

        var widthChanged = Math.Abs(e.NewSize.Width - _lastLayoutWidth) >= 4;
        var heightChanged = Math.Abs(e.NewSize.Height - _lastLayoutHeight) >= 4;
        if (!widthChanged && !heightChanged)
        {
            return;
        }

        if (_calendarWidthDuringDrawerResize is not null)
        {
            _lastLayoutWidth = e.NewSize.Width;
            if (heightChanged)
            {
                _lastLayoutHeight = e.NewSize.Height;
            }

            ApplyResponsiveMetrics(GetUiScale());
            return;
        }

        if (!heightChanged)
        {
            // 只有宽度变了（抽屉开合改的就是宽度）：格子用星号列会自己随宽度重排，
            // 行高和字体缩放都只跟高度/总宽走，这时全量重建只会白闪一下，所以只做轻量更新。
            _lastLayoutWidth = e.NewSize.Width;
            ApplyResponsiveMetrics(GetUiScale());
            return;
        }

        _lastLayoutWidth = e.NewSize.Width;
        _lastLayoutHeight = e.NewSize.Height;

        // 高度变化（上下拖窗口边）时行高才需要重算，但全量重建 18 周的格子很重，
        // 每帧都做会卡。拖动过程中只更新字体/间距这类轻量指标，停手后再重建一次。
        ApplyResponsiveMetrics(GetUiScale());
        ScheduleSettledRefresh();
    }

    private DispatcherQueueTimer? _settleTimer;

    /// <summary>缩放停稳一小段时间后只重建一次月视图，避免拖动过程中反复全量重建。</summary>
    private void ScheduleSettledRefresh()
    {
        if (_settleTimer is null)
        {
            _settleTimer = DispatcherQueue.CreateTimer();
            _settleTimer.Tick += (_, _) =>
            {
                _settleTimer.Stop();
                RefreshCalendar(keepSelectionVisible: true);
            };
        }

        _settleTimer.Interval = TimeSpan.FromMilliseconds(140);
        _settleTimer.Stop();
        _settleTimer.Start();
    }
}









