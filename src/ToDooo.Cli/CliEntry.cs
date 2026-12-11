using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ToDooo.Cli;

/// <summary>
/// td 的全部行为：解析参数 → 发请求 → 渲染结果 → 给退出码。
///
/// 输出约定：
/// - 屏幕上（交互）给人看：一句话或一张简表；
/// - 输出被重定向、或者带 --json 时给 JSON：agent 读的是管道，不该再让它去解析中文表格。
/// </summary>
internal static class CliEntry
{
    public static async Task<int> RunAsync(string[] args)
    {
        // 被重定向时用 UTF-8 输出：agent 抓到的是字节，按系统代码页（936）编码会变成乱码。
        if (Console.IsOutputRedirected)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch
            {
                // 个别宿主不允许改编码，保持默认即可
            }
        }

        var json = WantsJson(args);

        try
        {
            if (args.Length == 0 ||
                string.Equals(args[0], "help", StringComparison.OrdinalIgnoreCase) ||
                args.Any(IsHelpFlag))
            {
                WriteHelp();
                return 0;
            }

            var request = BuildRequest(args);

            // status 是"探活"用的：不该为了回答"你在吗"反而把 app 拉起来。
            var autoStart = request.Cmd != "status" && !HasToken(args, "--no-start");
            var response = await PipeClient.SendAsync(request, autoStart, CancellationToken.None);

            if (response is null)
            {
                // status 是探活命令：app 不在就回一份干净的空状态，退出码 0，不算出错。
                if (request.Cmd == "status")
                {
                    var offline = new StatusDto { Running = false };
                    if (json)
                    {
                        WriteJson(offline);
                    }
                    else
                    {
                        Console.Out.WriteLine("ToDooo 没有在运行。");
                    }

                    return 0;
                }

                // 其它命令走到这里只可能是 --no-start：那就是实打实的失败，不能报成功。
                WriteError(new CliError
                {
                    Code = CliErrorCodes.AppUnavailable,
                    Message = "ToDooo 没有在运行（指定了 --no-start，所以没有自动拉起）。",
                }, json);
                return ExitCodeFor(CliErrorCodes.AppUnavailable);
            }

            if (!response.Ok)
            {
                var error = response.Error ?? new CliError
                {
                    Code = CliErrorCodes.Internal,
                    Message = "未知错误。",
                };
                WriteError(error, json);
                return ExitCodeFor(error.Code);
            }

            return Render(request.Cmd, response, json);
        }
        catch (CliException exception)
        {
            WriteError(new CliError { Code = exception.Code, Message = exception.Message }, json);
            return ExitCodeFor(exception.Code);
        }
        catch (Exception exception)
        {
            WriteError(new CliError { Code = CliErrorCodes.Internal, Message = exception.Message }, json);
            return 1;
        }
    }

    // ---- 参数 ---------------------------------------------------------------

    private static CliRequest BuildRequest(string[] args)
    {
        var positional = new List<string>();
        var flags = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(token);
                continue;
            }

            var body = token[2..];
            if (body.Length == 0 || IsHelpFlag(token))
            {
                continue;
            }

            // --name=value
            var separator = body.IndexOf('=');
            if (separator > 0)
            {
                flags[body[..separator]] = JsonSerializer.SerializeToElement(body[(separator + 1)..], CliProtocol.Json);
                continue;
            }

            // --name value / --name（布尔开关）
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                flags[body] = JsonSerializer.SerializeToElement(args[++i], CliProtocol.Json);
                continue;
            }

            flags[body] = JsonSerializer.SerializeToElement(true, CliProtocol.Json);
        }

        if (positional.Count == 0)
        {
            throw new CliException(CliErrorCodes.Usage, "缺命令。用 td --help 看用法。");
        }

        var command = positional[0].ToLowerInvariant();
        var argStart = 1;
        if (positional.Count >= 2)
        {
            command = $"{command}.{positional[1].ToLowerInvariant()}";
            argStart = 2;
        }

        // 三级子命令：td todo subtask <add|list|done|undone|rename|delete> <todoId> ...
        if (command == "todo.subtask" && positional.Count >= 3)
        {
            command = $"{command}.{positional[2].ToLowerInvariant()}";
            argStart = 3;
        }

        // 位置参数按命令解释：id / 父待办 id / 子任务序号 / 标题。
        if (positional.Count > argStart)
        {
            var first = positional[argStart];
            switch (command)
            {
                // 新建：第一个位置参数就是标题（也可以写 --title）
                case "todo.add":
                case "cal.add":
                    PutFlag(flags, "title", first);
                    break;

                case "cal.new":
                    PutFlag(flags, "name", first);
                    break;

                // 待办 id
                case "todo.show":
                case "todo.update":
                case "todo.done":
                case "todo.undone":
                case "todo.delete":
                    PutNumber(flags, "id", first);
                    break;

                // 子任务：先是父待办 id，再是序号或标题；rename 有三个位置参数（todoId / index / title）
                case "todo.subtask.add":
                case "todo.subtask.list":
                case "todo.subtask.done":
                case "todo.subtask.undone":
                case "todo.subtask.rename":
                case "todo.subtask.update":
                case "todo.subtask.delete":
                    PutNumber(flags, "todo", first);
                    if (positional.Count > argStart + 1 && positional[argStart + 1].Length > 0)
                    {
                        var second = positional[argStart + 1];
                        if (command == "todo.subtask.add")
                        {
                            PutFlag(flags, "title", second);
                        }
                        else
                        {
                            PutNumber(flags, "index", second);
                            if (command == "todo.subtask.rename" &&
                                positional.Count > argStart + 2 &&
                                positional[argStart + 2].Length > 0)
                            {
                                PutFlag(flags, "title", positional[argStart + 2]);
                            }
                        }
                    }

                    break;

                // 日程按 UID 改或删
                case "cal.update":
                case "cal.delete":
                    PutFlag(flags, "uid", first);
                    break;
            }
        }

        // --json / --no-start 是 CLI 自己的开关，不往 app 送。
        flags.Remove("json");
        flags.Remove("no-start");

        return new CliRequest { Cmd = command, Args = flags };
    }

    private static bool WantsJson(string[] args) => HasToken(args, "--json") || Console.IsOutputRedirected;

    /// <summary>位置参数优先于开关，但不要覆盖用户显式写的 --xxx。</summary>
    private static void PutFlag(Dictionary<string, JsonElement> flags, string name, string value)
    {
        if (!flags.ContainsKey(name))
        {
            flags[name] = JsonSerializer.SerializeToElement(value, CliProtocol.Json);
        }
    }

    /// <summary>长得像数字就当数字送过去，好让 app 那边按 id 查；不像就原样送，让 app 报一句好懂的错。</summary>
    private static void PutNumber(Dictionary<string, JsonElement> flags, string name, string value)
    {
        if (flags.ContainsKey(name))
        {
            return;
        }

        flags[name] = long.TryParse(value, out var number)
            ? JsonSerializer.SerializeToElement(number, CliProtocol.Json)
            : JsonSerializer.SerializeToElement(value, CliProtocol.Json);
    }

    private static bool HasToken(string[] args, string token) =>
        args.Any(value => string.Equals(value, token, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 只看开关形式。不能把裸的 help 也算进来：`td todo add --title help` 是在加一条叫 help 的待办，
    /// 不是在求帮助。
    /// </summary>
    private static bool IsHelpFlag(string token) =>
        string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "/?", StringComparison.OrdinalIgnoreCase);

    // ---- 输出 ---------------------------------------------------------------

    private static int Render(string command, CliResponse response, bool json)
    {
        if (response.Data is not { } data)
        {
            return 0;
        }

        switch (command)
        {
            case "ping":
            case "status":
                var status = data.Deserialize<StatusDto>(CliProtocol.Json) ?? new StatusDto();
                if (json) { WriteJson(status); } else { WriteStatus(status); }
                break;

            case "schema":
                // 这一条本身就是给机器读的，屏幕上也不用渲染成表格。
                WriteJson(data.Deserialize<SchemaDto>(CliProtocol.Json) ?? new SchemaDto());
                break;

            case "todo.list":
                var list = data.Deserialize<TodoListDto>(CliProtocol.Json) ?? new TodoListDto();
                if (json) { WriteJson(list); } else { WriteTodoList(list); }
                break;

            case "todo.delete":
                var deleted = data.Deserialize<DeleteResultDto>(CliProtocol.Json) ?? new DeleteResultDto();
                if (json) { WriteJson(deleted); } else { Console.Out.WriteLine($"已删除 #{deleted.Id}"); }
                break;

            case "todo.add":
            case "todo.show":
            case "todo.update":
            case "todo.done":
            case "todo.undone":
            case "todo.subtask.add":
            case "todo.subtask.list":
            case "todo.subtask.done":
            case "todo.subtask.undone":
            case "todo.subtask.rename":
            case "todo.subtask.update":
            case "todo.subtask.delete":
                var result = data.Deserialize<TodoResultDto>(CliProtocol.Json) ?? new TodoResultDto();
                if (json)
                {
                    WriteJson(result);
                }
                else
                {
                    if (result.Deduplicated && command == "todo.add")
                    {
                        Console.Out.WriteLine("（这条之前就写过，没有再插一遍）");
                    }

                    WriteTodo(result.Todo);
                }

                break;

            case "cal.calendars":
            case "cal.new":
                var calendars = data.Deserialize<CalendarListDto>(CliProtocol.Json) ?? new CalendarListDto();
                if (json) { WriteJson(calendars); } else { WriteCalendars(calendars); }
                break;

            case "cal.list":
                var events = data.Deserialize<CalendarEventListDto>(CliProtocol.Json) ?? new CalendarEventListDto();
                if (json) { WriteJson(events); } else { WriteEventList(events); }
                break;

            case "cal.add":
            case "cal.update":
                var created = data.Deserialize<CalendarEventDto>(CliProtocol.Json) ?? new CalendarEventDto();
                if (json) { WriteJson(created); } else { WriteEvent(created); }
                break;

            case "cal.delete":
                var calendarDeleted = data.Deserialize<CalendarDeleteDto>(CliProtocol.Json) ?? new CalendarDeleteDto();
                if (json)
                {
                    WriteJson(calendarDeleted);
                }
                else
                {
                    Console.Out.WriteLine($"已删除日程 {calendarDeleted.Uid}");
                }

                break;

            case "cal.sync":
                var synced = data.Deserialize<CalendarSyncDto>(CliProtocol.Json) ?? new CalendarSyncDto();
                if (json)
                {
                    WriteJson(synced);
                }
                else
                {
                    Console.Out.WriteLine(
                        $"同步完成：{synced.CalendarCount} 个日历、{synced.EventCount} 条日程，待补传 {synced.PendingChanges} 项。");
                }

                break;

            default:
                if (json) { WriteJson(data); } else { Console.Out.WriteLine(data.ToString()); }
                break;
        }

        return 0;
    }

    private static void WriteStatus(StatusDto status)
    {
        if (!status.Running)
        {
            Console.Out.WriteLine("ToDooo 没有在运行。");
            return;
        }

        Console.Out.WriteLine($"ToDooo {status.Version}（协议 {status.Protocol}）");
        Console.Out.WriteLine($"待办  {status.TodoTotal} 条：未完成 {status.TodoOpen}，已完成 {status.TodoDone}，逾期 {status.TodoOverdue}");
        Console.Out.WriteLine(status.CalendarConnected
            ? $"日历  已连接，待同步 {status.PendingCalendarChanges} 项，上次同步 {PrettyTime(status.LastSyncedAt)}"
            : "日历  未连接 iCloud");

        if (!string.IsNullOrWhiteSpace(status.LastSyncFailure))
        {
            Console.Out.WriteLine($"      上次同步失败：{status.LastSyncFailure}");
        }
    }

    private static void WriteTodoList(TodoListDto list)
    {
        if (list.Todos.Count == 0)
        {
            Console.Out.WriteLine("没有符合条件的待办。");
            return;
        }

        foreach (var todo in list.Todos)
        {
            var parts = new List<string> { $"#{todo.Id}", Mark(todo.Done), todo.Title };
            if (todo.Due is not null)
            {
                parts.Add(PrettyTime(todo.Due));
            }

            if (!string.IsNullOrWhiteSpace(todo.TagName))
            {
                parts.Add(todo.TagName);
            }

            if (todo.Subtasks.Count > 0)
            {
                parts.Add($"{todo.Subtasks.Count(subtask => subtask.Done)}/{todo.Subtasks.Count} 子任务");
            }

            Console.Out.WriteLine(string.Join("  ", parts));
        }

        if (list.Skipped > 0)
        {
            Console.Out.WriteLine($"（还有 {list.Skipped} 条没显示，用 --limit 放宽）");
        }
    }

    private static void WriteTodo(TodoDto todo)
    {
        Console.Out.WriteLine($"#{todo.Id}  {Mark(todo.Done)}  {todo.Title}");
        if (todo.Due is not null)
        {
            Console.Out.WriteLine($"    截止  {PrettyTime(todo.Due)}");
        }

        if (todo.Recurrence != "none")
        {
            Console.Out.WriteLine($"    重复  {todo.Recurrence}");
        }

        if (!string.IsNullOrWhiteSpace(todo.TagName))
        {
            Console.Out.WriteLine($"    标签  {todo.TagName}");
        }

        if (!string.IsNullOrWhiteSpace(todo.Note))
        {
            Console.Out.WriteLine($"    备注  {todo.Note}");
        }

        for (var index = 0; index < todo.Subtasks.Count; index++)
        {
            var subtask = todo.Subtasks[index];
            // 序号从 1 数：td todo subtask done <id> <序号> 用的就是它。
            var line = $"    {index + 1}. {Mark(subtask.Done)} {subtask.Title}";
            if (subtask.Due is not null)
            {
                line += $"  ({PrettyTime(subtask.Due)})";
            }

            Console.Out.WriteLine(line);
            if (!string.IsNullOrWhiteSpace(subtask.Note))
            {
                Console.Out.WriteLine($"       备注  {subtask.Note}");
            }
        }
    }

    private static void WriteCalendars(CalendarListDto list)
    {
        if (list.Calendars.Count == 0)
        {
            Console.Out.WriteLine("还没有日历。用 td cal new 本机 建一个，或者先在 app 里连上 iCloud。");
            return;
        }

        foreach (var calendar in list.Calendars)
        {
            var marks = new List<string> { calendar.Visible ? "显示" : "隐藏" };
            if (calendar.Local)
            {
                marks.Add("本机");
            }

            if (string.Equals(calendar.Href, list.DefaultCalendar, StringComparison.Ordinal))
            {
                marks.Add("默认");
            }

            Console.Out.WriteLine($"{calendar.Name}  [{string.Join(" / ", marks)}]  {calendar.EventCount} 条  {calendar.Href}");
        }
    }

    private static void WriteEventList(CalendarEventListDto list)
    {
        Console.Out.WriteLine($"{PrettyTime(list.From)} – {PrettyTime(list.To)}");
        if (list.Events.Count == 0)
        {
            Console.Out.WriteLine("这段时间没有日程。");
            return;
        }

        foreach (var item in list.Events)
        {
            var when = item.AllDay ? PrettyTime(item.Start) + " 全天" : PrettyTime(item.Start);
            Console.Out.WriteLine($"{when}  {item.Summary}");

            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(item.Location))
            {
                details.Add(item.Location);
            }

            if (!string.IsNullOrWhiteSpace(item.CalendarName))
            {
                details.Add(item.CalendarName);
            }

            if (item.RRule is not null)
            {
                details.Add("重复");
            }

            if (details.Count > 0)
            {
                Console.Out.WriteLine($"    {string.Join("  ·  ", details)}");
            }

            Console.Out.WriteLine($"    uid {item.Uid}");
        }
    }

    private static void WriteEvent(CalendarEventDto item)
    {
        var when = item.AllDay
            ? PrettyTime(item.Start) + " 全天"
            : $"{PrettyTime(item.Start)} – {PrettyTime(item.End)}";

        Console.Out.WriteLine($"已写日程  {item.Summary}  {when}");
        if (!string.IsNullOrWhiteSpace(item.CalendarName))
        {
            Console.Out.WriteLine($"    日历  {item.CalendarName}");
        }

        if (!string.IsNullOrWhiteSpace(item.Location))
        {
            Console.Out.WriteLine($"    地点  {item.Location}");
        }

        Console.Out.WriteLine($"    uid {item.Uid}");
    }

    private static string Mark(bool done) => done ? "[x]" : "[ ]";

    private static string PrettyTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
        {
            return string.Empty;
        }

        if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
        {
            return iso;
        }

        return value.TimeOfDay == TimeSpan.Zero
            ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static void WriteJson(object value) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(value, value.GetType(), CliProtocol.JsonIndented));

    private static void WriteError(CliError error, bool json)
    {
        if (json)
        {
            // stdout 给机器读，error 也用同一层信封，agent 不用去猜 stderr 的格式。
            Console.Out.WriteLine(JsonSerializer.Serialize(
                new CliResponse { Ok = false, Error = error }, CliProtocol.JsonIndented));
            return;
        }

        Console.Error.WriteLine($"错误：{error.Message}");
    }

    private static int ExitCodeFor(string code) => code switch
    {
        CliErrorCodes.Usage or CliErrorCodes.InvalidInput or CliErrorCodes.Confirm => 2,
        CliErrorCodes.NotFound => 3,
        CliErrorCodes.Unsupported => 2,
        CliErrorCodes.AppUnavailable or CliErrorCodes.Timeout or CliErrorCodes.Network => 5,
        CliErrorCodes.LocalOnly => 6,
        CliErrorCodes.NeedsAttention => 7,
        CliErrorCodes.ProtocolMismatch => 8,
        _ => 1,
    };

    private static void WriteHelp()
    {
        Console.Out.WriteLine("""
            td —— ToDooo 的命令行入口，给人和 agent 用同一套接口。

            用法
              td status                                   看 app 在不在、待办数量、日历同步状态
              td schema                                   把命令、参数、退出码以 JSON 全吐出来（给 agent 自描述）
              td todo add <标题> [选项]                   新建待办（也可以写成 --title <标题>）
              td todo list [--filter ...] [选项]          列出待办
              td todo show <id>                           看一条（含子任务，从 1 编号）
              td todo update <id> [选项]                  改一条
              td todo done <id> / td todo undone <id>     勾选 / 取消勾选
              td todo delete <id> --force                 删除（必须显式确认）

              td todo subtask add <id> <标题> [选项]       加子任务（支持 --due / --note / --done）
              td todo subtask list <id>                   列子任务
              td todo subtask update <id> <序号> [选项]    改子任务（--title / --note / --due / --clear-due / --done）
              td todo subtask done <id> <序号>            勾选第 N 个子任务（undone 同理）
              td todo subtask rename <id> <序号> <标题>   改子任务标题
              td todo subtask delete <id> <序号> --force  删子任务

              td cal calendars                            列日历集合，并标出写日程默认落到哪个
              td cal new <名字>                           建一个只在本机的日历（没连 iCloud 也能写日程）
              td cal list [--from 今天] [--to +30天]      列日程（读本地缓存，不联网）
              td cal add <标题> --start "明天 15:00"      写日程，返回 UID
              td cal update <uid> [选项]                  改日程（只改传入的字段）
              td cal delete <uid> --force                 删日程（循环日程删整个系列）
              td cal sync                                 立刻与 iCloud 同步

            待办选项
              --note <文本>       备注
              --due <时间>        截止时间：2026-12-12 09:00 / 明天 9:00 / 周五 / 3天后
              --important         标记重要
              --tag <名字|下标>   标签
              --repeat <周期>     none / daily / weekly / monthly
              --clear-due         清掉截止时间（配合 todo update）
              --dedupe-key <键>   幂等键：同一个键只会落一条待办，重试安全
              --filter <范围>     all / open / done / overdue / today
              --search <关键词>   标题和备注里搜
              --limit <条数>      默认 200

            日程选项
              --start / --end     开始与结束时间；不给 --end 就按 1 小时
              --all-day --date    全天日程，--date 2026-12-12
              --calendar <名字|href>   写到哪个集合，不给就用默认的
              --location / --note / --url / --category
              --repeat daily      重复规则（也收 FREQ=... 原样）
              --free              标记为空闲（默认占用时间）
              --from / --to       列日程、删日程的时间范围

            通用
              --json              输出 JSON（输出被重定向时自动开启）
              --no-start          app 没在跑时直接报错，不自动拉起
              --help              这份说明

            退出码
              0 成功   2 参数错   3 找不到   5 app 不可用 / 网络不通
              6 只存到本地还没推到云端   7 需要处理 iCloud 凭据   8 版本不匹配

            说明
              td 不直接读写数据库，而是通过命名管道交给运行中的 ToDooo 执行，
              所以写完界面立刻可见、提醒照常生效。app 没在跑时会用 /bg 静默拉起。
            """);
    }
}
