using System.Globalization;
using ToDooo.Cli;
using ToDooo.Helpers;
using ToDooo.Models;
using ToDooo.ViewModels;

namespace ToDooo.Services.Cli;

/// <summary>
/// td.exe 命令的实际执行者。
///
/// 这里不碰任何 WinUI 类型，只依赖视图模型与同步服务，所以命令语义可以像 TodoViewModelTests
/// 那样直接单测（现有测试工程已经链接了 MainViewModel / TodoRepository）。
/// 调用方 CliServer 保证这些方法跑在 UI 线程上——视图模型里是绑定用的 ObservableCollection，
/// 换线程改会直接抛异常。
/// </summary>
public sealed class CliCommands
{
    private readonly MainViewModel _viewModel;
    private readonly Func<int, string> _tagName;
    private readonly CalendarSyncService? _calendarSync;
    private readonly string _appVersion;

    public CliCommands(
        MainViewModel viewModel,
        Func<int, string> tagName,
        CalendarSyncService? calendarSync,
        string appVersion)
    {
        _viewModel = viewModel;
        _tagName = tagName;
        _calendarSync = calendarSync;
        _appVersion = appVersion;
    }

    /// <summary>命令表。新增命令只需要在这里加一行，CLI 侧不用改协议。</summary>
    public async Task<object?> HandleAsync(CliRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var args = new CliArgs(request.Args);

        if (request.Cmd.StartsWith("todo.subtask.", StringComparison.Ordinal))
        {
            // 子任务命令都返回父待办（含全部子任务），省得调用方再查一次。
            var parent = RequireTodo(args, "todo");
            switch (request.Cmd)
            {
                case "todo.subtask.add":
                    return AddSubtask(parent, args);
                case "todo.subtask.list":
                    return new TodoResultDto { Todo = ToDto(parent) };
                case "todo.subtask.done":
                    return SetSubtaskDone(parent, args, done: true);
                case "todo.subtask.undone":
                    return SetSubtaskDone(parent, args, done: false);
                case "todo.subtask.rename":
                    return RenameSubtask(parent, args);
                case "todo.subtask.update":
                    return UpdateSubtask(parent, args);
                case "todo.subtask.delete":
                    return DeleteSubtask(parent, args);
            }
        }

        switch (request.Cmd)
        {
            case "ping":
            case "status":
                return BuildStatus();
            case "schema":
                return BuildSchema();
            case "todo.add":
                return AddTodo(args);
            case "todo.list":
                return ListTodos(args);
            case "todo.show":
                return new TodoResultDto { Todo = ToDto(RequireTodo(args)) };
            case "todo.update":
                return UpdateTodo(args);
            case "todo.done":
                return SetDone(args, done: true);
            case "todo.undone":
                return SetDone(args, done: false);
            case "todo.delete":
                return DeleteTodo(args);
            case "cal.calendars":
                return ListCalendars();
            case "cal.new":
                return CreateLocalCalendar(args);
            case "cal.list":
                return ListEvents(args);
            case "cal.add":
                return await CreateEventAsync(args, token).ConfigureAwait(false);
            case "cal.update":
                return await UpdateEventAsync(args, token).ConfigureAwait(false);
            case "cal.delete":
                return await DeleteEventAsync(args, token).ConfigureAwait(false);
            case "cal.sync":
                return await SyncCalendarAsync(token).ConfigureAwait(false);
            default:
                throw new CliException(CliErrorCodes.Unsupported,
                    $"未知命令：{request.Cmd}。用 td --help 看支持哪些。");
        }
    }

    // ---- 待办 ---------------------------------------------------------------

    private object AddTodo(CliArgs args)
    {
        var title = CleanTitle(args.Text("title"));
        if (title.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "todo add 需要 --title。");
        }

        // 幂等：同一个 --dedupe-key 之前写过就直接回原来那条。
        // agent 的超时重试、连不上重试都会走到这里，不这么做列表会被写成一片重复项。
        var dedupeKey = args.Text("dedupe-key")?.Trim() ?? string.Empty;
        if (dedupeKey.Length > 0 && _viewModel.FindByDedupeKey(dedupeKey) is { } existing)
        {
            return new TodoResultDto { Todo = ToDto(existing), Deduplicated = true };
        }

        var item = new TodoItem
        {
            Title = title,
            Note = args.Text("note")?.Trim() ?? string.Empty,
            DedupeKey = dedupeKey,
        };

        if (args.Has("due"))
        {
            item.DueAt = ParseDue(args.Text("due"));
        }

        if (args.Has("important"))
        {
            item.IsImportant = args.Flag("important");
        }

        if (args.Has("repeat"))
        {
            item.Recurrence = ParseRecurrence(args.Text("repeat"));
        }

        if (args.Has("tag"))
        {
            item.TagIndex = ResolveTag(args.Text("tag"));
        }

        // revealInList: false —— 命令行插入不该把用户正在看的筛选切回「全部」。
        _viewModel.AddItem(item, revealInList: false);

