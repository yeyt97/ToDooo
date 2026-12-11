using System.IO;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using ToDooo.Interop;
using ToDooo.Models;
using ToDooo.Services;
using ToDooo.ViewModels;
using ToDooo.Views;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT;

namespace ToDooo;

public sealed partial class MainWindow : Window
{
    private TrayIcon? _calendarTray;
    private TrayIcon? _stickyTray;

    private static string TrayTooltip(string label)
    {
#if DEBUG
        return $"ToDooo 测试版 · {label}";
#else
        return $"ToDooo · {label}";
#endif
    }

    private void CreateTray()
    {
        _tray = new TrayIcon(_hwnd, tooltip: TrayTooltip("待办"));
        _tray.ShowRequested += () =>
        {
            if (NativeMethods.GetForegroundWindow() != _hwnd)
            {
                ShowFromTray();
            }
        };
        _tray.MenuRequested += ShowTrayMenu;
        _tray.Add();
        UpdateTraySyncAttention();
        RefreshSecondaryTrays();
    }

    /// <summary>
    /// 日历同步出问题时，主托盘图标换成带橙色圆点的那张，鼠标悬停能看到具体原因；
    /// 同步一恢复就换回普通图标。后台同步失败没有别的出声途径——日历窗和设置页可能根本没开。
    /// </summary>
    private void UpdateTraySyncAttention()
    {
        if (_tray is null)
        {
            return;
        }

        // 关掉同步或注销账号之后，上一次失败就不是当前状态了，别一直挂着角标。
        if (!_calendarSync.IsConfigured || _calendarSync.LastFailure is not { } failure)
        {
            _tray.SetAttention(false);
            return;
        }

        var label = TrayTooltip("待办");
        _tray.SetAttention(true, $"{label} · 同步失败：{Shorten(failure.Message, 26)}");
    }

    /// <summary>悬浮提示只有一行，长的错误文案截断，别让它长到看不出重点。</summary>
    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    private void RefreshSecondaryTrays()
    {
        if (_settings.Current.CalendarTrayEnabled)
        {
            if (_calendarTray is null)
            {
                _calendarTray = new TrayIcon(_hwnd, 2, NativeMethods.WM_CALENDAR_TRAY, TrayTooltip("日历"), "CalendarTray.ico");
                _calendarTray.ShowRequested += () => _dispatcher.TryEnqueue(() => ShowCalendarFromTray());
                _calendarTray.MenuRequested += () => QueueSecondaryTrayMenu(calendar: true);
            }
            _calendarTray.Add();
        }
        else
        {
            _calendarTray?.Dispose();
            _calendarTray = null;
        }

        if (_settings.Current.StickyTrayEnabled)
        {
            if (_stickyTray is null)
            {
                _stickyTray = new TrayIcon(_hwnd, 3, NativeMethods.WM_STICKY_TRAY, TrayTooltip("便签管理"), "StickyTray.ico");
                _stickyTray.ShowRequested += ToggleStickyFromTray;
                _stickyTray.MenuRequested += () => QueueSecondaryTrayMenu(calendar: false);
            }
            _stickyTray.Add();
        }
        else
        {
            _stickyTray?.Dispose();
            _stickyTray = null;
        }
    }

    private void ToggleStickyFromTray()
    {
        if (NativeMethods.GetCursorPos(out var cursor))
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_stickyPopup is { IsPopupVisible: true } popup)
                {
                    popup.HidePopup();
                    return;
                }

