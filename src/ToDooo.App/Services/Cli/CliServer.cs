using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using ToDooo.Cli;

namespace ToDooo.Services.Cli;

/// <summary>
/// 命令行入口（td.exe）的服务端。
///
/// 一条连接只处理一条请求：连上 → 读一行 JSON → 转到 UI 线程执行 → 写回一行 JSON → 关掉。
/// 不做长连接和分帧，是为了让"谁在什么时候改了数据"这件事简单到不用想；
/// 管道的连接开销在这个量级上可以忽略。
///
/// 监听线程上任何异常都不许往外抛：CLI 不可用只是少一个入口，不能连累 app。
/// </summary>
public sealed class CliServer : IDisposable
{
    /// <summary>一条请求最多等这么久。超过就回 timeout，而不是让 td 一直挂着。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>写日程要真的连 iCloud，给宽一点。</summary>
    private static readonly TimeSpan CalendarTimeout = TimeSpan.FromSeconds(45);

    private const int MaxInstances = 4;

    private readonly DispatcherQueue _dispatcher;
    private readonly CliCommands _commands;
    private readonly CancellationTokenSource _cts = new();

    public CliServer(DispatcherQueue dispatcher, CliCommands commands)
    {
        _dispatcher = dispatcher;
        _commands = commands;
    }

    public void Start()
    {
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    CliProtocol.PipeName,
                    PipeDirection.InOut,
                    MaxInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                // 已经连上：把管子交给处理任务，循环立刻回去收下一个连接。
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => ServeAsync(connected));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception)
            {
                // 管道名被占、权限异常之类：歇一下再试，别把这里转成忙等。
                pipe?.Dispose();
                try
                {
                    await Task.Delay(500, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        try
        {
            using (pipe)
            using (var reader = new StreamReader(pipe, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
            {
                var line = await reader.ReadLineAsync()
                    .WaitAsync(RequestTimeout, _cts.Token)
                    .ConfigureAwait(false);

                var response = await ExecuteAsync(line).ConfigureAwait(false);
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, CliProtocol.Json))
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 客户端断在半路、超时、取消：都不值得留痕，更不该影响下一条请求。
        }
    }

    private async Task<CliResponse> ExecuteAsync(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return CliResponse.Fail(CliErrorCodes.Usage, "空请求。");
        }

        if (line.Length > CliProtocol.MaxRequestChars)
        {
            return CliResponse.Fail(CliErrorCodes.Usage, "请求太长，拒绝处理。");
        }

        CliRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CliRequest>(line, CliProtocol.Json);
        }
        catch (JsonException exception)
        {
            return CliResponse.Fail(CliErrorCodes.Usage, $"请求不是合法 JSON：{exception.Message}");
        }

        if (request is null)
        {
            return CliResponse.Fail(CliErrorCodes.Usage, "空请求。");
        }

        if (request.Protocol != CliProtocol.Version)
        {
            return CliResponse.Fail(CliErrorCodes.ProtocolMismatch,
                $"td 的协议版本是 {request.Protocol}，app 是 {CliProtocol.Version}。装同一版的 td 和 ToDooo。");
        }

        // 写日程要连 iCloud，跟纯本地的待办不是一个量级，单独给宽一点的时间。
        var timeout = request.Cmd.StartsWith("cal.", StringComparison.Ordinal)
            ? CalendarTimeout
            : RequestTimeout;

        try
        {
            var payload = await RunOnUiAsync(() => _commands.HandleAsync(request, _cts.Token))
                .WaitAsync(timeout, _cts.Token)
                .ConfigureAwait(false);

            return CliResponse.Success(payload);
        }
        catch (CliException exception)
        {
            return CliResponse.Fail(exception.Code, exception.Message);
        }
        catch (OperationCanceledException)
        {
            return CliResponse.Fail(CliErrorCodes.Timeout, "app 正在退出，请求没有执行。");
        }
        catch (TimeoutException)
        {
            return CliResponse.Fail(CliErrorCodes.Timeout,
                $"app 在 {timeout.TotalSeconds:0} 秒内没处理完这条请求。");
        }
        catch (Exception exception)
        {
            return CliResponse.Fail(CliErrorCodes.Internal, exception.Message);
        }
    }

    /// <summary>
    /// 把活儿扔回 UI 线程执行并等结果。
    /// 视图模型里是绑定用的 ObservableCollection，换线程改会直接抛，所以这一步不能省。
    /// </summary>
    private Task<T> RunOnUiAsync<T>(Func<Task<T>> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        var queued = _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                completion.TrySetResult(await work());
            }
            catch (OperationCanceledException)
            {
                completion.TrySetCanceled();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });

        if (!queued)
        {
            completion.TrySetException(new InvalidOperationException("UI 线程不可用，app 可能正在关闭。"));
        }

        return completion.Task;
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // 取消本身失败也无所谓，进程马上就要结束了
        }
    }
}
