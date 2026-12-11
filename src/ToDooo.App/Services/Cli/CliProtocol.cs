using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ToDooo.Services;

namespace ToDooo.Cli;

/// <summary>
/// CLI（td.exe）与 app 之间的管道协议。
/// 这份文件被 ToDooo.App 和 ToDooo.Cli 两个工程共同编译（两边 csproj 用 Compile Include 链接），
/// 命令名、字段、错误码只在这里定义一次，避免两边漂移。
/// </summary>
public static class CliProtocol
{
    /// <summary>协议版本。改了不兼容的字段就 +1，客户端拿握手结果直接报错，而不是靠猜。</summary>
    public const int Version = 1;

    /// <summary>一条请求最多这么长，防止异常输入把 app 的内存吃掉。</summary>
    public const int MaxRequestChars = 256 * 1024;

    /// <summary>管道名跟着数据目录走，见 AppPaths.PipeName。</summary>
    public static string PipeName => AppPaths.PipeName;

    /// <summary>两边的序列化设置必须一致：camelCase、忽略 null、属性名不区分大小写。</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// 打给人看的 JSON。单独一份实例：<c>JsonSerializerOptions</c> 一旦被用过就冻结，
    /// 不能再去 copy 构造，否则运行时抛 "Options instance is already in use"。
    /// </summary>
    public static readonly JsonSerializerOptions JsonIndented = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>错误码。CLI 把它映射成退出码，agent 据此分支。</summary>
public static class CliErrorCodes
{
    public const string Usage = "usage";
    public const string InvalidInput = "invalid_input";
    public const string NotFound = "not_found";
    public const string Confirm = "confirm_required";
    public const string Unsupported = "unsupported_command";
    public const string AppUnavailable = "app_unavailable";
    public const string Timeout = "timeout";
    public const string Network = "network";
    public const string ProtocolMismatch = "protocol_mismatch";
    public const string LocalOnly = "saved_local_only";
    public const string NeedsAttention = "needs_attention";
    public const string Internal = "internal";
}

/// <summary>命令执行失败。Code 走管道回到 CLI，Message 直接展示给人。</summary>
public sealed class CliException : Exception
{
    public CliException(string code, string message) : base(message) => Code = code;

    public string Code { get; }
}

/// <summary>一条请求。Args 故意做成自由字典：不同命令的字段差异太大，用固定 DTO 只会更难改。</summary>
public sealed class CliRequest
{
    public int Protocol { get; set; } = CliProtocol.Version;

    /// <summary>形如 todo.add / todo.list / status。</summary>
    public string Cmd { get; set; } = string.Empty;

    public Dictionary<string, JsonElement> Args { get; set; } = new();
}

/// <summary>一条响应。失败时 Data 为空，Ok 为 false。</summary>
public sealed class CliResponse
{
    public bool Ok { get; set; }

    public JsonElement? Data { get; set; }

    public CliError? Error { get; set; }

    public static CliResponse Success(object? data) => new()
    {
        Ok = true,
        Data = data is null
            ? null
            : JsonSerializer.SerializeToElement(data, data.GetType(), CliProtocol.Json),
    };

    public static CliResponse Fail(string code, string message) => new()
    {
        Ok = false,
        Error = new CliError { Code = code, Message = message },
    };
}

public sealed class CliError
{
    public string Code { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
}

/// <summary>从自由字典里取参数。缺字段、类型不对都给回 null，由命令自己决定是默认值还是报错。</summary>
public sealed class CliArgs
{
    private readonly Dictionary<string, JsonElement> _values;

    public CliArgs(Dictionary<string, JsonElement>? values) => _values = values ?? new();

    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>取字符串；数字和布尔会被转成文本，方便客户端把 --limit 50 当字符串传。</summary>
    public string? Text(string name)
    {
        if (!_values.TryGetValue(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.GetRawText(),
        };
    }

    public long? Number(string name)
    {
        var text = Text(name);
        return long.TryParse(text, out var parsed) ? parsed : null;
    }

    /// <summary>布尔开关：--force 这种不带值的视为 true，带值的按文本判断。</summary>
    public bool Flag(string name)
    {
        if (!_values.TryGetValue(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => value.GetString() is "1" or "true" or "yes" or "on",
            _ => false,
        };
    }
}

// ---- 对外输出的 DTO --------------------------------------------------------

public sealed class StatusDto
{
    /// <summary>false 表示 app 没在跑：这时其它字段都是默认值，CLI 会以退出码 0 结束。</summary>
    public bool Running { get; set; }

    public string Version { get; set; } = string.Empty;

    public int Protocol { get; set; }

    public int TodoTotal { get; set; }

    public int TodoOpen { get; set; }

    public int TodoDone { get; set; }

    public int TodoOverdue { get; set; }

    public bool CalendarConnected { get; set; }

    public int PendingCalendarChanges { get; set; }

    public string? LastSyncedAt { get; set; }

    public string? LastSyncFailure { get; set; }
}

public sealed class SubtaskDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Note { get; set; }

    public bool Done { get; set; }

    public string? Due { get; set; }
}

public sealed class TodoDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Note { get; set; }

