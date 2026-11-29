using ToDooo.Services;

namespace ToDooo;

public sealed partial class MainWindow
{
    /// <summary>倒数日数据源；UI 已并入日历侧栏，这里只托管存储实例并注入日历。</summary>
    private readonly CountdownStore _countdownStore = new();
}