        // 仓储把写库异常吞掉了（只留给界面提示），这里必须把"没写进去"变成明确的失败，
        // 否则 td 会回一个 id=0 的成功，agent 以为写完了。
        if (item.Id == 0)
        {
            throw new CliException(CliErrorCodes.Internal,
                "待办没能写进数据库，看 app 里的提示或者 %LocalAppData%\\ToDooo\\error.log。");
        }

        return new TodoResultDto { Todo = ToDto(item) };
    }

    private object ListTodos(CliArgs args)
    {
        var filter = (args.Text("filter") ?? "all").ToLowerInvariant();
        var now = DateTime.Now;
        var today = now.Date;

        IEnumerable<TodoItem> items = _viewModel.AllItems;
        items = filter switch
        {
            "all" => items,
            "open" => items.Where(item => !item.IsDone),
            "done" => items.Where(item => item.IsDone),
            "overdue" => items.Where(item => !item.IsDone && item.DueAt is { } due && due < now),
            "today" => items.Where(item => !item.IsDone && item.DueAt is { } due && due.Date <= today),
            _ => throw new CliException(CliErrorCodes.Usage,
                $"不认识的 --filter：{filter}（可选 all / open / done / overdue / today）。"),
        };

        if (args.Has("tag"))
        {
            var tag = ResolveTag(args.Text("tag"));
            items = items.Where(item => item.TagIndex == tag);
        }

        var search = args.Text("search");
        if (!string.IsNullOrWhiteSpace(search))
        {
            items = items.Where(item =>
                item.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                item.Note.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        }

        var limit = (int)Math.Clamp(args.Number("limit") ?? 200, 1, 1000);
        var matched = items.ToList();
        var page = matched.Take(limit).Select(ToDto).ToList();
        return new TodoListDto { Todos = page, Skipped = matched.Count - page.Count };
    }

    private object UpdateTodo(CliArgs args)
    {
        var item = RequireTodo(args);

        var title = args.Has("title") ? CleanTitle(args.Text("title")) : item.Title;
        if (title.Length == 0)
        {
            title = item.Title;
        }

        var note = args.Has("note") ? args.Text("note")?.Trim() ?? string.Empty : item.Note;

        var due = item.DueAt;
        if (args.Flag("clear-due"))
        {
            due = null;
        }
        else if (args.Has("due"))
        {
            due = ParseDue(args.Text("due"));
        }

        var recurrence = args.Has("repeat") ? ParseRecurrence(args.Text("repeat")) : item.Recurrence;
        var important = args.Has("important") ? args.Flag("important") : item.IsImportant;
        var tag = args.Has("tag") ? ResolveTag(args.Text("tag")) : item.TagIndex;

        _viewModel.ApplyEdit(item, title, due, recurrence, important, tag, note);
        return new TodoResultDto { Todo = ToDto(item) };
    }

    private object SetDone(CliArgs args, bool done)
    {
        var item = RequireTodo(args);
        _viewModel.SetDone(item, done);
        return new TodoResultDto { Todo = ToDto(item) };
    }

    private object DeleteTodo(CliArgs args)
    {
        var item = RequireTodo(args);

        // 删除是不可撤销的（界面上的撤销条只在那一小会儿有效），命令行必须显式确认。
        if (!args.Flag("force"))
        {
            throw new CliException(CliErrorCodes.Confirm,
                $"删除「{item.Title}」要加 --force 确认。");
        }

        var id = item.Id;
        _viewModel.Delete(item);
        return new DeleteResultDto { Id = id, Deleted = true };
    }

    // ---- 状态 ---------------------------------------------------------------

    private object BuildStatus()
    {
        var all = _viewModel.AllItems;
        var now = DateTime.Now;

        return new StatusDto
        {
            Running = true,
            Version = _appVersion,
            Protocol = CliProtocol.Version,
            TodoTotal = all.Count,
            TodoOpen = all.Count(item => !item.IsDone),
            TodoDone = all.Count(item => item.IsDone),
            TodoOverdue = all.Count(item => !item.IsDone && item.DueAt is { } due && due < now),
            CalendarConnected = _calendarSync?.IsConfigured ?? false,
            PendingCalendarChanges = _calendarSync?.PendingCount ?? 0,
            LastSyncedAt = _calendarSync?.LastSyncedAt is { } synced ? FormatTime(synced) : null,
            LastSyncFailure = _calendarSync?.LastFailure?.Message,
        };
    }

    // ---- 子任务 -------------------------------------------------------------

    private object AddSubtask(TodoItem parent, CliArgs args)
    {
        var title = CleanTitle(args.Text("title"));
        if (title.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "todo subtask add 需要子任务标题。");
        }

        var countBefore = parent.Subtasks.Count;
        _viewModel.AddSubtask(parent, title);

        if (parent.Subtasks.Count > countBefore &&
            (args.Has("note") || args.Has("due") || args.Has("done")))
        {
            var created = parent.Subtasks[^1];
            var note = args.Has("note") ? args.Text("note")?.Trim() ?? string.Empty : created.Note;
            var due = args.Has("due") ? ParseDue(args.Text("due")) : created.DueAt;
            var done = args.Has("done") ? args.Flag("done") : created.IsDone;
            _viewModel.UpdateSubtask(parent, created, created.Title, note, due, done);
        }

        return new TodoResultDto { Todo = ToDto(parent) };
    }

    private object SetSubtaskDone(TodoItem parent, CliArgs args, bool done)
    {
        var subtask = RequireSubtask(parent, args);
        _viewModel.SetSubtaskDone(parent, subtask, done);
        return new TodoResultDto { Todo = ToDto(parent) };
    }

    private object RenameSubtask(TodoItem parent, CliArgs args)
    {
        var subtask = RequireSubtask(parent, args);
        var title = CleanTitle(args.Text("title"));
        if (title.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "todo subtask rename 需要新标题。");
        }

        _viewModel.RenameSubtask(parent, subtask, title);
        return new TodoResultDto { Todo = ToDto(parent) };
    }

    private object UpdateSubtask(TodoItem parent, CliArgs args)
    {
        var subtask = RequireSubtask(parent, args);

        var title = args.Has("title") ? CleanTitle(args.Text("title")) : subtask.Title;
        if (title.Length == 0)
        {
            title = subtask.Title;
        }

        var note = args.Has("note") ? args.Text("note")?.Trim() ?? string.Empty : subtask.Note;
        var due = subtask.DueAt;
        if (args.Flag("clear-due"))
        {
            due = null;
        }
        else if (args.Has("due"))
        {
            due = ParseDue(args.Text("due"));
        }

        var done = args.Has("done") ? args.Flag("done") : subtask.IsDone;
        _viewModel.UpdateSubtask(parent, subtask, title, note, due, done);
        return new TodoResultDto { Todo = ToDto(parent) };
    }

    private object DeleteSubtask(TodoItem parent, CliArgs args)
    {
        var subtask = RequireSubtask(parent, args);
        if (!args.Flag("force"))
        {
            throw new CliException(CliErrorCodes.Confirm, $"删除子任务「{subtask.Title}」要加 --force 确认。");
        }

        _viewModel.DeleteSubtask(parent, subtask);
        return new TodoResultDto { Todo = ToDto(parent) };
    }

    // ---- 日历 ---------------------------------------------------------------

    private CalendarSyncService RequireCalendar() =>
        _calendarSync ?? throw new CliException(CliErrorCodes.Unsupported, "这个进程没有日历服务。");

    private object ListCalendars()
    {
        var sync = RequireCalendar();
        var sources = sync.Repository.GetSources();
        var result = new CalendarListDto { DefaultCalendar = PickDefaultCalendar(sources)?.Href };

        foreach (var source in sources)
        {
            result.Calendars.Add(ToDto(source, sync));
        }

        return result;
    }

    private object CreateLocalCalendar(CliArgs args)
    {
        var sync = RequireCalendar();
        var name = CleanTitle(args.Text("name"));
        if (name.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "cal new 需要一个名字，例如 td cal new 本机。");
        }

        var color = args.Text("color")?.Trim();
        var href = sync.Repository.AddLocalSource(name, string.IsNullOrWhiteSpace(color) ? "#1BADF8FF" : color);

        var result = new CalendarListDto { DefaultCalendar = href };
        var created = sync.Repository.GetSources()
            .FirstOrDefault(source => string.Equals(source.Href, href, StringComparison.Ordinal));
        if (created is not null)
        {
            result.Calendars.Add(ToDto(created, sync));
        }

        return result;
    }

    private object ListEvents(CliArgs args)
    {
        var sync = RequireCalendar();
        var (from, to) = EventWindow(args);

        IEnumerable<CalendarEvent> events = sync.LoadEvents(from, to);

        if (!string.IsNullOrWhiteSpace(args.Text("calendar")))
        {
            var source = RequireCalendarSource(sync, args);
            events = events.Where(item => string.Equals(item.CalendarHref, source.Href, StringComparison.Ordinal));
        }

        var limit = (int)Math.Clamp(args.Number("limit") ?? 200, 1, 1000);
        var names = sync.Repository.GetSources()
            .ToDictionary(source => source.Href, source => source.DisplayName, StringComparer.Ordinal);

        var page = events
            .OrderBy(item => item.StartAt)
            .Take(limit)
            .Select(item => ToDto(item, NameOf(names, item.CalendarHref)))
            .ToList();

        return new CalendarEventListDto { Events = page, From = FormatTime(from), To = FormatTime(to) };
    }

    private async Task<object> CreateEventAsync(CliArgs args, CancellationToken token)
    {
        var sync = RequireCalendar();
        var source = RequireCalendarSource(sync, args);

        var summary = CleanTitle(args.Text("title"));
        if (summary.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage,
                "cal add 需要标题：td cal add 组会 --start \"明天 15:00\"。");
        }

        var allDay = args.Flag("all-day");
        DateTime start;
        DateTime end;

        if (allDay)
        {
            var dateText = args.Text("date") ?? args.Text("start");
            if (string.IsNullOrWhiteSpace(dateText))
            {
                throw new CliException(CliErrorCodes.Usage, "全天日程要给 --date 2026-12-12。");
            }

            start = ParseDue(dateText).Date;
            end = args.Has("end") ? ParseDue(args.Text("end")).Date : start.AddDays(1);
        }
        else
        {
            if (!args.Has("start"))
            {
                throw new CliException(CliErrorCodes.Usage,
                    "要写日程得给 --start：td cal add 组会 --start \"2026-12-12 09:00\"。");
            }

            start = ParseDue(args.Text("start"));
            end = args.Has("end") ? ParseDue(args.Text("end")) : start.AddHours(1);
        }

        // 全天事件沿用 app 的约定：结束是次日 0 点、不含当天；其它情况至少给 30 分钟。
        if (end <= start)
        {
            end = allDay ? start.AddDays(1) : start.AddMinutes(30);
        }

        var draft = new CalendarSyncService.CalendarEventDraft
        {
            Summary = summary,
            Start = start,
            End = end,
            AllDay = allDay,
            Location = args.Text("location")?.Trim() ?? string.Empty,
            Notes = args.Text("note")?.Trim() ?? string.Empty,
            Url = args.Text("url")?.Trim() ?? string.Empty,
            Categories = args.Text("category")?.Trim() ?? string.Empty,
            Busy = !args.Flag("free"),
            RRule = NormalizeRRule(args.Text("repeat")),
        };

        try
        {
            var created = await sync.CreateEventAsync(source.Href, draft, token).ConfigureAwait(false);
            return ToDto(created, source.DisplayName);
        }
        catch (CalDavPendingException exception)
        {
            // 本地已经落库了，只是没推到云端：退出码 6，让调用方知道"算成功但不完整"。
            throw new CliException(CliErrorCodes.LocalOnly,
                $"{exception.Message}（本机已经写进去了，td cal list 能看到；连上网后 td cal sync 会补传。）");
        }
    }

    private async Task<object> UpdateEventAsync(CliArgs args, CancellationToken token)
    {
        var sync = RequireCalendar();

        var uid = (args.Text("uid") ?? string.Empty).Trim();
        if (uid.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "cal update 需要 UID（td cal list 里有）。");
        }

        var (from, to) = args.Has("from") || args.Has("to")
            ? EventWindow(args)
            : CalendarSyncService.DefaultSyncWindow(DateTime.Now);

        var target = sync.LoadEvents(from, to)
            .FirstOrDefault(item => string.Equals(item.Uid, uid, StringComparison.OrdinalIgnoreCase))
            ?? throw new CliException(CliErrorCodes.NotFound,
                $"{from:yyyy-MM-dd} – {to:yyyy-MM-dd} 里没有 UID {uid} 的日程（用 --from / --to 扩大范围）。");

        var allDay = args.Has("all-day") ? args.Flag("all-day") : target.IsAllDay;
        var start = target.StartAt;
        var end = target.EndOrDefault;

        if (allDay)
        {
            if (args.Has("date") || args.Has("start"))
            {
                start = ParseDue(args.Text("date") ?? args.Text("start")).Date;
            }
            else
            {
                start = start.Date;
            }

            end = args.Has("end")
                ? ParseDue(args.Text("end")).Date
                : (args.Has("date") || args.Has("start") || !target.IsAllDay ? start.AddDays(1) : end.Date);
        }
        else
        {
            if (args.Has("start"))
            {
                var duration = end > start ? end - start : TimeSpan.FromHours(1);
                start = ParseDue(args.Text("start"));
                end = args.Has("end") ? ParseDue(args.Text("end")) : start + duration;
            }
            else if (args.Has("end"))
            {
                end = ParseDue(args.Text("end"));
            }
        }

        if (end <= start)
        {
            end = allDay ? start.AddDays(1) : start.AddMinutes(30);
        }

        var busy = target.IsBusy;
        if (args.Flag("free"))
        {
            busy = false;
        }
        else if (args.Flag("busy"))
        {
            busy = true;
        }

        var rrule = args.Flag("clear-repeat")
            ? string.Empty
            : (args.Has("repeat") ? NormalizeRRule(args.Text("repeat")) : target.RRule);

        var draft = new CalendarSyncService.CalendarEventDraft
        {
            Summary = args.Has("title") && CleanTitle(args.Text("title")) is { Length: > 0 } t ? t : target.Summary,
            Start = start,
            End = end,
            AllDay = allDay,
            Location = args.Has("location") ? args.Text("location")?.Trim() ?? string.Empty : target.Location,
            Notes = args.Has("note") ? args.Text("note")?.Trim() ?? string.Empty : target.Notes,
            Url = args.Has("url") ? args.Text("url")?.Trim() ?? string.Empty : target.Url,
            Categories = args.Has("category") ? args.Text("category")?.Trim() ?? string.Empty : target.Categories,
            Busy = busy,
            Class = target.Class,
            Priority = target.Priority,
            RRule = rrule,
        };

        try
        {
            await sync.UpdateEventAsync(target, draft, token).ConfigureAwait(false);
        }
        catch (CalDavPendingException exception)
        {
            throw new CliException(CliErrorCodes.LocalOnly,
                $"{exception.Message}（本机已经更新，连上网后 td cal sync 会补传。）");
        }

        var names = sync.Repository.GetSources()
            .ToDictionary(source => source.Href, source => source.DisplayName, StringComparer.Ordinal);
        var updated = new CalendarEvent
        {
            CalendarHref = target.CalendarHref,
            ResourceHref = target.ResourceHref,
            Uid = target.Uid,
            StartAt = draft.Start,
            EndAt = draft.End,
            IsAllDay = draft.AllDay,
            Summary = draft.Summary,
            Location = draft.Location,
            Notes = draft.Notes,
            Url = draft.Url,
            Categories = draft.Categories,
            IsBusy = draft.Busy,
            RRule = draft.RRule,
        };

        return ToDto(updated, NameOf(names, target.CalendarHref));
    }

    private async Task<object> DeleteEventAsync(CliArgs args, CancellationToken token)
    {
        var sync = RequireCalendar();

        var uid = (args.Text("uid") ?? string.Empty).Trim();
        if (uid.Length == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "cal delete 需要 UID（td cal list 里有）。");
        }

        if (!args.Flag("force"))
        {
            throw new CliException(CliErrorCodes.Confirm, $"删除日程 {uid} 要加 --force 确认。");
        }

        // 默认在本地缓存的整个同步窗口里找，跟界面能看到的范围一致。
        var (from, to) = args.Has("from") || args.Has("to")
            ? EventWindow(args)
            : CalendarSyncService.DefaultSyncWindow(DateTime.Now);

        var target = sync.LoadEvents(from, to)
            .FirstOrDefault(item => string.Equals(item.Uid, uid, StringComparison.OrdinalIgnoreCase))
            ?? throw new CliException(CliErrorCodes.NotFound,
                $"{from:yyyy-MM-dd} – {to:yyyy-MM-dd} 里没有 UID {uid} 的日程（用 --from / --to 扩大范围）。");

        try
        {
            await sync.DeleteEventAsync(target, token).ConfigureAwait(false);
        }
        catch (CalDavPendingException exception)
        {
            throw new CliException(CliErrorCodes.LocalOnly, exception.Message);
        }

        return new CalendarDeleteDto { Uid = target.Uid, Deleted = true };
    }

    private async Task<object> SyncCalendarAsync(CancellationToken token)
    {
        var sync = RequireCalendar();

        if (!sync.IsConfigured)
        {
            throw new CliException(CliErrorCodes.NeedsAttention,
                "还没连 iCloud。在 app 的「设置 › 日历」里填 Apple ID 和应用专用密码。");
        }

        var (from, to) = CalendarSyncService.DefaultSyncWindow(DateTime.Now);
        var result = await sync.SyncAsync(from, to, null, token).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            // 凭据问题等不来，其它（网络/服务器）等一会儿再试就行。
            var needsUser = sync.LastFailure?.NeedsUserAction ?? false;
            throw new CliException(
                needsUser ? CliErrorCodes.NeedsAttention : CliErrorCodes.Network,
                string.IsNullOrWhiteSpace(result.Message) ? "日历同步失败。" : result.Message);
        }

        return new CalendarSyncDto
        {
            Synced = true,
            CalendarCount = result.CalendarCount,
            EventCount = result.EventCount,
            Message = result.Message,
            PendingChanges = sync.PendingCount,
        };
    }

    /// <summary>--calendar 可以给集合 href，也可以给显示名；不给就用手写日程的默认集合。</summary>
    private static CalendarSource RequireCalendarSource(CalendarSyncService sync, CliArgs args)
    {
        var sources = sync.Repository.GetSources();
        if (sources.Count == 0)
        {
            throw new CliException(CliErrorCodes.NotFound, sync.IsConfigured
                ? "本地还没有日历列表，先跑一次 td cal sync。"
                : "还没有任何日历。用 td cal new 本机 建一个本机日历，或者先在 app 里连上 iCloud。");
        }

        var selector = args.Text("calendar")?.Trim();
        if (!string.IsNullOrWhiteSpace(selector))
        {
            var match = sources.FirstOrDefault(source => string.Equals(source.Href, selector, StringComparison.Ordinal))
                ?? sources.FirstOrDefault(source =>
                    string.Equals(source.DisplayName, selector, StringComparison.CurrentCultureIgnoreCase));

            return match ?? throw new CliException(CliErrorCodes.NotFound,
                $"没有叫「{selector}」的日历。有的是：{string.Join("、", sources.Select(source => source.DisplayName))}。");
        }

        return PickDefaultCalendar(sources)
            ?? throw new CliException(CliErrorCodes.NotFound, "还没有可用的日历。");
    }

    private static CalendarSource? PickDefaultCalendar(List<CalendarSource> sources) =>
        // 优先能推到云端的可见集合；全都没有就退到本机集合。
        sources.Where(source => source.IsVisible && !CalendarRepository.IsLocalHref(source.Href))
            .OrderBy(source => source.SortOrder)
            .FirstOrDefault()
        ?? sources.Where(source => source.IsVisible).OrderBy(source => source.SortOrder).FirstOrDefault()
        ?? sources.OrderBy(source => source.SortOrder).FirstOrDefault();

    private static CalendarDto ToDto(CalendarSource source, CalendarSyncService sync) => new()
    {
        Href = source.Href,
        Name = source.DisplayName,
        Color = source.Color,
        Visible = source.IsVisible,
        Local = CalendarRepository.IsLocalHref(source.Href),
        EventCount = sync.Repository.CountMastersForCalendar(source.Href),
    };

    private static CalendarEventDto ToDto(CalendarEvent item, string calendarName) => new()
    {
        Uid = item.Uid,
        CalendarHref = item.CalendarHref,
        CalendarName = calendarName,
        Summary = item.Summary,
        Start = FormatTime(item.StartAt),
        End = item.EndAt is { } end ? FormatTime(end) : null,
        AllDay = item.IsAllDay,
        Location = string.IsNullOrWhiteSpace(item.Location) ? null : item.Location,
        Note = string.IsNullOrWhiteSpace(item.Notes) ? null : item.Notes,
        Url = string.IsNullOrWhiteSpace(item.Url) ? null : item.Url,
        Busy = item.IsBusy,
        RRule = string.IsNullOrWhiteSpace(item.RRule) ? null : item.RRule,
        Categories = string.IsNullOrWhiteSpace(item.Categories) ? null : item.Categories,
    };

    private static string NameOf(IReadOnlyDictionary<string, string> names, string href) =>
        names.TryGetValue(href, out var name) ? name : string.Empty;

    /// <summary>--from / --to 只给日期时按整天算，别把当天的日程漏在边界外。</summary>
    private static (DateTime From, DateTime To) EventWindow(CliArgs args)
    {
        var from = args.Has("from") ? ParseDue(args.Text("from")) : DateTime.Today;
        var to = args.Has("to") ? ParseDue(args.Text("to")) : from.AddDays(30);

        if (args.Has("to") && to.TimeOfDay == TimeSpan.Zero)
        {
            to = to.AddDays(1);
        }

        if (to <= from)
        {
            throw new CliException(CliErrorCodes.InvalidInput, "--to 要晚于 --from。");
        }

        return (from, to);
    }

    /// <summary>--repeat 收 daily / weekly / monthly / yearly，也直接收 FREQ=... 这种原始 RRULE。</summary>
    private static string NormalizeRRule(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (value.StartsWith("FREQ=", StringComparison.OrdinalIgnoreCase))
        {
            return value.ToUpperInvariant();
        }

        return value.ToLowerInvariant() switch
        {
            "daily" or "每天" or "每日" => "FREQ=DAILY",
            "weekly" or "每周" => "FREQ=WEEKLY",
            "monthly" or "每月" => "FREQ=MONTHLY",
            "yearly" or "每年" => "FREQ=YEARLY",
            _ => throw new CliException(CliErrorCodes.InvalidInput,
                $"不认识的 --repeat：{text}（daily / weekly / monthly / yearly，或者直接给 FREQ=...）。"),
        };
    }

    // ---- 自描述 -------------------------------------------------------------

    private object BuildSchema() => new SchemaDto
    {
        Version = _appVersion,
        Protocol = CliProtocol.Version,
        Commands = new List<SchemaCommandDto>
        {
            new()
            {
                Cmd = "status",
                Usage = "td status",
                Summary = "app 是否在运行、待办计数、日历同步状态（不会拉起 app）",
                Args = new List<string>(),
            },
            new()
            {
                Cmd = "todo.add",
                Usage = "td todo add <标题> [--due 明天9点] [--note ...] [--important] [--tag ...] [--repeat ...] [--dedupe-key ...]",
                Summary = "新建待办；带 --dedupe-key 时同样的键只落一条",
                Args = new List<string> { "title", "note", "due", "important", "tag", "repeat", "dedupe-key" },
            },
            new()
            {
                Cmd = "todo.list",
                Usage = "td todo list [--filter all|open|done|overdue|today] [--tag ...] [--search ...] [--limit N]",
                Summary = "列待办，按界面排序",
                Args = new List<string> { "filter", "tag", "search", "limit" },
            },
            new()
            {
                Cmd = "todo.show",
                Usage = "td todo show <id>",
                Summary = "看一条待办（含子任务，从 1 编号）",
                Args = new List<string> { "id" },
            },
            new()
            {
                Cmd = "todo.update",
                Usage = "td todo update <id> [--title ...] [--note ...] [--due ...] [--clear-due] [--important ...] [--tag ...] [--repeat ...]",
                Summary = "只改给出的字段",
                Args = new List<string> { "id", "title", "note", "due", "clear-due", "important", "tag", "repeat" },
            },
            new()
            {
                Cmd = "todo.done",
                Usage = "td todo done <id>",
                Summary = "勾选完成（会按重复规则排下一次）",
                Args = new List<string> { "id" },
            },
            new()
            {
                Cmd = "todo.undone",
                Usage = "td todo undone <id>",
                Summary = "取消完成",
                Args = new List<string> { "id" },
            },
            new()
            {
                Cmd = "todo.delete",
                Usage = "td todo delete <id> --force",
                Summary = "删除待办，必须带 --force",
                Args = new List<string> { "id", "force" },
            },
            new()
            {
                Cmd = "todo.subtask.add",
                Usage = "td todo subtask add <id> <标题> [--due ...] [--note ...] [--done]",
                Summary = "加子任务（支持截止时间、备注与完成态）",
                Args = new List<string> { "todo", "title", "due", "note", "done" },
            },
            new()
            {
                Cmd = "todo.subtask.list",
                Usage = "td todo subtask list <id>",
                Summary = "列子任务（等同 td todo show）",
                Args = new List<string> { "todo" },
            },
            new()
            {
                Cmd = "todo.subtask.update",
                Usage = "td todo subtask update <id> <序号> [--title ...] [--note ...] [--due ...] [--clear-due] [--done true|false]",
                Summary = "修改子任务的任意字段",
                Args = new List<string> { "todo", "index", "title", "note", "due", "clear-due", "done" },
            },
            new()
            {
                Cmd = "todo.subtask.done",
                Usage = "td todo subtask done <id> <序号>",
                Summary = "勾选第 N 个子任务",
                Args = new List<string> { "todo", "index" },
            },
            new()
            {
                Cmd = "todo.subtask.undone",
                Usage = "td todo subtask undone <id> <序号>",
                Summary = "取消勾选第 N 个子任务",
                Args = new List<string> { "todo", "index" },
            },
            new()
            {
                Cmd = "todo.subtask.rename",
                Usage = "td todo subtask rename <id> <序号> <新标题>",
                Summary = "改子任务标题",
                Args = new List<string> { "todo", "index", "title" },
            },
            new()
            {
                Cmd = "todo.subtask.delete",
                Usage = "td todo subtask delete <id> <序号> --force",
                Summary = "删子任务，必须带 --force",
                Args = new List<string> { "todo", "index", "force" },
            },
            new()
            {
                Cmd = "cal.calendars",
                Usage = "td cal calendars",
                Summary = "列日历集合；defaultCalendar 是不传 --calendar 时写到哪里",
                Args = new List<string>(),
            },
            new()
            {
                Cmd = "cal.new",
                Usage = "td cal new <名字> [--color #RRGGBB]",
                Summary = "建一个只在本机的日历（没连 iCloud 时也能写日程）",
                Args = new List<string> { "name", "color" },
            },
            new()
            {
                Cmd = "cal.list",
                Usage = "td cal list [--from 今天] [--to +30天] [--calendar ...] [--limit N]",
                Summary = "列本地缓存里的日程实例",
                Args = new List<string> { "from", "to", "calendar", "limit" },
            },
            new()
            {
                Cmd = "cal.add",
                Usage = "td cal add <标题> --start \"2026-12-12 09:00\" [--end ...] [--all-day --date ...] [--calendar ...] [--location ...] [--note ...] [--url ...] [--category ...] [--repeat daily] [--free]",
                Summary = "写日程，返回 UID；离线时本地先落库并进补传队列（退出码 6）",
                Args = new List<string> { "title", "start", "end", "date", "all-day", "calendar", "location", "note", "url", "category", "repeat", "free" },
            },
            new()
            {
                Cmd = "cal.update",
                Usage = "td cal update <uid> [--title ...] [--start ...] [--end ...] [--all-day ...] [--date ...] [--location ...] [--note ...] [--url ...] [--category ...] [--repeat ...] [--clear-repeat] [--free|--busy]",
                Summary = "按 UID 修改已有日程，只改传入的字段",
                Args = new List<string> { "uid", "title", "start", "end", "date", "all-day", "location", "note", "url", "category", "repeat", "clear-repeat", "free", "busy", "from", "to" },
            },
            new()
            {
                Cmd = "cal.delete",
                Usage = "td cal delete <uid> --force",
                Summary = "删日程（循环日程会删整个系列），必须带 --force",
                Args = new List<string> { "uid", "force", "from", "to" },
            },
            new()
            {
                Cmd = "cal.sync",
                Usage = "td cal sync",
                Summary = "立刻与 iCloud 双向同步；没连账号或凭据失效时给 7",
                Args = new List<string>(),
            },
        },
        ExitCodes = new Dictionary<string, string>
        {
            ["0"] = "成功",
            ["2"] = "参数不对，或者需要 --force 确认",
            ["3"] = "找不到（待办 / 子任务 / 日程 / 日历）",
            ["5"] = "app 不可用、超时，或者网络不通（可重试）",
            ["6"] = "已经存到本机但还没推到云端（之后会自动补传）",
            ["7"] = "要用户处理 iCloud 账号或密码，重试没用",
            ["8"] = "td 和 app 的协议版本不一致，装同一版",
        },
        Notes = new List<string>
        {
            "时间一律是本地时间。输入可以写 2026-12-12 09:00、明天 9:00、周五、3天后；输出是带偏移的 ISO 8601。",
            "写待办和日程都交给运行中的 app 执行（命名管道），所以界面立刻可见、提醒照常生效。",
            "app 没在跑时会用 /bg 静默拉起再重试；加 --no-start 可以关掉这个行为。",
            "同一个 --dedupe-key 只会落一条待办，重试是安全的。",
            "删除类命令必须带 --force。",
        },
    };

    // ---- 解析与转换 ---------------------------------------------------------

    private TodoItem RequireTodo(CliArgs args, string key = "id")
    {
        var id = args.Number(key)
            ?? throw new CliException(CliErrorCodes.Usage, "需要 --id（或者把 id 作为位置参数）。");

        return _viewModel.AllItems.FirstOrDefault(item => item.Id == id)
            ?? throw new CliException(CliErrorCodes.NotFound, $"没有 id 为 {id} 的待办。");
    }

    /// <summary>子任务用「父待办里从 1 数第几个」来定位：比全局 id 好记，td todo show 里就是这么编号的。</summary>
    private static SubtaskItem RequireSubtask(TodoItem item, CliArgs args)
    {
        var index = args.Number("index")
            ?? throw new CliException(CliErrorCodes.Usage,
                $"需要子任务序号：td todo subtask ... {item.Id} 2");

        if (index < 1 || index > item.Subtasks.Count)
        {
            throw new CliException(CliErrorCodes.NotFound,
                $"#{item.Id} 没有第 {index} 个子任务（一共 {item.Subtasks.Count} 个）。");
        }

        return item.Subtasks[(int)index - 1];
    }

    private static string CleanTitle(string? title) => title?.Trim() ?? string.Empty;

    /// <summary>
    /// 时间先按绝对格式解析（ISO、2026-12-12 09:00、09:00），再退回自然语言（明天 / 周五 / 3天后 / 下午三点）。
    /// 两套都落在 app 里，和界面快速添加用的是同一份 NaturalDateParser，规则不会两处不一致。
    /// </summary>
    private static DateTime ParseDue(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new CliException(CliErrorCodes.InvalidInput, "--due 需要一个时间。");
        }

        var trimmed = text.Trim();
        if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var absolute))
        {
            return absolute;
        }

        // NaturalDateParser 是给「标题 + 时间」设计的，纯时间会因为剩不下标题而被拒；补一个占位词即可。
        if (NaturalDateParser.ParseRich($"占位 {trimmed}", DateTime.Now).DueAt is { } natural)
        {
            return natural;
        }

        throw new CliException(CliErrorCodes.InvalidInput,
            $"解析不了这个时间：{text}。可以写 2026-12-12 09:00，或者 明天 9:00、周五、3天后。");
    }

    private static TodoRecurrence ParseRecurrence(string? text) => (text ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "" or "none" or "不重复" => TodoRecurrence.None,
        "daily" or "每天" or "每日" => TodoRecurrence.Daily,
        "weekly" or "每周" => TodoRecurrence.Weekly,
        "monthly" or "每月" => TodoRecurrence.Monthly,
        var other => throw new CliException(CliErrorCodes.InvalidInput,
            $"不认识的 --repeat：{other}（可选 none / daily / weekly / monthly）。"),
    };

    /// <summary>标签可以给下标（0 起），也可以给设置里配的名字。</summary>
    private int ResolveTag(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return -1;
        }

        var trimmed = text.Trim();
        if (int.TryParse(trimmed, out var index))
        {
            if (index < 0)
            {
                return -1;
            }

            if (index < MainViewModel.TagColors.Length)
            {
                return index;
            }

            throw new CliException(CliErrorCodes.InvalidInput,
                $"标签下标 {index} 超出范围（0 – {MainViewModel.TagColors.Length - 1}）。");
        }

        for (var i = 0; i < MainViewModel.TagColors.Length; i++)
        {
            if (string.Equals(_tagName(i), trimmed, StringComparison.CurrentCultureIgnoreCase))
            {
                return i;
            }
        }

        throw new CliException(CliErrorCodes.InvalidInput, $"没有叫「{trimmed}」的标签。");
    }

    private TodoDto ToDto(TodoItem item) => new()
    {
        Id = item.Id,
        Title = item.Title,
        Note = string.IsNullOrWhiteSpace(item.Note) ? null : item.Note,
        Done = item.IsDone,
        Important = item.IsImportant,
        Due = item.DueAt is { } due ? FormatTime(due) : null,
        Recurrence = item.Recurrence switch
        {
            TodoRecurrence.Daily => "daily",
            TodoRecurrence.Weekly => "weekly",
            TodoRecurrence.Monthly => "monthly",
            _ => "none",
        },
        Tag = item.TagIndex,
        TagName = item.TagIndex >= 0 ? _tagName(item.TagIndex) : null,
        CreatedAt = FormatTime(item.CreatedAt),
        CompletedAt = item.CompletedAt is { } completed ? FormatTime(completed) : null,
        Subtasks = item.Subtasks.Select(subtask => new SubtaskDto
        {
            Id = subtask.Id,
            Title = subtask.Title,
            Note = string.IsNullOrWhiteSpace(subtask.Note) ? null : subtask.Note,
            Done = subtask.IsDone,
            Due = subtask.DueAt is { } subtaskDue ? FormatTime(subtaskDue) : null,
        }).ToList(),
    };

    /// <summary>统一输出本地时间带偏移：2026-12-12T09:00:00+08:00。</summary>
    private static string FormatTime(DateTime value) =>
        value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
