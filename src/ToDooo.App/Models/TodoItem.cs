using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ToDooo.Models;

public enum TodoRecurrence
{
    None = 0,
    Daily = 1,
    Weekly = 2,
    Monthly = 3,
}

public partial class SubtaskItem : ObservableObject
{
    public long Id { get; set; }

    [ObservableProperty]
    private string title = string.Empty;

    [ObservableProperty]
    private string note = string.Empty;

    [ObservableProperty]
    private bool isDone;

    [ObservableProperty]
    private DateTime? dueAt;

    [ObservableProperty]
    private double sortOrder;

    [ObservableProperty]
    private bool dueNotified;

    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    public bool IsOverdue => !IsDone && DueAt is { } due && due < DateTime.Now;

    public string DueText => DueAt is { } due ? due.ToString("M/d HH:mm") : string.Empty;

    partial void OnDueAtChanged(DateTime? value) => RaiseDerived();

    partial void OnIsDoneChanged(bool value) => OnPropertyChanged(nameof(IsOverdue));

    partial void OnNoteChanged(string value) => OnPropertyChanged(nameof(HasNote));

    public void RaiseDerived()
    {
        OnPropertyChanged(nameof(IsOverdue));
        OnPropertyChanged(nameof(DueText));
    }
}

/// <summary>编辑弹窗里子任务的中间态：Id 为 0 表示这次新加的。</summary>
public sealed record SubtaskDraft(long Id, string Title, bool Done, DateTime? DueAt = null, string Note = "");

public partial class TodoItem : ObservableObject
{
    public long Id { get; set; }

    [ObservableProperty]
    private string title = string.Empty;

    [ObservableProperty]
    private string note = string.Empty;

    [ObservableProperty]
    private bool isDone;

    [ObservableProperty]
    private bool isImportant;

    [ObservableProperty]
    private DateTime? dueAt;

    [ObservableProperty]
    private TodoRecurrence recurrence;

    [ObservableProperty]
    private int tagIndex = -1;

    [ObservableProperty]
    private double sortOrder;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [ObservableProperty]
    private DateTime? completedAt;

    [ObservableProperty]
    private bool dueNotified;

    /// <summary>提醒被推迟到什么时候；为空表示没推迟。</summary>
    [ObservableProperty]
    private DateTime? snoozeUntil;

    /// <summary>
    /// 集成调用（td 命令行、将来的 MCP）的幂等键：同一个键只会落一条待办，
    /// agent 超时重试不会把人家的列表写成一堆重复项。界面上建的不带这个键。
    /// </summary>
    public string DedupeKey { get; set; } = string.Empty;

    [ObservableProperty]
    private bool subtasksExpanded;

    [ObservableProperty]
    private bool subtaskAddActive;

    public static bool AutoFoldCompletedSubtasks { get; set; } = true;

    /// <summary>手动折叠或展开；未指定时跟随全局设置。</summary>
    [ObservableProperty]
    private bool? completedSubtasksFoldOverride;

    /// <summary>在折叠已完成子任务模式下，是否临时展开查看已完成子任务。</summary>
    [ObservableProperty]
    private bool completedSubtasksPeeking;

    public ObservableCollection<SubtaskItem> Subtasks { get; } = new();

    public bool IsCompletedSubtasksFolded =>
        CompletedSubtasksFoldOverride ?? AutoFoldCompletedSubtasks;

    public IEnumerable<SubtaskItem> VisibleSubtasks =>
        IsCompletedSubtasksFolded && !CompletedSubtasksPeeking
            ? Subtasks.Where(item => !item.IsDone)
            : IsCompletedSubtasksFolded && CompletedSubtasksPeeking
                ? Subtasks.Where(item => !item.IsDone).Concat(Subtasks.Where(item => item.IsDone))
                : Subtasks;

    public bool ShowCompletedSubtaskFoldBar =>
        IsCompletedSubtasksFolded && SubtaskDoneCount > 0;

    public string CompletedSubtaskFoldText =>
        $"已完成 {SubtaskDoneCount} 项";

    public string CompletedSubtaskFoldGlyph =>
        CompletedSubtasksPeeking ? "\uE70E" : "\uE70D";

    public bool HasNote => !string.IsNullOrWhiteSpace(Note);

    public bool HasSubtasks => Subtasks.Count > 0;
    public int SubtaskDoneCount => Subtasks.Count(item => item.IsDone);

