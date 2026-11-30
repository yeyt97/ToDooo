using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using ToDooo.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace ToDooo.Views;

/// <summary>
/// 日历侧栏下半部分（倒数日）相关的交互：
/// 上下分隔条拖动调节高度、把日程拖进倒数日框直接生成、生成后的撤销浮窗。
/// </summary>
public sealed partial class CalendarWindow
{
    // ---- 上下分隔条拖动 ------------------------------------------------------

    private bool _splitterDragging;
    private double _splitterStartY;
    private double _splitterStartUpper;

    private void PanelSplitter_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        _setCursor?.Invoke(Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth);

    private void PanelSplitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging)
        {
            _setCursor?.Invoke(null);
        }
    }

    private void PanelSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var total = UpperRow.ActualHeight + LowerRow.ActualHeight;
        if (total <= 0)
        {
            return;
        }

        _splitterStartUpper = UpperRow.ActualHeight;
        _splitterStartY = e.GetCurrentPoint(RightPanelGrid).Position.Y;
        _splitterDragging = ((UIElement)sender).CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void PanelSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging)
        {
            return;
        }

        var total = UpperRow.ActualHeight + LowerRow.ActualHeight;
        if (total <= 0)
        {
            return;
        }

        var delta = e.GetCurrentPoint(RightPanelGrid).Position.Y - _splitterStartY;
        var minUpper = Math.Max(80, total * 0.2);
        var maxUpper = total - Math.Max(80, total * 0.2);
        var upper = Math.Clamp(_splitterStartUpper + delta, minUpper, maxUpper);

        UpperRow.Height = new GridLength(upper, GridUnitType.Pixel);
        LowerRow.Height = new GridLength(total - upper, GridUnitType.Pixel);
        e.Handled = true;
    }

    private void PanelSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging)
        {
            return;
        }

        _splitterDragging = false;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        _setCursor?.Invoke(null);
        e.Handled = true;
    }

    private void PanelSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        _splitterDragging = false;

    // ---- 左右分隔条：调侧栏与日历的宽度占比 ----------------------------------

    private bool _sideSplitterDragging;
    private double _sideSplitterStartX;
    private double _sideSplitterStartWidth;

    private void SideSplitter_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        _setCursor?.Invoke(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);

    private void SideSplitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_sideSplitterDragging)
        {
            _setCursor?.Invoke(null);
        }
    }

    private void SideSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_rightPanelCollapsed ||
            !e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _sideSplitterStartX = e.GetCurrentPoint(BodyGrid).Position.X;
        _sideSplitterStartWidth = LeftColumn.ActualWidth;
        _sideSplitterDragging = ((UIElement)sender).CapturePointer(e.Pointer);
        SideSplitterBar.Opacity = 1;
        e.Handled = true;
    }

    private void SideSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_sideSplitterDragging)
        {
            return;
        }

        // 只分列宽，不动窗口：窗口宽度保持不变，拖动改的是「侧栏 / 日历」各自的占比。
        var available = LeftColumn.ActualWidth + RightColumn.ActualWidth;
        if (available <= 0)
        {
            return;
        }

        var delta = e.GetCurrentPoint(BodyGrid).Position.X - _sideSplitterStartX;
        var maxLeft = Math.Max(MinDrawerDragWidth, available - MinCalendarDragWidth);

        // 取整到整像素：列宽带小数时，分隔条和右边的日历卡片会各自按自己的方式取整，
        // 手柄看着就会往一边偏。整列都是整数宽度时，两侧留白才是严格相等的。
        var width = Math.Round(Math.Clamp(_sideSplitterStartWidth + delta, MinDrawerDragWidth, maxLeft));

        LeftColumn.Width = new GridLength(width);
        RightColumn.Width = new GridLength(1, GridUnitType.Star);
        _calendarWidthDuringDrawerResize = null;
        e.Handled = true;
    }

    private void SideSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_sideSplitterDragging)
        {
            return;
        }

        _sideSplitterDragging = false;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        _setCursor?.Invoke(null);
        SideSplitterBar.Opacity = 0.55;

        var width = LeftColumn.ActualWidth;
        if (width <= 0)
        {
            e.Handled = true;
            return;
        }

        _savedDrawerLogicalWidth = Math.Round(width);
        if (_settings is not null)
        {
            _settings.Current.CalendarDrawerWidth = Math.Round(width);
            _settings.Save();
        }

        e.Handled = true;
    }

    private void SideSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _sideSplitterDragging = false;
        SideSplitterBar.Opacity = 0.55;
    }

    // ---- 把日程拖进倒数日框直接创建 -----------------------------------------

    /// <summary>
    /// 从日程那边拖过来、且指针已经压到倒数日卡片上时记下的待创建项。
    /// 单独存一份是因为松手时 <c>_draggedEvent</c> 可能已经被 Root_Drop 之类先清掉了。
    /// </summary>
    private CalendarEvent? _pendingCountdownEvent;
    private DateTime? _pendingCountdownDate;
    private bool _countdownDropsWired;

    /// <summary>
    /// 倒数日框的拖放总入口：拖一条日程进来 = 按日程标题和「拖起的那天」新建倒数日；
    /// 拖一条倒数日进来 = 调整排序。两种共用一套高亮反馈。
    /// </summary>
    public void WireCountdownDrops()
    {
        if (_countdownDropsWired)
        {
            return;
        }

        _countdownDropsWired = true;

        // 空白处也要能接收落点，StackPanel 默认没有背景就命中不了。
        CountdownPanel.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        foreach (var target in new UIElement[] { CountdownDropZone, CountdownScroll, CountdownPanel })
        {
            target.AllowDrop = true;
            target.DragOver += CountdownDrop_DragOver;
            target.DragLeave += CountdownDrop_DragLeave;
            target.Drop += CountdownDrop_Drop;
        }

        // 兜底：万一某个子元素先把拖放事件吃掉（或它的命中区域比看起来小），
        // 只要指针确实压在倒数日卡片范围内，就在窗口根节点上再拦一道。
        Root.AddHandler(UIElement.DragOverEvent, new DragEventHandler(CountdownRoot_DragOver), handledEventsToo: true);
        Root.AddHandler(UIElement.DropEvent, new DragEventHandler(CountdownRoot_Drop), handledEventsToo: true);
    }

    /// <summary>把拖动源声明的操作原样接住：只写 Copy 而源声明 Move 时交集是 None，松手不会触发 Drop。</summary>
    private static DataPackageOperation AcceptFrom(DataPackageOperation requested) =>
        requested == DataPackageOperation.None ? DataPackageOperation.Copy : requested;

    private bool IsPointerOverCountdownCard(DragEventArgs e)
    {
        if (CountdownDropZone.ActualWidth <= 0 || CountdownDropZone.ActualHeight <= 0)
        {
            return false;
        }

        var point = e.GetPosition(CountdownDropZone);
        return point.X >= 0 && point.Y >= 0 &&
               point.X <= CountdownDropZone.ActualWidth && point.Y <= CountdownDropZone.ActualHeight;
    }

    /// <summary>记下「拖进来的这条日程」，松手时用它建倒数日。</summary>
    private void RememberCountdownCandidate()
    {
        if (_draggedEvent is null)
        {
            return;
        }

        _pendingCountdownEvent = _draggedEvent;
        _pendingCountdownDate = (_draggedEventDate ?? _draggedEvent.StartAt).Date;
    }

    private void ClearCountdownCandidate()
    {
        _pendingCountdownEvent = null;
        _pendingCountdownDate = null;
    }

    private void CountdownRoot_DragOver(object sender, DragEventArgs e)
    {
        // 指针不在倒数日卡片上就当场把候选清掉：否则拖进来又滑走的拖拽，
        // 松手落在日历格子上时会顺带多建一条倒数日。
        if (_countdownStore is null || _draggedEvent is null)
        {
            ClearCountdownCandidate();
            return;
        }

        if (!IsPointerOverCountdownCard(e))
        {
            ClearCountdownCandidate();
            SetCountdownCreateHint(false);
            return;
        }

        RememberCountdownCandidate();
        e.AcceptedOperation = AcceptFrom(e.DataView.RequestedOperation);
        SetCountdownCreateHint(true);
    }

    private void CountdownRoot_Drop(object sender, DragEventArgs e)
    {
        if (_pendingCountdownEvent is null || _countdownStore is null)
        {
            return;
        }

        // 再按落点核一次，位置不对就当没这回事。
        if (!IsPointerOverCountdownCard(e))
        {
            ClearCountdownCandidate();
            return;
        }

        e.Handled = true;
        CreateCountdownFromEvent();
    }

    private void CountdownDrop_DragOver(object sender, DragEventArgs e)
    {
        // 日程 → 新建倒数日。
        if (_draggedEvent is not null && _countdownStore is not null)
        {
            // 拖动源自己声明的是 Move（它在日历里还能用来改期）。这里如果只接受 Copy，
            // 系统算交集得到 None，松手时 Drop 根本不会触发，看着就像「拖过去没反应」。
            RememberCountdownCandidate();
            e.AcceptedOperation = AcceptFrom(e.DataView.RequestedOperation);
            e.Handled = true;
            SetCountdownCreateHint(true);
            return;
        }

        SetCountdownCreateHint(false);
        ClearCountdownCandidate();

        if (_draggedCountdownId is null || _countdownStore is null)
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;

        // 按指针的 Y 位置算出应该插到第几个位置（0..Count）。
        var point = e.GetPosition(CountdownPanel);
        var index = CountdownPanel.Children.Count;
        for (var i = 0; i < CountdownPanel.Children.Count; i++)
        {
            if (CountdownPanel.Children[i] is not FrameworkElement child)
            {
                continue;
            }

            var top = child.TransformToVisual(CountdownPanel).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            if (point.Y < top + (child.ActualHeight / 2))
            {
                index = i;
                break;
            }
        }

        if (index != _countdownDropIndex)
        {
            ClearCountdownDropHint();
            _countdownDropIndex = index;
            ApplyCountdownDropHint(index);
        }
    }

    /// <summary>用记下的那条日程真正建出倒数日，并给一条可撤销提示。</summary>
    private void CreateCountdownFromEvent()
    {
        if (_pendingCountdownEvent is not { } evt || _countdownStore is null)
        {
            return;
        }

        var target = _pendingCountdownDate ?? evt.StartAt.Date;
        ClearCountdownCandidate();
        _draggedEvent = null;
        _draggedEventDate = null;

        SetRightPanelCollapsed(false);
        var item = _countdownStore.Create(evt.Summary, target);
        _countdownPulseId = item.Id;
        PlayCountdownPulseIfNeeded();
    }

    private void CountdownDrop_DragLeave(object sender, DragEventArgs e)
    {
        ClearCountdownDropHint();

        // 只有真的离开整块倒数日卡片时才收掉「松手创建」提示，
        // 在卡片内部从列表滑到标题栏不该闪一下。
        if (ReferenceEquals(sender, CountdownDropZone))
        {
            SetCountdownCreateHint(false);
            ClearCountdownCandidate();
        }
    }

    private void CountdownDrop_Drop(object sender, DragEventArgs e)
    {
        ClearCountdownDropHint();
        SetCountdownCreateHint(false);

        // 情形一：拖进来一条日程 → 直接建倒数日。
        if (_pendingCountdownEvent is not null && _countdownStore is not null)
        {
            e.Handled = true;
            CreateCountdownFromEvent();
            return;
        }

        // 情形二：拖进来一条倒数日 → 调整顺序。
        var id = _draggedCountdownId;
        _draggedCountdownId = null;
        var targetIndex = _countdownDropIndex;

        if (id is null || _countdownStore is null || targetIndex < 0)
        {
            return;
        }

        var items = _countdownStore.Items;
        var from = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Id == id)
            {
                from = i;
                break;
            }
        }

        if (from < 0)
        {
            return;
        }

        // 目标索引是「插入到第几个」，源在自己前面时去掉自身占位。
        var to = targetIndex > from ? targetIndex - 1 : targetIndex;
        to = Math.Clamp(to, 0, Math.Max(0, items.Count - 1));
        if (to != from)
        {
            _countdownStore.Move(from, to);
        }

        e.Handled = true;
    }

    /// <summary>拖日程进来时把倒数日卡片点亮，并浮出「松手创建倒数日」提示。</summary>
    private void SetCountdownCreateHint(bool on)
    {
        if (CountdownDropHint.Visibility == (on ? Visibility.Visible : Visibility.Collapsed))
        {
            return;
        }

        CountdownDropHint.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        CountdownDropZone.BorderBrush = on
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : (Brush)Application.Current.Resources["ItemCardStrokeBrush"];
        CountdownDropZone.BorderThickness = new Thickness(on ? 1.5 : 1);
    }

    // ---- 倒数日拖动排序 -----------------------------------------------------

    private string? _draggedCountdownId;
    private int _countdownDropIndex = -1;

    private void ApplyCountdownDropHint(int index)
    {
        if (index < CountdownPanel.Children.Count && CountdownPanel.Children[index] is FrameworkElement target)
        {
            target.RenderTransform = new TranslateTransform { Y = 2 };
            target.Opacity = 0.55;
            return;
        }

        if (CountdownPanel.Children.Count > 0 &&
            CountdownPanel.Children[^1] is FrameworkElement last)
        {
            last.RenderTransform = new TranslateTransform { Y = -2 };
            last.Opacity = 0.55;
        }
    }

    private void ClearCountdownDropHint()
    {
        foreach (var child in CountdownPanel.Children)
        {
            if (child is FrameworkElement element)
            {
                element.RenderTransform = null;
                element.Opacity = 1;
            }
        }

        _countdownDropIndex = -1;
    }

    // ---- 倒数日拖到日历格子改日期 ------------------------------------------

    private string? _countdownPulseId;

    /// <summary>把一个倒数日改到指定日期；改完让那一行跳一下，提示日期变了。</summary>
    private void MoveCountdownToDate(string id, DateTime date)
    {
        if (_countdownStore?.Find(id) is not { } item)
        {
            return;
        }

        if (item.TargetDate.Date == date.Date)
        {
            return;
        }

        _countdownPulseId = id;
        var previousDate = item.TargetDate.Date;
        var title = item.Title;
        _countdownStore.Update(id, title, date);

        ShowCalendarUndo(
            $"「{title}」改到 {date:M月d日}",
            () => _countdownStore.Update(id, title, previousDate));
    }

    /// <summary>刷新完列表后调用：给刚改过日期的那一行放一个弹跳 + 高亮动画。</summary>
    private void PlayCountdownPulseIfNeeded()
    {
        var id = _countdownPulseId;
        _countdownPulseId = null;
        if (id is null)
        {
            return;
        }

        Grid? row = null;
        foreach (var child in CountdownPanel.Children)
        {
            if (child is Grid grid && (grid.Tag as string) == id)
            {
                row = grid;
                break;
            }
        }

        if (row is null)
        {
            return;
        }

        var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        row.RenderTransform = scale;
        row.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

        var baseColor = ((SolidColorBrush)Application.Current.Resources["LayerFillSecondaryBrush"]).Color;
        var flashBrush = new SolidColorBrush(Color.FromArgb(0x55, baseColor.R, baseColor.G, baseColor.B));
        var accent = ((SolidColorBrush)Application.Current.Resources["AccentBrush"]).Color;
        flashBrush.Color = Color.FromArgb(0x3C, accent.R, accent.G, accent.B);
        row.Background = flashBrush;

        var sb = new Storyboard();

        // 放大一点再回弹，像被"放"到了新日子上。
        foreach (var property in new[] { "ScaleX", "ScaleY" })
        {
            var grow = new DoubleAnimationUsingKeyFrames
            {
                EnableDependentAnimation = true,
            };
            grow.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)),
                Value = 1.045,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            grow.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)),
                Value = 1,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            Storyboard.SetTarget(grow, scale);
            Storyboard.SetTargetProperty(grow, property);
            sb.Children.Add(grow);
        }

        // 底色从强调色淡回原色。
        var fade = new ColorAnimation
        {
            From = flashBrush.Color,
            To = baseColor,
            Duration = new Duration(TimeSpan.FromMilliseconds(620)),
        };
        Storyboard.SetTarget(fade, flashBrush);
        Storyboard.SetTargetProperty(fade, "Color");
        sb.Children.Add(fade);

        sb.Completed += (_, _) =>
        {
            row.RenderTransform = null;
            row.Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"];
        };

        sb.Begin();
    }

    // ---- 窗内提示条（与主窗共用 UndoToastHost） -----------------------------

    private Controls.UndoToastHost? _undoHost;

    private Controls.UndoToastHost UndoHost =>
        _undoHost ??= new Controls.UndoToastHost(UndoStack, DispatcherQueue);

    private void ShowCalendarUndo(string message, Action onUndo, int? seconds = null) =>
        UndoHost.Show(message, onUndo, seconds ?? Math.Clamp(_settings?.Current.UndoToastSeconds ?? 4, 2, 30));
}
