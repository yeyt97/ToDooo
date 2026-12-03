using ToDooo.Models;
using ToDooo.Services;
using ToDooo.ViewModels;
using Xunit;

namespace ToDooo.Tests;

public sealed class TodoViewModelTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"todooo-test-{Guid.NewGuid():N}.db");

    private readonly TodoRepository _repository;
    private readonly MainViewModel _viewModel;

    public TodoViewModelTests()
    {
        _repository = new TodoRepository(_dbPath);
        _repository.Initialize();
        _viewModel = new MainViewModel(_repository);
        _viewModel.Load();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // 测试清理失败不影响结果
            }
        }
    }

    [Fact]
    public void Add_PutsNewItemOnTop()
    {
        _viewModel.Add("第一条");
        _viewModel.Add("第二条");

        Assert.Equal(new[] { "第二条", "第一条" }, _viewModel.Items.Select(x => x.Title));
        Assert.Equal(2, _viewModel.AllCount);
    }

    [Fact]
    public void Search_FiltersByTitle()
    {
        _viewModel.Add("买牛奶");
        _viewModel.Add("交周报");

        _viewModel.SetSearch("牛奶");

        Assert.Single(_viewModel.Items);
        Assert.Equal("买牛奶", _viewModel.Items[0].Title);
        Assert.Equal("没有找到匹配的待办", _viewModel.EmptyTitle);
    }

    [Fact]
    public void TagAndFilter_Combine()
    {
        var a = new TodoItem { Title = "重要红色", IsImportant = true, TagIndex = 0 };
        var b = new TodoItem { Title = "普通红色", TagIndex = 0 };
        var c = new TodoItem { Title = "重要蓝色", IsImportant = true, TagIndex = 1 };
        _viewModel.AddItem(a);
        _viewModel.AddItem(b);
        _viewModel.AddItem(c);

        _viewModel.SelectTag(0);
        _viewModel.SetFilter(TodoFilter.Important);

        Assert.Single(_viewModel.Items);
        Assert.Equal("重要红色", _viewModel.Items[0].Title);
    }

    [Fact]
    public void DoneRange_FiltersByCompletedAt()
    {
        var now = _viewModel.Clock();
        var today = now.Date;

        var doneToday = new TodoItem { Title = "今天完成", IsDone = true, CompletedAt = now };
        var doneYesterday = new TodoItem { Title = "昨天完成", IsDone = true, CompletedAt = today.AddDays(-1).AddHours(10) };
        var doneOld = new TodoItem { Title = "上个月完成", IsDone = true, CompletedAt = today.AddDays(-40) };
        _viewModel.AddItem(doneToday);
        _viewModel.AddItem(doneYesterday);
        _viewModel.AddItem(doneOld);

        _viewModel.SetFilter(TodoFilter.Done);
        Assert.Equal(3, _viewModel.Items.Count);

        _viewModel.SetDoneRange(DoneRange.Today);
        Assert.Single(_viewModel.Items);
        Assert.Equal("今天完成", _viewModel.Items[0].Title);

        _viewModel.SetDoneRange(DoneRange.Yesterday);
        Assert.Single(_viewModel.Items);
        Assert.Equal("昨天完成", _viewModel.Items[0].Title);

        _viewModel.SetDoneRange(DoneRange.All);
        Assert.Equal(3, _viewModel.Items.Count);
    }

    [Fact]
    public void DoneRange_IgnoresSmartView()
    {
        var now = _viewModel.Clock();
        var item = new TodoItem { Title = "完成但今天到期", IsDone = true, CompletedAt = now, DueAt = now };
        _viewModel.AddItem(item);

        // 先选智能视图「今天」，再切到已完成：智能视图不应再影响结果。
        _viewModel.ToggleSmartView(SmartView.Today);
        _viewModel.SetFilter(TodoFilter.Done);

        Assert.Equal(-1, _viewModel.SelectedSmartView);
        Assert.Single(_viewModel.Items);
    }

    [Fact]
    public void DoneRange_ResetsWhenLeavingDoneView()
    {
        var now = _viewModel.Clock();
        _viewModel.AddItem(new TodoItem { Title = "今天完成", IsDone = true, CompletedAt = now });

        _viewModel.SetFilter(TodoFilter.Done);
        _viewModel.SetDoneRange(DoneRange.Today);
        Assert.Equal((int)DoneRange.Today, _viewModel.SelectedDoneRange);

        _viewModel.SetFilter(TodoFilter.All);
        Assert.Equal(0, _viewModel.SelectedDoneRange);
    }

    [Fact]
    public void CompletingRecurring_CreatesNextOccurrence()
    {
        var item = new TodoItem
        {
            Title = "每天喝水",
            Recurrence = TodoRecurrence.Daily,
            DueAt = DateTime.Now.AddHours(-2),
        };
        _viewModel.AddItem(item);

        _viewModel.SetDone(item, true);

        Assert.Equal(2, _viewModel.AllCount);
        var next = _viewModel.AllItems.Single(x => x.Id != item.Id);
        Assert.False(next.IsDone);
        Assert.True(next.DueAt > DateTime.Now);
    }

    [Fact]
    public void Reorder_PersistsAcrossReload()
    {
        _viewModel.Add("A");
        _viewModel.Add("B");
        _viewModel.Add("C");

        var reordered = _viewModel.Items.ToList();
        reordered.Reverse();
        _viewModel.PersistReorder(reordered);

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        Assert.Equal(new[] { "A", "B", "C" }, reloaded.Items.Select(x => x.Title));
    }

    [Fact]
    public void Delete_ThenRestore_BringsItemBack()
    {
        _viewModel.Add("临时任务");
        var item = _viewModel.Items[0];

        var removed = _viewModel.Delete(item);
        Assert.Empty(_viewModel.Items);

        _viewModel.Restore(new[] { removed });
        Assert.Single(_viewModel.Items);
        Assert.Equal("临时任务", _viewModel.Items[0].Title);
    }

    [Fact]
    public void ClearCompleted_ReturnsRemovedItems()
    {
        _viewModel.Add("一");
        _viewModel.Add("二");
        var first = _viewModel.AllItems.Single(x => x.Title == "一");
        _viewModel.SetDone(first, true);

        var removed = _viewModel.ClearCompleted();

        Assert.Single(removed);
        Assert.Equal("一", removed[0].Title);
        Assert.Single(_viewModel.AllItems);
        Assert.Equal(0, _viewModel.DoneCount);
    }

    [Fact]
    public void DueText_LeavesOverdueToColour()
    {
        var item = new TodoItem { Title = "逾期任务", DueAt = DateTime.Now.AddHours(-1) };

        // 逾期只靠颜色区分，文字里不再出现「截止」「已逾期」。
        Assert.True(item.IsOverdue);
        Assert.DoesNotContain("已逾期", item.DueText);
        Assert.DoesNotContain("截止", item.DueText);
        Assert.Equal(item.DueAt!.Value.ToString("yyyy/M/d HH:mm"), item.DueText);
    }

    [Fact]
    public void Repository_RoundTripsAllFields()
    {
        var item = new TodoItem
        {
            Title = "完整字段",
            IsImportant = true,
            TagIndex = 3,
            Recurrence = TodoRecurrence.Weekly,
            DueAt = new DateTime(2026, 12, 1, 9, 30, 0),
        };
        _repository.Add(item);

        var loaded = _repository.GetAll().Single();

        Assert.Equal(item.Title, loaded.Title);
        Assert.True(loaded.IsImportant);
        Assert.Equal(3, loaded.TagIndex);
        Assert.Equal(TodoRecurrence.Weekly, loaded.Recurrence);
        Assert.Equal(item.DueAt, loaded.DueAt);
    }

    [Fact]
    public void Subtasks_PersistWithProgress()
    {
        var item = new TodoItem { Title = "搬家" };
        item.Subtasks.Add(new SubtaskItem { Title = "打包", SortOrder = 0 });
        item.Subtasks.Add(new SubtaskItem { Title = "叫车", SortOrder = 1 });
        _viewModel.AddItem(item);

        Assert.True(item.HasSubtasks);
        Assert.Equal("0/2", item.SubtaskProgressText);

        _viewModel.SetSubtaskDone(item, item.Subtasks[0], true);

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        var loaded = reloaded.AllItems.Single();
        Assert.Equal(new[] { "打包", "叫车" }, loaded.Subtasks.Select(x => x.Title));
        Assert.True(loaded.Subtasks[0].IsDone);
        Assert.Equal("1/2", loaded.SubtaskProgressText);
    }

    [Fact]
    public void CompletingParent_CompletesSubtasks()
    {
        var item = new TodoItem { Title = "周报" };
        item.Subtasks.Add(new SubtaskItem { Title = "写正文", SortOrder = 0 });
        item.Subtasks.Add(new SubtaskItem { Title = "配图", SortOrder = 1 });
        _viewModel.AddItem(item);

        _viewModel.SetDone(item, true);
        Assert.All(item.Subtasks, subtask => Assert.True(subtask.IsDone));
        Assert.Equal("2/2", item.SubtaskProgressText);

        _viewModel.SetDone(item, false);
        Assert.All(item.Subtasks, subtask => Assert.False(subtask.IsDone));
    }

    [Fact]
    public void CanExpandSubtasks_TracksRealSubtasksAndDraft()
    {
        var item = new TodoItem { Title = "无子任务" };

        // 没子任务时点空白处不该展开，否则只会得到一条空的添加行。
        Assert.False(item.CanExpandSubtasks);

        item.Subtasks.Add(new SubtaskItem { Title = "子任务", SortOrder = 0 });
        Assert.True(item.CanExpandSubtasks);

        // 撤销后槽位已在场，此时仍可展开，否则刚撤掉的草稿就再也点不回来。
        item.SubtaskAddActive = true;
        Assert.True(item.CanExpandSubtasks);

        item.SubtaskAddActive = false;
        item.Subtasks.Clear();
        Assert.False(item.CanExpandSubtasks);
    }

    [Fact]
    public void CanExpandSubtasks_RaisesPropertyChanged()
    {
        var item = new TodoItem { Title = "观察通知" };
        var names = new List<string?>();
        item.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        item.SubtaskAddActive = true;
        Assert.Contains(nameof(TodoItem.CanExpandSubtasks), names);

        names.Clear();
        item.RaiseSubtasksChanged();
        Assert.Contains(nameof(TodoItem.CanExpandSubtasks), names);
    }

    [Fact]
    public void ApplySubtasks_UpdatesAddsAndRemoves()
    {
        var item = new TodoItem { Title = "购物" };
        item.Subtasks.Add(new SubtaskItem { Title = "牛奶", SortOrder = 0 });
        item.Subtasks.Add(new SubtaskItem { Title = "面包", SortOrder = 1 });
        _viewModel.AddItem(item);

        var milk = item.Subtasks[0];
        _viewModel.ApplySubtasks(item, new List<SubtaskDraft>
        {
            new(milk.Id, "低脂牛奶", true),
            new(0, "鸡蛋", false),
        });

        Assert.Equal(new[] { "低脂牛奶", "鸡蛋" }, item.Subtasks.Select(x => x.Title));
        Assert.True(item.Subtasks[0].IsDone);
        Assert.Equal("1/2", item.SubtaskProgressText);

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        var loaded = reloaded.AllItems.Single();
        Assert.Equal(new[] { "低脂牛奶", "鸡蛋" }, loaded.Subtasks.Select(x => x.Title));
        Assert.Equal(1, loaded.SubtaskDoneCount);
    }

    [Fact]
    public void Search_MatchesSubtaskTitle()
    {
        var item = new TodoItem { Title = "准备出差" };
        item.Subtasks.Add(new SubtaskItem { Title = "订高铁票" });
        _viewModel.AddItem(item);
        _viewModel.Add("其他任务");

        _viewModel.SetSearch("高铁");

        Assert.Single(_viewModel.Items);
        Assert.Equal("准备出差", _viewModel.Items[0].Title);
    }

    [Fact]
    public void AddSubtask_PersistsToExistingItem()
    {
        var item = new TodoItem { Title = "装修" };
        _viewModel.AddItem(item);

        _viewModel.AddSubtask(item, "量尺寸");
        _viewModel.AddSubtask(item, "  ");

        Assert.Single(item.Subtasks);
        Assert.Equal("1", item.SubtaskProgressText[^1..]);

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        Assert.Equal(new[] { "量尺寸" }, reloaded.AllItems.Single().Subtasks.Select(x => x.Title));
    }

    [Fact]
    public void MoveSubtaskTo_ReordersAndPersists()
    {
        var item = new TodoItem { Title = "排序" };
        item.Subtasks.Add(new SubtaskItem { Title = "甲", SortOrder = 0 });
        item.Subtasks.Add(new SubtaskItem { Title = "乙", SortOrder = 1 });
        item.Subtasks.Add(new SubtaskItem { Title = "丙", SortOrder = 2 });
        _viewModel.AddItem(item);

        _viewModel.MoveSubtaskTo(item, item.Subtasks[0], 2);

        Assert.Equal(new[] { "乙", "丙", "甲" }, item.Subtasks.Select(x => x.Title));

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        Assert.Equal(new[] { "乙", "丙", "甲" }, reloaded.AllItems.Single().Subtasks.Select(x => x.Title));
    }

    [Fact]
    public void Search_SubtaskMatch_ExpandsItem()
    {
        var item = new TodoItem { Title = "准备出差" };
        item.Subtasks.Add(new SubtaskItem { Title = "订高铁票", SortOrder = 0 });
        _viewModel.AddItem(item);

        _viewModel.SetSearch("高铁");

        Assert.Single(_viewModel.Items);
        Assert.True(item.SubtasksExpanded);
    }

    [Fact]
    public void Rename_TrimsAndPersists()
    {
        var item = new TodoItem { Title = "旧标题" };
        _viewModel.AddItem(item);

        _viewModel.Rename(item, "  新标题  ");

        Assert.Equal("新标题", item.Title);
        var reloaded = new MainViewModel(new TodoRepository(_dbPath));
        reloaded.Load();
        Assert.Contains(reloaded.AllItems, x => x.Title == "新标题");
    }

    [Fact]
    public void SetTag_Persists()
    {
        var item = new TodoItem { Title = "上色" };
        _viewModel.AddItem(item);

        _viewModel.SetTag(item, 3);

        Assert.Equal(3, item.TagIndex);
        var reloaded = new MainViewModel(new TodoRepository(_dbPath));
        reloaded.Load();
        Assert.Contains(reloaded.AllItems, x => x.Title == "上色" && x.TagIndex == 3);
    }

    [Fact]
    public void RenameSubtask_TrimsAndPersists()
    {
        var item = new TodoItem { Title = "父任务" };
        _viewModel.AddItem(item);
        _viewModel.AddSubtask(item, "旧子任务");

        var subtask = item.Subtasks[0];
        _viewModel.RenameSubtask(item, subtask, "  新子任务  ");

        Assert.Equal("新子任务", subtask.Title);
        var reloaded = new MainViewModel(new TodoRepository(_dbPath));
        reloaded.Load();
        Assert.Contains(reloaded.AllItems, x => x.Subtasks.Any(s => s.Title == "新子任务"));
    }

    [Fact]
    public void Rename_IgnoresEmptyTitle()
    {
        var item = new TodoItem { Title = "保留" };
        _viewModel.AddItem(item);

        _viewModel.Rename(item, "   ");

        Assert.Equal("保留", item.Title);
    }

    [Fact]
    public void Reschedule_KeepsTimeAndPersists()
    {
        var item = new TodoItem { Title = "周会", DueAt = new DateTime(2026, 1, 5, 14, 30, 0) };
        _viewModel.AddItem(item);

        _viewModel.Reschedule(item, new DateTime(2026, 1, 8));

        Assert.Equal(new DateTime(2026, 1, 8, 14, 30, 0), item.DueAt);
        Assert.False(item.DueNotified);

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        Assert.Equal(new DateTime(2026, 1, 8, 14, 30, 0), reloaded.AllItems.Single().DueAt);
    }

    [Fact]
    public void SmartView_FiltersByDueDate()
    {
        var clock = new DateTime(2026, 11, 20, 10, 0, 0);
        _viewModel.Clock = () => clock;

        var today = new TodoItem { Title = "今天事", DueAt = clock.Date.AddHours(23) };
        var tomorrow = new TodoItem { Title = "明天事", DueAt = clock.Date.AddDays(1).AddHours(9) };
        var overdue = new TodoItem { Title = "昨天事", DueAt = clock.Date.AddDays(-1).AddHours(9) };
        var noDue = new TodoItem { Title = "无期限" };
        var done = new TodoItem { Title = "完成在今天", DueAt = clock.Date.AddHours(9) };
        _viewModel.AddItem(today);
        _viewModel.AddItem(tomorrow);
        _viewModel.AddItem(overdue);
        _viewModel.AddItem(noDue);
        _viewModel.AddItem(done);
        _viewModel.SetDone(done, true);

        _viewModel.ToggleSmartView(SmartView.Today);
        Assert.Equal(new[] { "今天事" }, _viewModel.Items.Select(x => x.Title));

        _viewModel.ToggleSmartView(SmartView.Tomorrow);
        Assert.Equal(new[] { "明天事" }, _viewModel.Items.Select(x => x.Title));

        _viewModel.ToggleSmartView(SmartView.Overdue);
        Assert.Equal(new[] { "昨天事" }, _viewModel.Items.Select(x => x.Title));

        // 再点一次同一个视图取消筛选。
        _viewModel.ToggleSmartView(SmartView.Overdue);
        Assert.Equal(-1, _viewModel.SelectedSmartView);
        Assert.Equal(5, _viewModel.Items.Count);
    }

    [Fact]
    public void Snooze_ResetsNotificationAndPersists()
    {
        var item = new TodoItem { Title = "开会", DueAt = DateTime.Now.AddMinutes(-1), DueNotified = true };
        _viewModel.AddItem(item);

        _viewModel.Snooze(item, 10);

        Assert.False(item.DueNotified);
        Assert.True(item.SnoozeUntil > DateTime.Now.AddMinutes(9));

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        var loaded = reloaded.AllItems.Single();
        Assert.False(loaded.DueNotified);
        Assert.True(loaded.SnoozeUntil > DateTime.Now.AddMinutes(9));
    }

    [Fact]
    public void UpdateSubtask_PersistsNoteAndSearchMatchesNote()
    {
        var item = new TodoItem { Title = "设备报销" };
        _viewModel.AddItem(item);
        _viewModel.AddSubtask(item, "预约会议室");
        var subtask = item.Subtasks[0];

        _viewModel.UpdateSubtask(item, subtask, "预约教室", "13周 周六 100-150人", new DateTime(2026, 11, 20, 13, 0, 0), false);

        var reloaded = new MainViewModel(_repository);
        reloaded.Load();
        var loadedSub = reloaded.AllItems.Single().Subtasks.Single();
        Assert.Equal("预约教室", loadedSub.Title);
        Assert.Equal("13周 周六 100-150人", loadedSub.Note);
        Assert.Equal(new DateTime(2026, 11, 20, 13, 0, 0), loadedSub.DueAt);

        reloaded.SetSearch("100-150");
        Assert.Single(reloaded.Items);
    }

    [Fact]
    public void AddSubtask_ParsesNaturalDueDate()
    {
        var item = new TodoItem { Title = "出差准备" };
        _viewModel.AddItem(item);

        _viewModel.AddSubtask(item, "明天 10:30 买车票");

        var sub = item.Subtasks.Single();
        Assert.Equal("买车票", sub.Title);
        Assert.NotNull(sub.DueAt);
        Assert.Equal(DateTime.Today.AddDays(1).AddHours(10).AddMinutes(30), sub.DueAt);
    }

    [Fact]
    public void RescheduleOverdueToToday_MovesOverdueItemsAndSubtasks()
    {
        var now = new DateTime(2026, 11, 20, 10, 12, 0);
        var pastSameDayFutureTime = new TodoItem
        {
            Title = "逾期但时刻未过",
            DueAt = new DateTime(2026, 11, 18, 15, 0, 0),
        };
        var pastPassedTime = new TodoItem
        {
            Title = "逾期且时刻已过",
            DueAt = new DateTime(2026, 11, 19, 8, 0, 0),
        };
        pastPassedTime.Subtasks.Add(new SubtaskItem
        {
            Title = "逾期子任务",
            DueAt = new DateTime(2026, 11, 19, 9, 0, 0),
        });
        var future = new TodoItem
        {
            Title = "未来任务",
            DueAt = new DateTime(2026, 11, 22, 11, 0, 0),
        };

        _viewModel.AddItem(pastSameDayFutureTime);
        _viewModel.AddItem(pastPassedTime);
        _viewModel.AddItem(future);

        var moved = _viewModel.RescheduleOverdueToToday(now);

        Assert.Equal(3, moved);
        Assert.Equal(new DateTime(2026, 11, 20, 15, 0, 0), pastSameDayFutureTime.DueAt);
        Assert.Equal(new DateTime(2026, 11, 20, 11, 15, 0), pastPassedTime.DueAt);
        Assert.Equal(new DateTime(2026, 11, 20, 11, 15, 0), pastPassedTime.Subtasks[0].DueAt);
        Assert.Equal(new DateTime(2026, 11, 22, 11, 0, 0), future.DueAt);
    }

    [Fact]
    public void RescheduleOverdueToToday_WithSnapshot_CanRestore()
    {
        var now = new DateTime(2026, 11, 20, 10, 0, 0);
        var oldDue = new DateTime(2026, 11, 18, 9, 0, 0);
        var item = new TodoItem { Title = "待还原", DueAt = oldDue };
        _viewModel.AddItem(item);

        var moved = _viewModel.RescheduleOverdueToToday(out var snapshot, now);
        Assert.Equal(1, moved);
        Assert.NotEqual(oldDue, item.DueAt);

        _viewModel.RestoreDueDates(snapshot);
        Assert.Equal(oldDue, item.DueAt);
    }

    [Fact]
    public void Repository_EnsureDailyBackup_CreatesAndRotatesBackups()
    {
        var backupDir = Path.Combine(Path.GetTempPath(), $"todooo-bak-{Guid.NewGuid():N}");
        try
        {
            var repo = new TodoRepository(_dbPath, backupDir);
            repo.Initialize();
            repo.Add(new TodoItem { Title = "备份验证" });

            for (var d = 1; d <= 9; d++)
            {
                repo.EnsureDailyBackup(DateTime.Today.AddDays(d), keepCount: 7);
            }

            var files = Directory.GetFiles(backupDir, "todo-*.db").Select(Path.GetFileName).OrderBy(x => x).ToList();
            Assert.Equal(7, files.Count);
            Assert.Equal($"todo-{DateTime.Today.AddDays(3):yyyyMMdd}.db", files[0]);
            Assert.Equal($"todo-{DateTime.Today.AddDays(9):yyyyMMdd}.db", files[^1]);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(backupDir))
            {
                Directory.Delete(backupDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Mutations_RaiseDataChangedForCalendarSync()
    {
        var item = new TodoItem { Title = "同步事件" };
        _viewModel.AddItem(item);

        var count = 0;
        _viewModel.DataChanged += (_, _) => count++;
        _viewModel.SetDone(item, true);
        _viewModel.Rename(item, "新名称");

        Assert.Equal(2, count);
    }
}
