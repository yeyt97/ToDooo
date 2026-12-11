using System.Text.Json;
using ToDooo.Cli;
using ToDooo.Services;
using ToDooo.Services.Cli;
using ToDooo.ViewModels;
using Xunit;

namespace ToDooo.Tests;

/// <summary>
/// td 的命令语义。管道和进程不好在单测里拉起来，但"一条命令到底做了什么"必须能回归——
/// 这里是 agent 唯一的写入口，写坏了不会有异常，只会安静地少一条待办。
/// </summary>
public sealed class CliCommandsTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"todooo-cli-test-{Guid.NewGuid():N}.db");

    private readonly TodoRepository _repository;
    private readonly MainViewModel _viewModel;
    private readonly CliCommands _cli;

    public CliCommandsTests()
    {
        _repository = new TodoRepository(_dbPath);
        _repository.Initialize();
        _viewModel = new MainViewModel(_repository);
        _viewModel.Load();
        _cli = new CliCommands(
            _viewModel,
            index => $"标签{index}",
            calendarSync: null,
            appVersion: "0.0.0-test");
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
    public void Add_ReturnsPersistedIdAndShowsUpInList()
    {
        var added = Add("交周报", ("due", "2026-12-12 09:00"));

        Assert.True(added.Id > 0);
        Assert.Equal("交周报", added.Title);
        Assert.StartsWith("2026-12-12T09:00", added.Due!);

        var list = Assert.IsType<TodoListDto>(Run(Request("todo.list")));
        var only = Assert.Single(list.Todos);
        Assert.Equal(added.Id, only.Id);
    }

    [Fact]
    public void Add_DoesNotYankTheUserBackToTheAllView()
    {
        _viewModel.SetFilter(TodoFilter.Important);

        Add("从命令行来的");

        // 命令行插入不该改变用户正在看的筛选。
        Assert.Equal(TodoFilter.Important, _viewModel.Filter);
        Assert.DoesNotContain(_viewModel.Items, item => item.Title == "从命令行来的");
        Assert.Contains(_viewModel.AllItems, item => item.Title == "从命令行来的");
    }

    [Fact]
    public void Update_ChangesOnlyTheGivenFields()
    {
        var added = Add("原标题", ("note", "原备注"));

        var updated = Assert.IsType<TodoResultDto>(Run(Request("todo.update", new Dictionary<string, object?>
        {
            ["id"] = added.Id,
            ["title"] = "新标题",
        }))).Todo;

        Assert.Equal("新标题", updated.Title);
        Assert.Equal("原备注", updated.Note);
    }

    [Fact]
    public void Done_ThenUndone_TogglesTheSameItem()
    {
        var added = Add("打勾");

        var done = Assert.IsType<TodoResultDto>(Run(Request("todo.done", new Dictionary<string, object?>
        {
            ["id"] = added.Id,
        }))).Todo;
        Assert.True(done.Done);

        var undone = Assert.IsType<TodoResultDto>(Run(Request("todo.undone", new Dictionary<string, object?>
        {
            ["id"] = added.Id,
        }))).Todo;
        Assert.False(undone.Done);
    }

    [Fact]
    public void Delete_NeedsExplicitConfirmation()
    {
        var added = Add("别乱删");

        var exception = Assert.Throws<CliException>(() =>
            Run(Request("todo.delete", new Dictionary<string, object?> { ["id"] = added.Id })));
        Assert.Equal(CliErrorCodes.Confirm, exception.Code);
        Assert.Single(_viewModel.AllItems);

        Run(Request("todo.delete", new Dictionary<string, object?>
        {
            ["id"] = added.Id,
            ["force"] = true,
        }));
        Assert.Empty(_viewModel.AllItems);
    }

    [Fact]
    public void UnknownCommand_IsReportedInsteadOfIgnored()
    {
        var exception = Assert.Throws<CliException>(() => Run(Request("todo.explode")));
        Assert.Equal(CliErrorCodes.Unsupported, exception.Code);
    }

    [Fact]
    public void MissingTodo_IsNotFoundNotASilentSuccess()
    {
        var exception = Assert.Throws<CliException>(() =>
            Run(Request("todo.done", new Dictionary<string, object?> { ["id"] = 99999L })));
        Assert.Equal(CliErrorCodes.NotFound, exception.Code);
    }

    [Fact]
    public void Status_CountsOpenAndDoneItems()
    {
        Add("没做完的");
        var done = Add("做完的");
        Run(Request("todo.done", new Dictionary<string, object?> { ["id"] = done.Id }));

        var status = Assert.IsType<StatusDto>(Run(Request("status")));

        Assert.True(status.Running);
        Assert.Equal(2, status.TodoTotal);
        Assert.Equal(1, status.TodoOpen);
        Assert.Equal(1, status.TodoDone);
    }

    [Fact]
    public void SameDedupeKeyTwice_LeavesOneTodo()
    {
        var first = Assert.IsType<TodoResultDto>(Run(Request("todo.add", new Dictionary<string, object?>
        {
            ["title"] = "交周报",
            ["dedupe-key"] = "agent-42",
        })));
        Assert.False(first.Deduplicated);

        // agent 超时重试：同一把键再写一次，应该拿回原来那条，而不是多一条。
        var second = Assert.IsType<TodoResultDto>(Run(Request("todo.add", new Dictionary<string, object?>
        {
            ["title"] = "交周报",
            ["dedupe-key"] = "agent-42",
        })));

        Assert.True(second.Deduplicated);
        Assert.Equal(first.Todo.Id, second.Todo.Id);
        Assert.Single(_viewModel.AllItems);
    }

    [Fact]
    public void Subtask_AddThenDone_UsesOneBasedIndex()
    {
        var parent = Add("写周报");

        Run(Request("todo.subtask.add", new Dictionary<string, object?>
        {
            ["todo"] = parent.Id,
            ["title"] = "收集数据",
        }));
        Run(Request("todo.subtask.add", new Dictionary<string, object?>
        {
            ["todo"] = parent.Id,
            ["title"] = "写正文",
        }));

        var afterDone = Assert.IsType<TodoResultDto>(Run(Request("todo.subtask.done", new Dictionary<string, object?>
        {
            ["todo"] = parent.Id,
            ["index"] = 2L,
        })));

        Assert.Equal(2, afterDone.Todo.Subtasks.Count);
        Assert.False(afterDone.Todo.Subtasks[0].Done);
        Assert.True(afterDone.Todo.Subtasks[1].Done);
    }

    [Fact]
    public void Subtask_AddAndUpdate_SupportAllFields()
    {
        var parent = Add("项目发布");

        var afterAdd = Assert.IsType<TodoResultDto>(Run(Request("todo.subtask.add", new Dictionary<string, object?>
        {
            ["todo"] = parent.Id,
            ["title"] = "核对清单",
            ["due"] = "2026-12-12 10:00",
            ["note"] = "先核对版本号",
            ["done"] = true,
        })));

        var sub = Assert.Single(afterAdd.Todo.Subtasks);
        Assert.Equal("核对清单", sub.Title);
        Assert.Equal("先核对版本号", sub.Note);
        Assert.StartsWith("2026-12-12T10:00", sub.Due!);
        Assert.True(sub.Done);

        var afterUpdate = Assert.IsType<TodoResultDto>(Run(Request("todo.subtask.update", new Dictionary<string, object?>
        {
            ["todo"] = parent.Id,
            ["index"] = 1L,
            ["title"] = "最终核对",
            ["note"] = "已双人复核",
            ["clear-due"] = true,
            ["done"] = false,
        })));

        var updated = Assert.Single(afterUpdate.Todo.Subtasks);
        Assert.Equal("最终核对", updated.Title);
        Assert.Equal("已双人复核", updated.Note);
        Assert.Null(updated.Due);
        Assert.False(updated.Done);
    }

    [Fact]
    public void SubtaskIndexOutOfRange_IsNotFound()
    {
        var parent = Add("只有一条");
        Run(Request("todo.subtask.add", new Dictionary<string, object?>
        {
            ["todo"] = parent.Id,
            ["title"] = "唯一一条",
        }));

        var exception = Assert.Throws<CliException>(() =>
            Run(Request("todo.subtask.done", new Dictionary<string, object?>
            {
                ["todo"] = parent.Id,
                ["index"] = 5L,
            })));

        Assert.Equal(CliErrorCodes.NotFound, exception.Code);
    }

    [Fact]
    public void CalendarCommands_WithoutService_SaySoInsteadOfCrashing()
    {
        var exception = Assert.Throws<CliException>(() => Run(Request("cal.calendars")));
        Assert.Equal(CliErrorCodes.Unsupported, exception.Code);
    }

    [Fact]
    public void Schema_DescribesEveryCommandWithAUsageLine()
    {
        var schema = Assert.IsType<SchemaDto>(Run(Request("schema")));

        Assert.NotEmpty(schema.Commands);
        Assert.All(schema.Commands, command => Assert.False(string.IsNullOrWhiteSpace(command.Usage)));
        Assert.Contains(schema.Commands, command => command.Cmd == "cal.add");
    }

    private TodoDto Add(string title, params (string Key, object? Value)[] extra)
    {
        var args = new Dictionary<string, object?> { ["title"] = title };
        foreach (var (key, value) in extra)
        {
            args[key] = value;
        }

        return Assert.IsType<TodoResultDto>(Run(Request("todo.add", args))).Todo;
    }

    private object? Run(CliRequest request) =>
        _cli.HandleAsync(request, CancellationToken.None).GetAwaiter().GetResult();

    private static CliRequest Request(string cmd, Dictionary<string, object?>? args = null)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in args ?? new Dictionary<string, object?>())
        {
            values[key] = value is null
                ? JsonSerializer.SerializeToElement((object?)null, CliProtocol.Json)
                : JsonSerializer.SerializeToElement(value, value.GetType(), CliProtocol.Json);
        }

        return new CliRequest { Cmd = cmd, Args = values };
    }
}