    public bool Done { get; set; }

    public bool Important { get; set; }

    /// <summary>本地时间，形如 2026-12-12T09:00:00+08:00；没有截止时间就是 null。</summary>
    public string? Due { get; set; }

    /// <summary>none / daily / weekly / monthly。</summary>
    public string Recurrence { get; set; } = "none";

    public int Tag { get; set; } = -1;

    public string? TagName { get; set; }

    public string? CreatedAt { get; set; }

    public string? CompletedAt { get; set; }

    public List<SubtaskDto> Subtasks { get; set; } = new();
}

public sealed class TodoListDto
{
    public List<TodoDto> Todos { get; set; } = new();

    /// <summary>被 --limit 截掉的条数；0 表示都给了。</summary>
    public int Skipped { get; set; }
}

public sealed class TodoResultDto
{
    public TodoDto Todo { get; set; } = new();

    /// <summary>true 表示这次没有新建：同样的 --dedupe-key 之前已经写过一条，返回的是原来那条。</summary>
    public bool Deduplicated { get; set; }
}

public sealed class CalendarDto
{
    /// <summary>集合的稳定标识，写日程时用 --calendar 传它或者传名字。</summary>
    public string Href { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;

    public bool Visible { get; set; }

    /// <summary>true 表示只在本机（local: 前缀），不会推到云端。</summary>
    public bool Local { get; set; }

    public int EventCount { get; set; }
}

public sealed class CalendarListDto
{
    public List<CalendarDto> Calendars { get; set; } = new();

    /// <summary>写日程默认落到哪个集合（--calendar 不传时）。</summary>
    public string? DefaultCalendar { get; set; }
}

public sealed class CalendarEventDto
{
    /// <summary>iCalendar UID。循环日程的每次出现共用同一个 UID。</summary>
    public string Uid { get; set; } = string.Empty;

    public string CalendarHref { get; set; } = string.Empty;

    public string CalendarName { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    /// <summary>本地时间带偏移，全天事件是当天 00:00。</summary>
    public string Start { get; set; } = string.Empty;

    public string? End { get; set; }

    public bool AllDay { get; set; }

    public string? Location { get; set; }

    public string? Note { get; set; }

    public string? Url { get; set; }

    public bool Busy { get; set; } = true;

    /// <summary>为空表示单次事件。</summary>
    public string? RRule { get; set; }

    public string? Categories { get; set; }
}

public sealed class CalendarEventListDto
{
    public List<CalendarEventDto> Events { get; set; } = new();

    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;
}

public sealed class CalendarDeleteDto
{
    public string Uid { get; set; } = string.Empty;

    public bool Deleted { get; set; }
}

public sealed class CalendarSyncDto
{
    public bool Synced { get; set; }

    public int CalendarCount { get; set; }

    public int EventCount { get; set; }

    public string Message { get; set; } = string.Empty;

    public int PendingChanges { get; set; }
}

public sealed class SchemaCommandDto
{
    public string Cmd { get; set; } = string.Empty;

    public string Usage { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public List<string> Args { get; set; } = new();
}

/// <summary>给 agent 自描述用：一次问清有哪些命令、参数、退出码，不用读文档。</summary>
public sealed class SchemaDto
{
    public string Tool { get; set; } = "td";

    public string App { get; set; } = "ToDooo";

    public string Version { get; set; } = string.Empty;

    public int Protocol { get; set; }

    public List<SchemaCommandDto> Commands { get; set; } = new();

    public Dictionary<string, string> ExitCodes { get; set; } = new();

    /// <summary>时间怎么写、哪些字段是本地时间，一次说清。</summary>
    public List<string> Notes { get; set; } = new();
}

public sealed class DeleteResultDto
{
    public long Id { get; set; }

    public bool Deleted { get; set; }
}
