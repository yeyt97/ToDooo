using System.IO.Pipes;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ToDooo.Cli;

/// <summary>
/// 把一条请求送进正在运行的 ToDooo。
///
/// app 没在跑时（默认）用 /bg 把它拉起来再重试：命令行入口的使用者往往就是"在别处干活的 agent"，
/// 它不该关心托盘里有没有这个程序。加 --no-start 可以关掉这个行为。
/// </summary>
internal static class PipeClient
{
    /// <summary>连不上就当作"没在跑"，别让每条命令都卡一秒。</summary>
    private const int ConnectTimeoutMs = 400;

    /// <summary>等 app 启动并开始监听的上限。</summary>
    private const int StartupWaitSeconds = 20;

    /// <summary>连上之后等回话的上限：要盖住 app 侧写日程的 45 秒超时，留一点余量。</summary>
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(55);

    public static async Task<CliResponse?> SendAsync(
        CliRequest request, bool autoStart, CancellationToken token)
    {
        var line = JsonSerializer.Serialize(request, CliProtocol.Json);

        if (await TrySendAsync(line, token) is { } first)
        {
            return first;
        }

        if (!autoStart)
        {
            return null;
        }

        StartApp();

        var deadline = DateTime.UtcNow.AddSeconds(StartupWaitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, token);
            if (await TrySendAsync(line, token) is { } retried)
            {
                return retried;
            }
        }

        throw new CliException(CliErrorCodes.AppUnavailable,
            "ToDooo 没能在 20 秒内起来。手动打开一次看看，或者翻 %LocalAppData%\\ToDooo\\error.log。");
    }

    /// <summary>连一次、发一行、读一行。没人在听就返回 null（不是错误）。</summary>
    private static async Task<CliResponse?> TrySendAsync(string line, CancellationToken token)
    {
        NamedPipeClientStream pipe;

        // 连接阶段失败一律当作"app 没开着"：这里报错没有意义，上层会去拉起 app 再试。
        try
        {
            pipe = new NamedPipeClientStream(
                ".", CliProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

            await pipe.ConnectAsync(ConnectTimeoutMs, token);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        using (pipe)
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false));
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(line);

            string? reply;
            try
            {
                reply = await reader.ReadLineAsync().WaitAsync(ReplyTimeout);
            }
            catch (TimeoutException)
            {
                // 连上了但 app 不回话：这里绝不能重发，否则同一条待办会写进去两次。
                throw new CliException(CliErrorCodes.Timeout, "ToDooo 收到请求后没有回话，可能正卡在别的操作上。");
            }

            if (string.IsNullOrWhiteSpace(reply))
            {
                throw new CliException(CliErrorCodes.Internal, "ToDooo 没有回话。");
            }

            return JsonSerializer.Deserialize<CliResponse>(reply, CliProtocol.Json)
                ?? throw new CliException(CliErrorCodes.Internal, "ToDooo 的回复看不懂。");
        }
    }

    /// <summary>用 /bg 拉起托盘实例：只占托盘，不弹主窗。</summary>
    private static void StartApp()
    {
        var exe = ResolveAppPath()
            ?? throw new CliException(CliErrorCodes.AppUnavailable,
                "找不到 ToDooo.exe。把 td.exe 和 ToDooo.exe 放同一个目录，或者用环境变量 TODOOO_APP 指定路径。");

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "/bg",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
            });
        }
        catch (Exception exception)
        {
            throw new CliException(CliErrorCodes.AppUnavailable, $"启动 ToDooo 失败：{exception.Message}");
        }
    }

    private static string? ResolveAppPath()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("TODOOO_APP");
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
        {
            return fromEnvironment;
        }

        var baseDirectory = AppContext.BaseDirectory;

        // 发布布局有两种：td.exe 和 ToDooo.exe 并排（解压即用），
        // 或者 td.exe 在 <安装目录>\cli\ 里（安装包把 cli 加进了 PATH）。
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDirectory, "ToDooo.exe"),
                     Path.Combine(baseDirectory, "..", "ToDooo.exe"),
                 })
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // 路径拼接出问题就试下一个候选
            }
        }

        return null;
    }
}