    public string SubtaskProgressText => $"{SubtaskDoneCount}/{Subtasks.Count}";

    /// <summary>
    /// 点卡片空白处能否展开出子任务区。没有子任务时展开只会得到一条空的「添加子任务」行，
    /// 所以只在确实有子任务、或有尚未落到数据里的草稿时才算可展开。
    /// </summary>
    public bool CanExpandSubtasks => HasSubtasks || SubtaskAddActive;

    public bool IsOverdue => !IsDone && DueAt is { } due && due < DateTime.Now;

    public string DueText
    {
        get
        {
            var parts = new List<string>(2);
            if (Recurrence != TodoRecurrence.None)
            {
                parts.Add(RecurrenceText);
            }

            // 卡片上只写日期时间：逾期与否由颜色表达，再写「截止」「已逾期」是重复信息。
            if (DueAt is { } due)
            {
                parts.Add(due.ToString("yyyy/M/d HH:mm"));
            }

            return string.Join(" · ", parts);
        }
    }

    public string RecurrenceText => Recurrence switch
    {
        TodoRecurrence.Daily => "每天",
        TodoRecurrence.Weekly => "每周",
        TodoRecurrence.Monthly => "每月",
        _ => string.Empty,
    };

    public string ImportantMenuText => IsImportant ? "取消重要标记" : "标记为重要";

    partial void OnIsDoneChanged(bool value) => RaiseDerived();

    partial void OnDueAtChanged(DateTime? value) => RaiseDerived();

    partial void OnRecurrenceChanged(TodoRecurrence value) => RaiseDerived();

    partial void OnIsImportantChanged(bool value) => OnPropertyChanged(nameof(ImportantMenuText));

    partial void OnNoteChanged(string value) => OnPropertyChanged(nameof(HasNote));

    public void RaiseDerived()
    {
        OnPropertyChanged(nameof(IsOverdue));
        OnPropertyChanged(nameof(DueText));
        OnPropertyChanged(nameof(RecurrenceText));
    }

    partial void OnCompletedSubtasksFoldOverrideChanged(bool? value)
    {
        if (!IsCompletedSubtasksFolded)
        {
            CompletedSubtasksPeeking = false;
        }

        RaiseSubtasksChanged();
    }

    partial void OnCompletedSubtasksPeekingChanged(bool value) => RaiseSubtasksChanged();

    // 草稿输入框是否在场只影响空白处点击能否展开，不牵动子任务区的其他派生状态。
    partial void OnSubtaskAddActiveChanged(bool value) => OnPropertyChanged(nameof(CanExpandSubtasks));

    internal void OnVisibleSubtaskOrderChanged() => OnPropertyChanged(nameof(VisibleSubtasks));

    public void RaiseSubtasksChanged()
    {
        OnPropertyChanged(nameof(HasSubtasks));
        OnPropertyChanged(nameof(CanExpandSubtasks));
        OnPropertyChanged(nameof(SubtaskDoneCount));
        OnPropertyChanged(nameof(SubtaskProgressText));
        OnPropertyChanged(nameof(VisibleSubtasks));
        OnPropertyChanged(nameof(ShowCompletedSubtaskFoldBar));
        OnPropertyChanged(nameof(CompletedSubtaskFoldText));
        OnPropertyChanged(nameof(CompletedSubtaskFoldGlyph));
    }

    public TodoItem CreateNextOccurrence(DateTime nextDue)
    {
        var next = new TodoItem
        {
            Title = Title,
            Note = Note,
            IsImportant = IsImportant,
            Recurrence = Recurrence,
            TagIndex = TagIndex,
            DueAt = nextDue,
            SortOrder = SortOrder + 0.5,
            CreatedAt = DateTime.Now,
        };

        // 重复任务的下一轮把子任务带上，保留相对父任务的时间差。
        var shift = DueAt is { } oldDue ? nextDue - oldDue : TimeSpan.Zero;
        foreach (var subtask in Subtasks)
        {
            next.Subtasks.Add(new SubtaskItem
            {
                Title = subtask.Title,
                Note = subtask.Note,
                SortOrder = subtask.SortOrder,
                DueAt = subtask.DueAt is { } subtaskDue ? subtaskDue + shift : null,
            });
        }

        return next;
    }
}
