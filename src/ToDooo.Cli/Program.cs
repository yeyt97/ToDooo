using ToDooo.Cli;

// 全部实现都在 CliEntry 里：这一层只负责把退出码交还给调用方。
// agent 抓到的是退出码 + stdout/stderr，所以退出码的语义写在 CliEntry.ExitCodeFor 里。
return await CliEntry.RunAsync(args);
