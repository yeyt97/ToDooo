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
    private void FocusAddBox() => OpenAddBar();

    private void AddTaskButton_Click(object sender, RoutedEventArgs e)
    {
        // 输入框已经开着就别再切一次，否则会先收起再弹出，闪一下。
        if (AddBar.Visibility != Visibility.Visible)
        {
            OpenAddBar();
        }
    }

    private void OpenAddBar()
    {
        AddBar.Visibility = Visibility.Visible;
        AddTaskButton.IsEnabled = false;
        // 从 Collapsed 切到 Visible 的同一帧直接 Focus，TextBox 内部文本视图尚未完成布局，
        // 会导致能打字但光标不闪烁；先强制布局并在下一帧兜底聚焦。
        AddBar.UpdateLayout();
        AddTextBox.Focus(FocusState.Programmatic);
        _dispatcher.TryEnqueue(() =>
        {
            if (AddBar.Visibility == Visibility.Visible)
            {
                AddTextBox.Focus(FocusState.Programmatic);
            }
        });
    }
    private void CloseAddBar()
    {
        // 收起时 TextBox 会失焦，别把残留文字当草稿提交。
        _suppressAddCommit = true;
        try
        {
            AddTextBox.Text = string.Empty;
            AddBar.Visibility = Visibility.Collapsed;
            AddTaskButton.IsEnabled = true;
        }
        finally
        {
            _dispatcher.TryEnqueue(() => _suppressAddCommit = false);
        }
    }

    private bool _textComposing;

    private void AddTextBox_TextCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args) =>
        _textComposing = true;

    private void AddTextBox_TextCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args) =>
        _textComposing = false;

    private void AddTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(AddTextBox.Text);
        ClearAddButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearAddButton_Click(object sender, RoutedEventArgs e)
    {
        AddTextBox.Text = string.Empty;
        FocusAddBox();
    }

    private void AddTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && _textComposing)
        {
            // 输入法还在组词，这一下回车是给输入法的；等组词结束后再提交，避免重复添加。
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            if (CommitAddDraft() && ViewModel.Items.Count > 0)
            {
                TodoList.ScrollIntoView(ViewModel.Items[0]);
            }

            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseAddBar();
        }
    }

    // 窗口失活（切到别的程序、点桌面）时 TextBox 不会触发 LostFocus，得靠这里补。
    private void MainWindow_Activated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState != WindowActivationState.Deactivated)
        {
            return;
        }

        // 右键菜单是独立窗口：弹出时主窗口先失活、菜单随后才 Opening。
        // 隔一拍再看，菜单确实开着就说明用户只是要粘贴，不是要离开。
        var timer = _dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(180);
        timer.IsRepeating = false;
        timer.Tick += (t, _) =>
        {
            t.Stop();
            if (_composerMenuOpen)
            {
                return;
            }

            if (!_suppressAddCommit &&
                AddBar.Visibility == Visibility.Visible &&
                string.IsNullOrWhiteSpace(AddTextBox.Text))
            {
                CloseAddBar();
            }
            else
            {
                CommitAddDraft();
            }

            CommitSubtaskAddDraft();
            Helpers.InlineTitleEditor.CommitActive();
        };
        timer.Start();
    }

    // 离焦即提交：点列表、点窗口别处、切走窗口，敲了一半的草稿都不会再悄悄丢掉。
    private void AddTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // 点「清除」「详细添加」造成的离焦不算提交：
        // 前者是要丢弃草稿，后者要把草稿带进对话框，先提交就会重复添加两次。
        // 口径放宽到整个输入条：焦点只是跑到同一条里的按钮上，就还没离开这个「添加动作」。
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        if (focused is not null && IsWithin(focused, AddBar))
        {
            return;
        }

        // 右键菜单是延迟挂上来的浮层，失焦先于它发生；隔一小段再判定。
        ScheduleComposerFocusCheck(
            () => IsWithinOrSelf(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject, AddBar),
            HandleAddBarFocusExit,
            () =>
            {
                if (AddBar.Visibility == Visibility.Visible)
                {
                    AddTextBox.Focus(FocusState.Programmatic);
                }
            });
    }

    /// <summary>
    /// 失焦后隔一拍再判定：右键菜单（会抢焦点）比失焦晚到，直接判会误收起。
    /// 判定时若菜单正开着，就登记回调，等菜单关闭事件触发时再执行（把焦点还给输入框）。
    /// </summary>
    private void ScheduleComposerFocusCheck(Func<bool> stillInside, Action leftForReal, Action menuDismissed)
    {
        var timer = _dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.IsRepeating = false;
        timer.Tick += (t, _) =>
        {
            t.Stop();
            if (_composerMenuOpen)
            {
                _pendingMenuDismissed = menuDismissed;
                return;
            }

            if (!stillInside())
            {
                leftForReal();
            }
        };
        timer.Start();
    }

    private void HandleAddBarFocusExit()
    {
        if (AddBar.Visibility != Visibility.Visible)
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        if (focused is not null && (IsWithin(focused, AddBar) || ReferenceEquals(focused, AddTextBox)))
        {
            return;
        }

        // 空内容离焦：直接收起，不占位置。
        if (string.IsNullOrWhiteSpace(AddTextBox.Text))
        {
            CloseAddBar();
            return;
        }

        CommitAddDraft();
    }

    /// <summary>
    /// 给输入框的右键菜单挂开合事件。控件默认就带一个 TextCommandBarFlyout，
    /// 直接复用它（换新实例会丢掉选区等内置行为）。
    /// </summary>
    private void AttachComposerMenu(TextBox box)
    {
        var flyout = box.ContextFlyout as TextCommandBarFlyout;
        if (flyout is null)
        {
            flyout = new TextCommandBarFlyout();
            box.ContextFlyout = flyout;
        }

        if (!_hookedFlyouts.Add(flyout))
        {
            return;
        }

        flyout.Opening += (_, _) =>
        {
            _composerMenuOpen = true;
            _pendingMenuDismissed = null;
        };
        flyout.Closed += (_, _) =>
        {
            _composerMenuOpen = false;
            var pending = _pendingMenuDismissed;
            _pendingMenuDismissed = null;
            pending?.Invoke();
        };
    }

    private readonly HashSet<TextCommandBarFlyout> _hookedFlyouts = new();
    private bool _composerMenuOpen;
    private Action? _pendingMenuDismissed;

    private static bool IsWithinOrSelf(DependencyObject? node, DependencyObject ancestor) =>
        node is not null && (ReferenceEquals(node, ancestor) || IsWithin(node, ancestor));

    // 回车和离焦共用的一套提交逻辑；返回是否真的加了一条。
    private bool CommitAddDraft()
    {
        // 编辑器弹窗打开期间不提交：草稿归弹窗管，主窗口这时的「失焦」只是被弹窗抢了前台。
        if (_suppressAddCommit)
        {
            return false;
        }

        var title = AddTextBox.Text;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var parsed = ToDooo.Helpers.NaturalDateParser.ParseRich(title, DateTime.Now);
        if (parsed.DueAt is not null || parsed.Recurrence != TodoRecurrence.None || parsed.IsImportant)
        {
            ViewModel.AddItem(new TodoItem
            {
                Title = parsed.Title,
                DueAt = parsed.DueAt,
                Recurrence = parsed.Recurrence,
                IsImportant = parsed.IsImportant,
            });
        }
        else
        {
            ViewModel.Add(title);
        }

        AddTextBox.Text = string.Empty;
        UpdateFilterVisuals();
        UpdateTagVisuals();
        CloseAddBar();
        return true;
    }

    private static bool IsWithin(DependencyObject node, DependencyObject ancestor)
    {
        for (DependencyObject? current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private void AddDetailButton_Click(object sender, RoutedEventArgs e) => _ = AddDetailedAsync();

    private async Task AddDetailedAsync()
    {
        // 把输入框里已经敲好的草稿带进详细新建，取消时原样保留。
        // 草稿里的日期/时间也一并识别好，弹窗里直接预填，用户可以再改。
        var draft = AddTextBox.Text;
        var parsed = ToDooo.Helpers.NaturalDateParser.ParseRich(draft, DateTime.Now);
        var dialog = new TodoEditorDialog(
            _settings,
            parsed.Title,
            parsed.DueAt,
            parsed.Recurrence,
            parsed.IsImportant);

        if (await ShowEditorAsync(dialog))
        {
            var item = new TodoItem
            {
                Title = dialog.TodoTitle,
                Note = dialog.TodoNote,
                DueAt = dialog.DueAt,
                Recurrence = dialog.Recurrence,
                IsImportant = dialog.IsImportant,
                TagIndex = dialog.TagIndex,
            };

            foreach (var subtaskDraft in dialog.Subtasks)
            {
                var title = subtaskDraft.Title.Trim();
                if (title.Length == 0)
                {
                    continue;
                }

                item.Subtasks.Add(new SubtaskItem
                {
                    Title = title,
                    Note = (subtaskDraft.Note ?? string.Empty).Trim(),
                    IsDone = subtaskDraft.Done,
                    DueAt = subtaskDraft.DueAt,
                    SortOrder = item.Subtasks.Count,
                });
            }

            ViewModel.AddItem(item);
            AddTextBox.Text = string.Empty;
            UpdateFilterVisuals();
            UpdateTagVisuals();
            CloseAddBar();
        }
        else if (string.IsNullOrWhiteSpace(AddTextBox.Text))
        {
            CloseAddBar();
        }
        else
        {
            FocusAddBox();
        }
    }

    private async Task AddTaskAtAsync(DateTime date, AppWindow? owner = null)
    {
        var dialog = new TodoEditorDialog(_settings, string.Empty, date.Date + DateTime.Now.TimeOfDay);
        var created = await ShowEditorAsync(dialog, owner);
        RestoreOwnerFocus(owner);
        if (!created)
        {
            return;
        }

        var item = new TodoItem
        {
            Title = dialog.TodoTitle,
            Note = dialog.TodoNote,
            DueAt = dialog.DueAt,
            Recurrence = dialog.Recurrence,
            IsImportant = dialog.IsImportant,
            TagIndex = dialog.TagIndex,
        };

        foreach (var draft in dialog.Subtasks)
        {
            var title = draft.Title.Trim();
            if (title.Length == 0)
            {
                continue;
            }

            item.Subtasks.Add(new SubtaskItem
            {
                Title = title,
                Note = (draft.Note ?? string.Empty).Trim(),
                IsDone = draft.Done,
                DueAt = draft.DueAt,
                SortOrder = item.Subtasks.Count,
            });
        }

        ViewModel.AddItem(item);
        UpdateFilterVisuals();
        UpdateTagVisuals();
    }

    /// <summary>
    /// 显示编辑窗口并等结果。同一时间只允许一个：已经开着就把那个提到前台，
    /// 返回 false（本次没有新建任何东西），避免叠出好几个窗口。
    /// </summary>
    private async Task<bool> ShowEditorAsync(TodoEditorDialog dialog, AppWindow? owner = null)
    {
        if (_editor is not null)
        {
            TopmostDialogIfDocked(_editor);
            _editor.Activate();
            return false;
        }

        _editor = dialog;

        // 弹窗是独立窗口，打开时主窗口会失活；关掉这段自动提交，
        // 否则「离焦即保存」会先把草稿存成一条，再被弹窗存第二条。
        _suppressAddCommit = true;
        try
        {
            dialog.ShowOver(owner ?? _appWindow);
            TopmostDialogIfDocked(dialog);
            dialog.Activate();
            return await dialog.Result;
        }
        finally
        {
            _suppressAddCommit = false;
            _editor = null;
        }
    }

    // DataTemplate 刚生成时 x:Bind 可能还没求值，IsChecked 会短暂停在 null（三态）。
    private void DoneCheckBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: TodoItem item } box)
        {
            box.IsChecked = item.IsDone;
        }
    }

    private void DoneCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: TodoItem item } box)
        {
            ViewModel.SetDone(item, box.IsChecked == true);
            // SetDone 会重建筛选视图，先把当前控件状态锁回数据值，避免模板复用时状态漂移。
            box.IsChecked = item.IsDone;
            UpdateFilterVisuals();
        }
    }

    private bool _cardPressedWhileRenaming;

    // 主任务和子任务行的留白都可点击；文字和控件保留各自的行为。
    private void TodoCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        var pressedWhileRenaming = _cardPressedWhileRenaming;
        _cardPressedWhileRenaming = false;
        if (pressedWhileRenaming ||
            sender is not Border { DataContext: TodoItem { HasSubtasks: true } item } card ||
            HasMultiSelection)
        {
            return;
        }

        for (var source = e.OriginalSource as DependencyObject;
             source is not null && !ReferenceEquals(source, card);
             source = VisualTreeHelper.GetParent(source))
        {
            if (source is ButtonBase or TextBox or TextBlock or FontIcon ||
                source is FrameworkElement { Tag: "RowTagBar" })
            {
                return;
            }
        }

        e.Handled = true;
        ToggleSubtaskExpansion(item);
    }

    private void ToggleSubtaskExpansion(TodoItem item)
    {
        if (item.SubtasksExpanded)
        {
            CommitSubtaskAddDraft();
        }

        item.SubtasksExpanded = !item.SubtasksExpanded;
        CloseSubtaskComposerIfCollapsed(item);
        ViewModel.NotifySubtaskExpansionChanged();
        SaveExpandedSubtasks();
    }

    private void RestoreExpandedSubtasks()
    {
        var saved = _settings.Current.ExpandedSubtaskTodoIds;
        var expandedSet = saved?.ToHashSet();
        var foldedSet = _settings.Current.HideCompletedSubtaskTodoIds?.ToHashSet();
        var unfoldedSet = _settings.Current.UnfoldCompletedSubtaskTodoIds?.ToHashSet();

        foreach (var item in ViewModel.AllItems)
        {
            if (expandedSet is not null && item.HasSubtasks && expandedSet.Contains(item.Id))
            {
                item.SubtasksExpanded = true;
            }

            if (foldedSet?.Contains(item.Id) == true)
            {
                item.CompletedSubtasksFoldOverride = true;
            }
            else if (unfoldedSet?.Contains(item.Id) == true)
            {
                item.CompletedSubtasksFoldOverride = false;
            }
        }

        ViewModel.NotifySubtaskExpansionChanged();
    }

    private void SaveExpandedSubtasks()
    {
        _settings.Current.ExpandedSubtaskTodoIds = ViewModel.AllItems
            .Where(item => item.HasSubtasks && item.SubtasksExpanded)
            .Select(item => item.Id)
            .ToList();
        _settings.Current.HideCompletedSubtaskTodoIds = ViewModel.AllItems
            .Where(item => item.CompletedSubtasksFoldOverride == true)
            .Select(item => item.Id)
            .ToList();
        _settings.Current.UnfoldCompletedSubtaskTodoIds = ViewModel.AllItems
            .Where(item => item.CompletedSubtasksFoldOverride == false)
            .Select(item => item.Id)
            .ToList();
        _settings.Save();
    }

    private TodoItem? _peekingCompletedSubtasksItem;
    private PointerEventHandler? _completedPeekOutsideHandler;

    private void CompletedSubtaskFoldBar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TodoItem item } button)
        {
            return;
        }

        if (item.CompletedSubtasksPeeking)
        {
            CollapseCompletedSubtasksPeek();
        }
        else
        {
            StartCompletedSubtasksPeek(item, button);
        }
    }

    private void StartCompletedSubtasksPeek(TodoItem item, FrameworkElement anchor)
    {
        CollapseCompletedSubtasksPeek();
        _peekingCompletedSubtasksItem = item;
        item.CompletedSubtasksPeeking = true;

        var subtaskArea = FindAncestorWithTag(anchor, "SubtaskArea");
        if (Root is not null && subtaskArea is not null)
        {
            _completedPeekOutsideHandler = (_, args) =>
            {
                if (!IsWithinOrSelf(args.OriginalSource as DependencyObject, subtaskArea))
                {
                    CollapseCompletedSubtasksPeek();
                }
            };
            Root.AddHandler(UIElement.PointerPressedEvent, _completedPeekOutsideHandler, handledEventsToo: true);
        }
    }

    private void CollapseCompletedSubtasksPeek()
    {
        if (_completedPeekOutsideHandler is not null && Root is not null)
        {
            Root.RemoveHandler(UIElement.PointerPressedEvent, _completedPeekOutsideHandler);
            _completedPeekOutsideHandler = null;
        }

        if (_peekingCompletedSubtasksItem is { } item)
        {
            _peekingCompletedSubtasksItem = null;
            item.CompletedSubtasksPeeking = false;
        }
    }

    private static DependencyObject? FindAncestorWithTag(DependencyObject start, string tag)
    {
        var current = start;
        while (current is not null)
        {
            if (current is FrameworkElement fe && fe.Tag is string value && value == tag)
            {
                return fe;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void RowToggleHideCompletedSubtasks_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is not { HasSubtasks: true } item)
        {
            return;
        }

        item.CompletedSubtasksFoldOverride = !item.IsCompletedSubtasksFolded;
        if (ReferenceEquals(_peekingCompletedSubtasksItem, item))
        {
            CollapseCompletedSubtasksPeek();
        }

        SaveExpandedSubtasks();
    }

    private void CloseSubtaskComposerIfCollapsed(TodoItem item)
    {
        if (item.SubtasksExpanded)
        {
            return;
        }

        item.SubtaskAddActive = false;
    }

    private void SubtaskQuickAdd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TodoItem item })
        {
            StartSubtaskAdd(item);
        }
    }

    private static void SetSubtaskQuickAddHover(Border card, bool hovered)
    {
        if (FindTaggedChild<Button>(card, "SubtaskProgressAction") is not { } root)
        {
            return;
        }

        if (FindTaggedChild<TextBlock>(root, "SubtaskProgressText") is { } text)
        {
            text.Opacity = hovered ? 0 : 1;
        }

        if (FindTaggedChild<FontIcon>(root, "SubtaskQuickAddIcon") is { } icon)
        {
            icon.Opacity = hovered ? 1 : 0;
        }
    }

    private void RowAddSubtask_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            StartSubtaskAdd(item);
        }
    }

    private void StartSubtaskAdd(TodoItem item)
    {
        item.SubtasksExpanded = true;
        item.SubtaskAddActive = true;
        ViewModel.NotifySubtaskExpansionChanged();
        DispatcherQueue.TryEnqueue(() => FocusSubtaskAddBox(item));
    }

    private async void SubtaskCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox box && box.DataContext is SubtaskItem subtask)
        {
            if (FindOwnerTodo(box) is { } item)
            {
                var done = box.IsChecked == true;
                ViewModel.SetSubtaskDone(item, subtask, done);
                if (_settings.Current.PromptToCompleteParentTask && done && !item.IsDone &&
                    item.Subtasks.Count > 0 && item.Subtasks.All(s => s.IsDone))
                {
                    var dialog = CreateCardDialog(
                        "子任务已全部完成",
                        $"「{item.Title}」的子任务已全部完成，是否同时完成主任务？",
                        "完成主任务",
                        defaultButton: ContentDialogButton.Primary);
                    dialog.CloseButtonText = "暂不";
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        ViewModel.SetDone(item, true);
                        UpdateFilterVisuals();
                    }
                }
            }
        }
    }

    private SubtaskItem? _draggedSubtask;
    private TodoItem? _draggedOwner;

    private List<TodoItem>? _pendingReorderSnapshot;

    private void TodoList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        // 按起点区分主卡片和子任务，不用悬停状态全局关闭拖动。
        if (_subtaskDragActive || _pressOnSubtask)
        {
            e.Cancel = true;
            return;
        }

        _pendingReorderSnapshot = ViewModel.Items.ToList();

        if (_calendarExpanded && e.Items.FirstOrDefault() is TodoItem item)
        {
            _calendarHostWindow?.Calendar.BeginExternalDrag(item, null, e.Data);
        }
    }

    private const string SubtaskDragKey = "ToDoooSubtask";
    private bool _subtaskDragActive;
    private bool _pressOnSubtask;

    private void UpdateTodoReorderAvailability()
    {
        var enabled = !_pressOnSubtask && !_subtaskDragActive;
        TodoList.CanReorderItems = enabled;
        TodoList.CanDragItems = enabled;
    }

    private void EndSubtaskPress(object sender, PointerRoutedEventArgs e)
    {
        _pressOnSubtask = false;
        UpdateTodoReorderAvailability();
    }

    private void SubtaskRow_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SubtaskItem subtask })
        {
            _draggedSubtask = subtask;
            _draggedOwner = FindOwnerTodo(sender);
            _subtaskDragActive = true;
            UpdateTodoReorderAvailability();
            if (sender is Grid row)
            {
                // 拖动中的行给一块圆角底色，别让它只是半透明地悬在空中。
                row.Opacity = 0.85;
                row.Background = PaletteBrush("ItemCardBrush");
                _draggedRow = row;
            }
            else if (sender is UIElement element)
            {
                element.Opacity = 0.55;
            }

            args.Data.Properties[SubtaskDragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;

            if (_calendarExpanded && _draggedOwner is { } owner)
            {
                _calendarHostWindow?.Calendar.BeginExternalDrag(owner, subtask, args.Data);
            }
        }
    }

    // 子任务拖动时整个窗口都接受移动，避免指针划过行间空隙时闪“禁止”图标。
    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!_subtaskDragActive || !e.DataView.Properties.ContainsKey(SubtaskDragKey))
        {
            return;
        }

        ClearSubtaskDropMarker();
        e.Handled = true;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
    }

    private void Root_Drop(object sender, DragEventArgs e)
    {
        if (!_subtaskDragActive || !e.DataView.Properties.ContainsKey(SubtaskDragKey))
        {
            return;
        }

        e.Handled = true;
        ClearSubtaskDropMarker();
    }

    private Grid? _draggedRow;

    /// <summary>拖动结束后把源行的底色和透明度还原。</summary>
    private void RestoreDraggedRowVisual()
    {
        if (_draggedRow is not { } row)
        {
            return;
        }

        _draggedRow = null;
        try
        {
            row.Opacity = 1;
            row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        catch
        {
            // 行可能已经随列表重建被销毁，忽略即可。
        }
    }

    private void SubtaskRow_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Properties.ContainsKey(SubtaskDragKey))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            return;
        }

        e.Handled = true;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;

        if (sender is Grid row && TryGetSubtaskDropIndex(row, e, out var index) &&
            _draggedOwner is { } owner && _draggedSubtask is { } dragged &&
            index != owner.Subtasks.IndexOf(dragged))
        {
            SetSubtaskDropMarker(row, e.GetPosition(row).Y > row.ActualHeight / 2);
        }
        else
        {
            ClearSubtaskDropMarker();
        }
    }

    private void SubtaskRow_DropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        ClearSubtaskDropMarker();
        RestoreDraggedRowVisual();
        sender.Opacity = 1;
        _draggedSubtask = null;
        _draggedOwner = null;
        _subtaskDragActive = false;
        _pressOnSubtask = false;
        UpdateTodoReorderAvailability();
        _calendarHostWindow?.Calendar.EndExternalDrag();
    }

    private void SubtaskRow_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Properties.ContainsKey(SubtaskDragKey))
        {
            return;
        }

        e.Handled = true;
        ClearSubtaskDropMarker();
        if (sender is Grid row && TryGetSubtaskDropIndex(row, e, out var index) &&
            _draggedOwner is { } owner && _draggedSubtask is { } dragged)
        {
            // 先结束系统拖放，再改 ItemsSource，避免重建源行时丢失 DropCompleted。
            DispatcherQueue.TryEnqueue(() => ViewModel.MoveSubtaskTo(owner, dragged, index));
        }
    }

    private bool TryGetSubtaskDropIndex(Grid row, DragEventArgs e, out int index)
    {
        index = -1;
        if (_draggedOwner is not { } owner || _draggedSubtask is not { } dragged ||
            row.DataContext is not SubtaskItem target || ReferenceEquals(dragged, target) ||
            !ReferenceEquals(FindOwnerTodo(row), owner) ||
            (owner.IsCompletedSubtasksFolded && dragged.IsDone != target.IsDone))
        {
            return false;
        }

        var from = owner.Subtasks.IndexOf(dragged);
        var to = owner.Subtasks.IndexOf(target);
        if (from < 0 || to < 0)
        {
            return false;
        }

        var slot = e.GetPosition(row).Y > row.ActualHeight / 2 ? to + 1 : to;
        index = from < slot ? slot - 1 : slot;
        return true;
    }

    private Border? _subtaskDropMarker;
    private Grid? _subtaskDropMarkerRow;

    private void SetSubtaskDropMarker(Grid row, bool after)
    {
        if (!ReferenceEquals(_subtaskDropMarkerRow, row))
        {
            ClearSubtaskDropMarker();
            _subtaskDropMarkerRow = row;
            _subtaskDropMarker = new Border
            {
                Height = 2,
                Background = PaletteBrush("AccentBrush"),
                IsHitTestVisible = false,
            };
            Grid.SetColumnSpan(_subtaskDropMarker, row.ColumnDefinitions.Count);
            row.Children.Add(_subtaskDropMarker);
        }

        _subtaskDropMarker!.VerticalAlignment = after ? VerticalAlignment.Bottom : VerticalAlignment.Top;
    }

    private void ClearSubtaskDropMarker()
    {
        if (_subtaskDropMarker is { } marker)
        {
            _subtaskDropMarkerRow?.Children.Remove(marker);
        }
        _subtaskDropMarker = null;
        _subtaskDropMarkerRow = null;
    }

    private static bool IsInsideTagged(DependencyObject? start, string tag)
    {
        var current = start;
        while (current is not null)
        {
            if (current is FrameworkElement element && element.Tag is string value && value == tag)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static TodoItem? FindOwnerTodo(DependencyObject start)
    {
        var current = start;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: TodoItem item })
            {
                return item;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private SubtaskItem? _menuSubtask;

    private void SubtaskFlyout_Opening(object sender, object e)
    {
        _contextMenuOpen = true;
        CancelDockRetract();

        if (sender is MenuFlyout { Target: FrameworkElement target } &&
            target.DataContext is SubtaskItem subtask)
        {
            _menuSubtask = subtask;
            _menuItem = FindOwnerTodo(target);
        }
    }

    private async void SubtaskDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_menuSubtask is not { } subtask || _menuItem is not { } item)
        {
            return;
        }

        await ConfirmDeleteSubtaskAsync(item, subtask);
    }

    private async void SubtaskEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_menuSubtask is not { } subtask || _menuItem is not { } item)
        {
            return;
        }

        if (_subtaskEditor is not null)
        {
            TopmostDialogIfDocked(_subtaskEditor);
            _subtaskEditor.Activate();
            return;
        }

        var dialog = new SubtaskEditorDialog(
            _settings,
            subtask.Title,
            subtask.Note,
            subtask.DueAt,
            subtask.IsDone);
        _subtaskEditor = dialog;
        _suppressAddCommit = true;
        _dialogOpen = true;
        CancelDockRetract();
        try
        {
            dialog.ShowOver(_appWindow);
            TopmostDialogIfDocked(dialog);
            dialog.Activate();
            if (await dialog.Result)
            {
                ViewModel.UpdateSubtask(
                    item,
                    subtask,
                    dialog.SubtaskTitle,
                    dialog.SubtaskNote,
                    dialog.DueAt,
                    dialog.IsDone);
            }
        }
        finally
        {
            _suppressAddCommit = false;
            _dialogOpen = false;
            _subtaskEditor = null;
        }
    }

    private async Task ConfirmDeleteSubtaskAsync(TodoItem item, SubtaskItem subtask)
    {
        var dialog = CreateCardDialog("删除子任务", $"确定删除「{subtask.Title}」吗？", "删除");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            ViewModel.DeleteSubtask(item, subtask);
        }
    }

    /// <summary>弹框统一用卡片色板：和窗口主题、透明度保持一致。</summary>
    private ContentDialog CreateCardDialog(
        string title,
        object content,
        string primaryButtonText,
        bool primaryEnabled = true,
        ContentDialogButton defaultButton = ContentDialogButton.Close)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "取消",
            DefaultButton = defaultButton,
            IsPrimaryButtonEnabled = primaryEnabled,
        };

        // 弹框本身不继承主窗口的 RequestedTheme，浅色窗口在深色系统下会显示成白字。
        dialog.RequestedTheme = Root.RequestedTheme == ElementTheme.Default
            ? Appearance.ToElementTheme((ThemeMode)_settings.Current.ThemeMode)
            : Root.RequestedTheme;
        ThemePalette.ApplyTextControlPalette(dialog.Resources);

        // 弹框有可能落在独立弹层里，指针会离开主窗口；这期间别让窗口自动收回。
        dialog.Opened += (_, _) =>
        {
            _dialogOpen = true;
            CancelDockRetract();
        };
        dialog.Closed += (_, _) =>
        {
            _dialogOpen = false;
        };

        dialog.Resources["ContentDialogBackground"] = ThemePalette.CreateDialogAcrylicBrush(
            dialog.RequestedTheme == ElementTheme.Dark, CurrentTintMode());
        dialog.Resources["ContentDialogBorderBrush"] = Application.Current.Resources["CardStrokeBrush"];
        dialog.Resources["ContentDialogCornerRadius"] = new CornerRadius(8);
        dialog.Resources["ContentDialogSmokeFill"] = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00));
        return dialog;
    }

    // 悬停整张卡片时，同时显示新增子任务和星标操作。
    private void TodoCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border card)
        {
            return;
        }

        card.Background = (Brush)Application.Current.Resources["ItemCardHoverBrush"];
        SetSubtaskQuickAddHover(card, hovered: true);
        if (FindTaggedChild<Button>(card, "ItemActions") is { } star)
        {
            star.Opacity = 1;
            star.IsHitTestVisible = true;
        }
    }

    private void TodoCard_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border card)
        {
            return;
        }

        card.ClearValue(Border.BackgroundProperty);
        SetSubtaskQuickAddHover(card, hovered: false);

        // 星标只跟悬停显隐，标记后的状态由标题左侧的星形图标常驻表示。
        if (FindTaggedChild<Button>(card, "ItemActions") is { } star)
        {
            star.Opacity = 0;
            star.IsHitTestVisible = false;
        }
    }

    private static T? FindTaggedChild<T>(DependencyObject root, string tag) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && typed.Tag is string value && value == tag)
            {
                return typed;
            }

            if (FindTaggedChild<T>(child, tag) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    // 星标按钮每次被模板复用时不用额外处理：Opacity / IsHitTestVisible 都绑在 IsImportant 上，
    // 上下文菜单里标记重要后也能立刻亮起，不依赖悬停。

    private void QuickImportant_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TodoItem item })
        {
            ViewModel.ToggleImportant(item);
            UpdateFilterVisuals();

            // 不等绑定/列表刷新，直接给当前按钮一个即时反馈。
            if (sender is Button star)
            {
                // 指针就在这一行上，标记与否都先保持可见，移出时由 PointerExited 收回去。
                star.Opacity = 1;
                star.IsHitTestVisible = true;

                if (star.Content is FontIcon icon)
                {
                    icon.Glyph = item.IsImportant ? "\uE735" : "\uE734";
                    icon.Foreground = (Brush)Application.Current.Resources[
                        item.IsImportant ? "AccentBrush" : "TextMutedBrush"];
                }
            }
        }
    }

    // 左下角开关：一次展开/收起当前列表里所有带子任务的行。
    private void ToggleAllSubtasks_Click(object sender, RoutedEventArgs e)
    {
        var expand = !ViewModel.AreAllVisibleSubtasksExpanded;

        foreach (var item in ViewModel.Items)
        {
            if (!item.HasSubtasks)
            {
                continue;
            }

            item.SubtasksExpanded = expand;
            if (!expand)
            {
                CloseSubtaskComposerIfCollapsed(item);
            }
        }

        ViewModel.NotifySubtaskExpansionChanged();
        SaveExpandedSubtasks();
    }

    private async void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.DoneCount == 0)
        {
            return;
        }

        if (_settings.Current.ConfirmBeforeDelete)
        {
            var dialog = CreateCardDialog(
                "清除已完成",
                $"确定删除 {ViewModel.DoneCount} 条已完成待办吗？",
                "清除");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            ViewModel.ClearCompleted();
            UpdateFilterVisuals();
            return;
        }

        var removed = ViewModel.ClearCompleted();
        UpdateFilterVisuals();
        if (removed.Count > 0)
        {
            ShowUndo($"已清除 {removed.Count} 条已完成", removed);
        }
    }

    private TodoItem? _menuItem;

    private void RowFlyout_Closed(object sender, object e) => _contextMenuOpen = false;

    private void SubtaskFlyout_Closed(object sender, object e) => _contextMenuOpen = false;

    private void RowFlyout_Opening(object sender, object e)
    {
        _contextMenuOpen = true;
        CancelDockRetract();

        if (sender is not MenuFlyout { Target: FrameworkElement target } flyout)
        {
            return;
        }

        _menuItem = target.DataContext as TodoItem;

        foreach (var entry in flyout.Items)
        {
            if (_menuItem is null)
            {
                break;
            }

            if (entry is MenuFlyoutSubItem { Text: "截止时间" } dueMenu)
            {
                var hasDue = _menuItem.DueAt is not null;
                foreach (var subEntry in dueMenu.Items)
                {
                    if (subEntry is MenuFlyoutSeparator sep)
                    {
                        sep.Visibility = hasDue ? Visibility.Visible : Visibility.Collapsed;
                    }
                    else if (subEntry is MenuFlyoutItem { Text: "清除时间" } clearItem)
                    {
                        clearItem.Visibility = hasDue ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            }
            else if (entry is MenuFlyoutSubItem { Text: "设置颜色" } colorMenu)
            {
                PopulateTagColorMenu(colorMenu, _menuItem);
            }
            else if (entry is MenuFlyoutItem { Tag: "ToggleHideCompletedSubtasks" } hideCompletedItem)
            {
                hideCompletedItem.Visibility = _menuItem.HasSubtasks
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                hideCompletedItem.Text = _menuItem.IsCompletedSubtasksFolded
                    ? "展开已完成子任务"
                    : "折叠已完成子任务";
            }
            else if (entry is MenuFlyoutItem { Text: "10 分钟后再提醒" } snooze)
            {
                // 没有截止时间或已完成就没有提醒可推迟。
                snooze.Visibility = (_menuItem.IsDone || _menuItem.DueAt is null)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
        }
    }

    private static TimeSpan DefaultScheduleTime(DateTime? current)
    {
        if (current is { } due)
        {
            return due.TimeOfDay;
        }

        var minutes = (int)Math.Round(DateTime.Now.TimeOfDay.TotalMinutes / 5.0) * 5;
        return TimeSpan.FromMinutes(minutes % (24 * 60));
    }

    private void SubtaskNote_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb)
        {
            SyncSubtaskNoteToolTip(tb);
        }
    }

    private void SubtaskNote_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) =>
        SyncSubtaskNoteToolTip(sender);

    private static void SyncSubtaskNoteToolTip(TextBlock tb)
    {
        if (tb.IsTextTrimmed && !string.IsNullOrWhiteSpace(tb.Text))
        {
            ToolTipService.SetToolTip(tb, new ToolTip
            {
                Content = new TextBlock
                {
                    Text = tb.Text,
                    MaxWidth = 280,
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }
        else
        {
            ToolTipService.SetToolTip(tb, null);
        }
    }

    private void RowDueToday_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            ViewModel.ScheduleAt(item, DateTime.Today + DefaultScheduleTime(item.DueAt));
            UpdateFilterVisuals();
        }
    }

    private void RowDueTomorrow_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            ViewModel.ScheduleAt(item, DateTime.Today.AddDays(1) + DefaultScheduleTime(item.DueAt));
            UpdateFilterVisuals();
        }
    }

    private void RowDueNextMonday_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            var delta = ((int)DayOfWeek.Monday - (int)DateTime.Today.DayOfWeek + 7) % 7;
            if (delta == 0)
            {
                delta = 7;
            }

            ViewModel.ScheduleAt(item, DateTime.Today.AddDays(delta) + DefaultScheduleTime(item.DueAt));
            UpdateFilterVisuals();
        }
    }

    private async void RowDuePick_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is not { } item)
        {
            return;
        }

        _dialogOpen = true;
        CancelDockRetract();
        try
        {
            var (confirmed, dueAt) = await SubtaskDuePrompt.ShowAsync(
                Root.XamlRoot, Root.RequestedTheme, item.DueAt, "设置截止时间", CurrentTintMode());
            if (!confirmed)
            {
                return;
            }

            if (dueAt is { } value)
            {
                ViewModel.ScheduleAt(item, value);
            }
            else
            {
                ViewModel.ClearDue(item);
            }

            UpdateFilterVisuals();
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void RowDueClear_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            ViewModel.ClearDue(item);
            UpdateFilterVisuals();
        }
    }

    private const string CircleIconPath =
        "M10,10 m-9,0 a9,9 0 1,0 18,0 a9,9 0 1,0 -18,0 Z";

    private const string NoColorIconPath =
        "F0 M10,10 m-9,0 a9,9 0 1,0 18,0 a9,9 0 1,0 -18,0 Z " +
        "M10,10 m-7,0 a7,7 0 1,0 14,0 a7,7 0 1,0 -14,0 Z";

    private void RefreshTagButtonLabels()
    {
        for (var i = 0; i < _tagButtons.Count; i++)
        {
            var label = _settings.GetTagName(i);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_tagButtons[i], label);
            var custom = _settings.GetCustomTagName(i);
            ToolTipService.SetToolTip(_tagButtons[i], custom.Length > 0 ? custom : null);
        }
    }

    private void PopulateTagColorMenu(MenuFlyoutSubItem menu, TodoItem item)
    {
        menu.Items.Clear();
        menu.Items.Add(CreateTagColorItem("无颜色", string.Empty, -1, item, null));

        for (var i = 0; i < MainViewModel.TagColors.Length; i++)
        {
            menu.Items.Add(CreateTagColorItem(
                _settings.GetTagName(i),
                _settings.GetCustomTagName(i),
                i,
                item,
                ParseHexColor(MainViewModel.TagColors[i])));
        }
    }

    private ToggleMenuFlyoutItem CreateTagColorItem(
        string accessibleName,
        string displayText,
        int tagIndex,
        TodoItem item,
        Color? color)
    {
        var entry = new ToggleMenuFlyoutItem
        {
            Text = displayText,
            IsChecked = item.TagIndex == tagIndex,
            Icon = new PathIcon
            {
                Data = ToGeometry(color is null ? NoColorIconPath : CircleIconPath),
                Foreground = color is { } value
                    ? new SolidColorBrush(value)
                    : (Brush)Application.Current.Resources["TextMutedBrush"],
            },
        };

        AutomationProperties.SetName(entry, accessibleName);

        entry.Click += (_, _) =>
        {
            ViewModel.SetTag(item, tagIndex);
            UpdateFilterVisuals();
        };

        return entry;
    }

    private static Color ParseHexColor(string hex) => Color.FromArgb(
        255,
        Convert.ToByte(hex.Substring(1, 2), 16),
        Convert.ToByte(hex.Substring(3, 2), 16),
        Convert.ToByte(hex.Substring(5, 2), 16));

    private static Geometry ToGeometry(string path) =>
        (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), path);

    private void FocusSubtaskAddBox(TodoItem item)
    {
        if (TodoList.ContainerFromItem(item) is not DependencyObject container)
        {
            return;
        }

        if (FindTaggedChild<TextBox>(container, "SubtaskAddBox") is { } box)
        {
            box.Focus(FocusState.Programmatic);
        }
    }

    private void SubtaskAddBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            if (_textComposing)
            {
                return;
            }

            e.Handled = true;
            CommitSubtaskAdd(box, keepOpen: true);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            box.Text = string.Empty;
            _subtaskAddBox = null;
            if (box.DataContext is TodoItem item)
            {
                CloseSubtaskAdd(item);
            }
        }
    }

    private TextBox? _subtaskAddBox;

    private void SubtaskAddBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            _subtaskAddBox = box;
            AttachComposerMenu(box);
        }
    }

    private void SubtaskAddBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        // 右键菜单弹出时焦点会被抢走，菜单关掉后还回来；隔一拍再判定，
        // 菜单还开着就等它关闭，期间不提交、不收起。
        ScheduleComposerFocusCheck(
            () => IsWithinOrSelf(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject, box),
            () => CommitSubtaskAdd(box, keepOpen: false),
            () =>
            {
                if (box.IsLoaded && box.DataContext is TodoItem { SubtaskAddActive: true })
                {
                    box.Focus(FocusState.Programmatic);
                }
            });
    }

    private void SubtaskAddCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Parent: Grid row } &&
            FindTaggedChild<TextBox>(row, "SubtaskAddBox") is { } box)
        {
            CommitSubtaskAdd(box, keepOpen: false);
        }
    }

    // 窗口失活时 TextBox 不触发 LostFocus，这里补一次离焦提交。
    private void CommitSubtaskAddDraft()
    {
        if (_subtaskAddBox is { } box)
        {
            CommitSubtaskAdd(box, keepOpen: false);
        }
    }

    private void CommitSubtaskAdd(TextBox box, bool keepOpen)
    {
        if (!keepOpen && ReferenceEquals(box, _subtaskAddBox))
        {
            _subtaskAddBox = null;
        }

        // 模板已经回收/收起时别再往旧条目上加。
        if (!box.IsLoaded || box.DataContext is not TodoItem item)
        {
            return;
        }

        var title = box.Text.Trim();
        if (title.Length > 0)
        {
            ViewModel.AddSubtask(item, title);
            box.Text = string.Empty;
            SaveExpandedSubtasks();
        }

        // 回车提交后保留输入框，方便连续加；离焦或 Esc 才收起。
        if (keepOpen)
        {
            item.SubtaskAddActive = true;
            box.Focus(FocusState.Programmatic);
        }
        else
        {
            CloseSubtaskAdd(item);
        }
    }

    private void CloseSubtaskAdd(TodoItem item)
    {
        item.SubtaskAddActive = false;
        if (!item.HasSubtasks && item.SubtasksExpanded)
        {
            item.SubtasksExpanded = false;
            CloseSubtaskComposerIfCollapsed(item);
            ViewModel.NotifySubtaskExpansionChanged();
            SaveExpandedSubtasks();
        }
    }

    private void RowEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            _ = EditItemAsync(item);
        }
    }

    private void RowSnooze_Click(object sender, RoutedEventArgs e)
    {
        if (_menuItem is { } item)
        {
            ViewModel.Snooze(item, 10);
            ShowToast($"{item.Title}：10 分钟后再提醒");
        }
    }

    private void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        _ = ConfirmDeleteAsync();
    }

    private async Task ConfirmDeleteAsync()
    {
        if (_menuItem is not { } item)
        {
            return;
        }

        var label = item.Title.Length > 18 ? item.Title[..18] + "…" : item.Title;
        if (_settings.Current.ConfirmBeforeDelete)
        {
            var dialog = CreateCardDialog("删除待办", $"确定删除「{label}」吗？", "删除");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            ViewModel.Delete(item);
            UpdateFilterVisuals();
            return;
        }

        ViewModel.Delete(item);
        UpdateFilterVisuals();
        ShowUndo($"已删除「{label}」", new List<TodoItem> { item });
    }

    private async Task EditItemAsync(TodoItem item, AppWindow? owner = null)
    {
        var dialog = new TodoEditorDialog(_settings, item);

        var saved = await ShowEditorAsync(dialog, owner);
        RestoreOwnerFocus(owner);
        if (saved)
        {
            ViewModel.ApplyEdit(
                item, dialog.TodoTitle, dialog.DueAt, dialog.Recurrence, dialog.IsImportant, dialog.TagIndex, dialog.TodoNote);
            ViewModel.ApplySubtasks(item, dialog.Subtasks);
            UpdateFilterVisuals();
        }
    }

    /// <summary>
    /// 编辑窗是独立窗口，关闭后系统会把焦点还给主窗口；从日历打开时要把日历重新提到最前，
    /// 否则日历会被主窗口盖住，看起来像「保存后日历消失了」。
    /// </summary>
    private static void RestoreOwnerFocus(AppWindow? owner)
    {
        if (owner is null)
        {
            return;
        }

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(owner.Id);
        if (hwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(hwnd))
        {
            NativeMethods.SetForegroundWindow(hwnd);
        }
    }

    private void TodoList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var previous = _pendingReorderSnapshot;
        _pendingReorderSnapshot = null;
        if (previous is null)
        {
            return;
        }

        _calendarHostWindow?.Calendar.EndExternalDrag();
        var ordered = ViewModel.Items.ToList();
        if (!ordered.SequenceEqual(previous))
        {
            _quickUndoStack.Push(("拖动排序", () => ViewModel.RestoreReorder(previous)));
        }

        DispatcherQueue.TryEnqueue(() => ViewModel.PersistReorder(ordered));
    }
}