                ShowStickyPopupAboveTray(cursor.X, cursor.Y);
            });
        }
    }

    private bool _calendarTrayShowPending;
    private bool _calendarTrayTodayPending;

    private void ShowCalendarFromTray(bool jumpToToday = false)
    {
        if (_calendarAnimating)
        {
            _calendarTrayShowPending = true;
            _calendarTrayTodayPending |= jumpToToday;
            return;
        }

        _calendarHiddenWithWindow = false;
        if (!_calendarExpanded)
        {
            SetCalendarExpanded(true, fromTray: true);
            return;
        }

        if (_calendarHostWindow is { } calendar)
        {
            if (jumpToToday)
            {
                calendar.JumpToToday();
            }
            calendar.BringToFront();
        }
    }

    private void FinishCalendarAnimation()
    {
        _calendarAnimating = false;
        if (_calendarTrayShowPending)
        {
            var jumpToToday = _calendarTrayTodayPending;
            _calendarTrayShowPending = false;
            _calendarTrayTodayPending = false;
            ShowCalendarFromTray(jumpToToday);
        }
    }

    private void QueueSecondaryTrayMenu(bool calendar)
    {
        if (NativeMethods.GetCursorPos(out var point))
        {
            _dispatcher.TryEnqueue(() => ShowSecondaryTrayMenu(calendar, point));
        }
    }

    private void ShowSecondaryTrayMenu(bool calendar, NativeMethods.POINT point)
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        int command;
        try
        {
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 1, calendar ? "显示日历" : "便签管理");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 2, calendar ? "回到今天" : "新建便签");
            NativeMethods.SetForegroundWindow(_hwnd);
            command = NativeMethods.TrackPopupMenuEx(menu,
                NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_NONOTIFY,
                point.X, point.Y, _hwnd, IntPtr.Zero);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
            NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }

        switch (command)
        {
            case 1 when calendar:
                ShowCalendarFromTray();
                break;
            case 2 when calendar:
                ShowCalendarFromTray(jumpToToday: true);
                break;
            case 1:
                ShowStickyPopupAboveTray(point.X, point.Y);
                break;
            case 2:
                CreateAndOpenStickyNote(null);
                break;
        }
    }

    /// <summary>托盘右键菜单：用 WinUI MenuFlyout，跟窗口同一套暗色圆角菜单样式。</summary>
    private bool _trayMenuOpen;

    /// <summary>
    /// 托盘右键菜单：优先 WinUI MenuFlyout；它一旦抛异常（窗口未激活等），
    /// 直接退回深色 Win32 菜单，保证菜单一定能出来，顺便把异常记进日志。
    /// </summary>
    public void ShowTrayMenu()
    {
        // 托盘消息是在窗口过程里来的，直接在里面弹 XAML 菜单会重入消息循环（激活、弹窗都要
        // 等 UI 线程，而 UI 线程正卡在这个回调里），表现就是右键一下整个应用不动。
        // 先切回正常的 dispatcher 回调，再弹菜单。
        _dispatcher.TryEnqueue(ShowTrayMenuCore);
    }

    private void ShowTrayMenuCore()
    {
        // 内容树还没挂上 XamlRoot 时（启动瞬间）飞来托盘消息，直接跳过。
        if (Root.XamlRoot is null)
        {
            return;
        }

        _trayMenuOpen = true;
        try
        {
            Activate();
            NativeMethods.SetForegroundWindow(_hwnd);
            ShowWinUiTrayMenu();
            return;
        }
        catch (Exception exception)
        {
            _trayMenuOpen = false;
            LogMenuFailure(exception);
        }

        ShowNativeTrayMenu();
    }

    private void ShowWinUiTrayMenu()
    {
        NativeMethods.GetCursorPos(out var cursor);
        NativeMethods.ScreenToClient(_hwnd, ref cursor);
        var scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;

        var flyout = new MenuFlyout();

        var showItem = new MenuFlyoutItem
        {
            Text = "显示待办",
            Icon = new FontIcon { Glyph = "\uE7B3" },
        };
        showItem.Click += (_, _) => ShowFromTray();

        var calendarItem = new MenuFlyoutItem
        {
            Text = "显示日历",
            Icon = new FontIcon { Glyph = "\uE787" },
        };
        calendarItem.Click += (_, _) => ShowCalendarFromTray();

        NativeMethods.GetCursorPos(out var screenCursor);
        var stickyManagerItem = new MenuFlyoutItem
        {
            Text = "便签管理",
            Icon = new FontIcon { Glyph = "\uE70B" },
        };
        stickyManagerItem.Click += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() => ShowStickyPopupAboveTray(screenCursor.X, screenCursor.Y));
        };

        var settingsItem = new MenuFlyoutItem
        {
            Text = "设置",
            Icon = new FontIcon { Glyph = "\uE713" },
        };
        settingsItem.Click += (_, _) => SettingsButton_Click(this, new RoutedEventArgs());

        var exitItem = new MenuFlyoutItem
        {
            Text = "退出",
            Icon = new FontIcon { Glyph = "\uE7E8" },
        };
        exitItem.Click += (_, _) => ExitApp();

        flyout.Items.Add(showItem);
        flyout.Items.Add(calendarItem);
        flyout.Items.Add(stickyManagerItem);
        flyout.Items.Add(settingsItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(exitItem);

        flyout.Closed += (_, _) =>
        {
            _trayMenuOpen = false;
        };

        flyout.ShowAt(Root, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(cursor.X / scale, cursor.Y / scale),
        });
    }

    /// <summary>WinUI 菜单不可用时的兜底：系统深色弹出菜单（EnableDarkWin32Menus 已把主题设为 ForceDark）。</summary>
    private void ShowNativeTrayMenu()
    {
        NativeMethods.GetCursorPos(out var point);

        var menu = NativeMethods.CreatePopupMenu();
        NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 1, "显示待办");
        NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 2, "显示日历");
        NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 5, "便签管理");
        NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 3, "设置");
        NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, 0, null);
        NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, 4, "退出");

        var command = NativeMethods.TrackPopupMenuEx(
            menu,
            NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_NONOTIFY,
            point.X, point.Y, _hwnd, IntPtr.Zero);

        NativeMethods.DestroyMenu(menu);
        NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);

        switch (command)
        {
            case 1:
                ShowFromTray();
                break;
            case 2:
                ShowCalendarFromTray();
                break;
            case 5:
                ShowStickyPopupAboveTray(point.X, point.Y);
                break;
            case 3:
                SettingsButton_Click(this, new RoutedEventArgs());
                break;
            case 4:
                ExitApp();
                break;
        }
    }

    private static void LogMenuFailure(Exception exception)
    {
        try
        {
            File.AppendAllText(AppPaths.LogPath, $"[{DateTime.Now:O}] tray menu failed: {exception}\r\n");
        }
        catch
        {
            // 日志失败忽略
        }
    }


    private bool _undoConfirmPending;

    /// <summary>窗内提示条（含撤销）。主窗、日历窗共用同一份实现。</summary>
    private ToDooo.Controls.UndoToastHost? _undoHost;

    private ToDooo.Controls.UndoToastHost UndoHost =>
        _undoHost ??= new ToDooo.Controls.UndoToastHost(UndoStack, DispatcherQueue);

    /// <summary>最近一条仍有效的撤销动作，Ctrl+Z 与底部「撤销」都用它。</summary>
    private Action? _lastUndoAction => _undoHost?.LastUndo;

    private int UndoSeconds() => Math.Clamp(_settings.Current.UndoToastSeconds, 2, 30);

    private void ShowUndo(string message, List<TodoItem> items) =>
        UndoHost.Show(message, () =>
        {
            ViewModel.Restore(items);
            UpdateFilterVisuals();
            UpdateTagVisuals();
        }, seconds: UndoSeconds());

    private void ShowUndoPostpone(string message, List<MainViewModel.OverdueSnapshot> snapshot) =>
        UndoHost.Show(message, () =>
        {
            ViewModel.RestoreDueDates(snapshot);
            UpdateFilterVisuals();
        }, seconds: UndoSeconds());

    private void ShowUndoConfirm(string description) =>
        UndoHost.Show($"是否撤销「{description}」？", ExecuteTopQuickUndo, seconds: UndoSeconds());

    /// <summary>在日历里改期之后给一次撤销：拖错一格是常有的事。</summary>
    private void ShowUndoReschedule(TodoItem item, DateTime previousDue) =>
        UndoHost.Show($"已改到 {item.DueAt:M月d日 HH:mm}", () =>
        {
            ViewModel.ScheduleAt(item, previousDue);
            UpdateFilterVisuals();
            UpdateTagVisuals();
        }, seconds: UndoSeconds());

    private void ShowToast(string message) => UndoHost.Show(message, onUndo: null, seconds: 2);

    /// <summary>失败提示：比普通提示多留一会儿，够人读完再消失。</summary>
    private void ShowAlert(string message) => UndoHost.Show(message, onUndo: null, seconds: 5);

    private void HideUndo() => _undoHost?.Hide();

    /// <summary>
    /// 撤销最近一次「提示条上的动作」。先把提示条收掉再执行：
    /// 留着它，用户再点一次就会撤第二遍（删除撤销两次 = 恢复出两条重复的）。
    /// </summary>
    private bool RunLastUndo()
    {
        if (_lastUndoAction is not { } undo)
        {
            return false;
        }

        HideUndo();
        undo();
        return true;
    }

    /// <summary>启动后静默检查一次 GitHub Release，有新版本在主窗顶栏显示胶囊提示。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _updateCheckTimer;
    private bool _updatingInProgress;

    /// <summary>
    /// 启动后查一次，之后每天查一次。有新版本时不弹窗打断，只在日历按钮左侧亮起胶囊提示，
    /// 由用户自行决定何时点击更新。
    /// </summary>
    private void ScheduleUpdateCheck()
    {
        RefreshUpdatePill();

        // 启动延迟 8 秒，别和开屏动画、首次同步抢时间。
        var first = _dispatcher.CreateTimer();
        first.Interval = TimeSpan.FromSeconds(8);
        first.IsRepeating = false;
        first.Tick += (_, _) =>
        {
            first.Stop();
            _ = CheckUpdateQuietAsync();
        };
        first.Start();

        // 之后每 24 小时一次；进程活过夜也能收到。
        _updateCheckTimer ??= _dispatcher.CreateTimer();
        _updateCheckTimer.Stop();
        _updateCheckTimer.Interval = TimeSpan.FromHours(24);
        _updateCheckTimer.IsRepeating = true;
        _updateCheckTimer.Tick += (_, _) => _ = CheckUpdateQuietAsync();
        _updateCheckTimer.Start();
    }

    /// <summary>按 PendingUpdateVersion 控制顶栏「更新」胶囊的显隐。</summary>
    private void RefreshUpdatePill()
    {
        var pending = (_settings.Current.PendingUpdateVersion ?? string.Empty).Trim();
        if (pending.Length > 0 && UpdateService.IsNewer(pending, ToDooo.Helpers.AppInfo.Version))
        {
            UpdatePillText.Text = "更新";
            ToolTipService.SetToolTip(UpdatePillButton, $"发现新版本 {pending}，点击更新");
            UpdatePillButton.Visibility = Visibility.Visible;
            return;
        }

        if (pending.Length > 0)
        {
            _settings.Current.PendingUpdateVersion = string.Empty;
            _settings.Save();
        }

        UpdatePillButton.Visibility = Visibility.Collapsed;
    }

    private async Task CheckUpdateQuietAsync()
    {
        try
        {
            // 同一天只查一次：频繁重启也不该反复打网络。
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            if (string.Equals(_settings.Current.LastUpdateCheckDate, today, StringComparison.Ordinal))
            {
                return;
            }

            _settings.Current.LastUpdateCheckDate = today;
            _settings.Save();

            var result = await UpdateService.CheckAsync(ToDooo.Helpers.AppInfo.Version);
            if (!result.HasUpdate || result.Version is not { } version)
            {
                return;
            }

            _settings.Current.PendingUpdateVersion = version;
            _settings.Current.LastNotifiedVersion = version;
            _settings.Save();
            _dispatcher.TryEnqueue(RefreshUpdatePill);
        }
        catch
        {
            // 静默检查失败不影响使用
        }
    }

    private async void UpdatePillButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingInProgress)
        {
            return;
        }

        var version = (_settings.Current.PendingUpdateVersion ?? string.Empty).Trim();
        if (version.Length == 0 || !UpdateService.IsNewer(version, ToDooo.Helpers.AppInfo.Version))
        {
            RefreshUpdatePill();
            return;
        }

        var dialog = Helpers.DialogTheme.Apply(
            new ContentDialog
            {
                Title = $"发现新版本 {version}",
                Content = new TextBlock
                {
                    Text = "现在下载并安装吗？安装过程中应用会自动关闭，完成后自动重新打开。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "立即更新",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot,
            },
            Root,
            (ThemeMode)_settings.Current.ThemeMode,
            _settings.Current.WindowTintMode);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _updatingInProgress = true;
        UpdatePillButton.IsEnabled = false;
        UpdatePillText.Text = "0%";
        try
        {
            var installed = UpdateInstaller.IsInstalledCopy();
            var progress = new Progress<double>(value =>
                UpdatePillText.Text = $"{value * 100:0}%");

            var payload = installed
                ? await UpdateService.DownloadSetupAsync(version, progress)
                : await UpdateService.DownloadPortableAsync(version, progress);

            if (payload is null)
            {
                UpdatePillText.Text = "重试";
                UpdatePillButton.IsEnabled = true;
                var pageUrl = $"https://github.com/yeyt97/ToDooo/releases/tag/v{version}";
                var confirm = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "更新下载失败",
                    Content = $"未能自动下载 v{version}，是否前往发布页手动下载？",
                    PrimaryButtonText = "前往网页",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    RequestedTheme = Root.RequestedTheme,
                };
                if (await confirm.ShowAsync() == ContentDialogResult.Primary
                    && Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
                {
                    await Windows.System.Launcher.LaunchUriAsync(uri);
                }

                return;
            }

            // 装之前先核对：清单里的 SHA-256 对不上、或文件头根本不是安装包，就不往系统里塞。
            UpdatePillText.Text = "校验中";
            var fileName = installed
                ? UpdateService.SetupFileName(version)
                : UpdateService.PortableFileName(version);
            var (verified, verifyMessage) = await UpdateService.VerifyDownloadAsync(payload, version, fileName);
            if (!verified)
            {
                UpdatePillText.Text = "重试";
                UpdatePillButton.IsEnabled = true;
                ShowBalloon("更新已取消", verifyMessage);
                return;
            }

            UpdatePillText.Text = "安装中";
            _settings.Current.PendingUpdateVersion = string.Empty;
            _settings.Save();

            if (!installed)
            {
                if (!UpdateInstaller.TryLaunchPortableUpdate(
                        payload,
                        AppContext.BaseDirectory,
                        Environment.ProcessPath ?? string.Empty))
                {
                    UpdatePillText.Text = "重试";
                    UpdatePillButton.IsEnabled = true;
                    return;
                }

                ExitApp();
                return;
            }

            // 顺序很重要：先把安装程序拉起来（它自己会等我们退出），确认起来了再退出。
            // 反过来的话，拉起失败就只剩一个已经退出的应用，用户什么都没装上。
            if (!UpdateInstaller.TryLaunchInstaller(payload))
            {
                UpdatePillText.Text = "重试";
                UpdatePillButton.IsEnabled = true;
                ShowBalloon("更新失败", "安装程序没能启动，请到发布页手动下载。");
                return;
            }

            ExitApp();
        }
        finally
        {
            _updatingInProgress = false;
        }
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_undoConfirmPending)
        {
            ExecuteTopQuickUndo();
            return;
        }

        // 底部「撤销」按钮与 Ctrl+Z 走同一条路：先撤最近一次提示条上的动作，
        // 没有再退回到标签/排序那类快速撤销。
        if (!RunLastUndo() && _quickUndoStack.Count > 0)
        {
            var (_, undo) = _quickUndoStack.Pop();
            undo();
            UpdateTagVisuals();
        }

        HideUndo();
    }

    private void SnoozeReminder(long id)
    {
        var item = ViewModel.AllItems.FirstOrDefault(candidate => candidate.Id == id);
        if (item is null || item.IsDone)
        {
            return;
        }

        ViewModel.Snooze(item, 10);
        ShowToast($"{item.Title}：10 分钟后再提醒");
    }

    private void CompleteFromNotification(long id)
    {
        var item = ViewModel.AllItems.FirstOrDefault(candidate => candidate.Id == id);
        if (item is null || item.IsDone)
        {
            return;
        }

        ViewModel.SetDone(item, true);
        UpdateFilterVisuals();
    }

    private void CompleteSubtaskFromNotification(long todoId, long subtaskId)
    {
        var item = ViewModel.AllItems.FirstOrDefault(candidate => candidate.Id == todoId);
        var subtask = item?.Subtasks.FirstOrDefault(candidate => candidate.Id == subtaskId);
        if (item is null || subtask is null || subtask.IsDone)
        {
            return;
        }

        ViewModel.SetSubtaskDone(item, subtask, true);
        UpdateFilterVisuals();
    }
}
