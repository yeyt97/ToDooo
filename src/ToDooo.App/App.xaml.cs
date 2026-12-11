using System.IO;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using ToDooo.Interop;
using ToDooo.Services;

namespace ToDooo;

public partial class App : Application
{
    private DispatcherQueue? _dispatcher;
    private MainWindow? _window;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    /// <summary>上一次弹「保存失败」提示的时间，避免循环写失败时刷屏。</summary>
    private static DateTime _lastErrorNoticeUtc = DateTime.MinValue;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // 不标记 Handled 的话，任何一个没接住的异常都会直接结束进程，
            // 用户正在编辑的内容会连同进程一起没掉。这里兜住、留痕、提示，然后继续跑。
            ReportUnexpected(e.Exception, "界面异常");
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ReportUnexpected(e.ExceptionObject as Exception, "后台线程异常");

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ReportUnexpected(e.Exception, "未观察到的任务异常");
            e.SetObserved();
        };
    }

    public TodoRepository Repository { get; private set; } = null!;

    public SettingsService Settings { get; private set; } = null!;

    public Notifier Notifier { get; private set; } = null!;

    public CalendarRepository CalendarCache { get; private set; } = null!;

    public CalendarSyncService CalendarSync { get; private set; } = null!;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!EnsureSingleInstance())
        {
            return;
        }

        EnsureAppUserModelId();

        AppPaths.Ensure();

        EnableDarkWin32Menus();

        // 数据库打不开（损坏、被占用、磁盘故障）时不要直接死在启动阶段：
        // 先试着用最近一次备份还原，再退化成「只能看、写不进去」的状态并告知用户。
        try
        {
            Repository = new TodoRepository(AppPaths.DatabasePath, AppPaths.BackupDir);
            Repository.Initialize();
        }
        catch (Exception exception)
        {
            Repository = DatabaseRecovery.RecoverOrFallback(exception);
        }

        Repository.WriteFailed += message => NotifyStorageProblem(message);

        Settings = new SettingsService();
        ApplyAccentColor(Settings.Current.CustomAccentColor);
        _uiSettings.ColorValuesChanged += (_, _) =>
            _dispatcher?.TryEnqueue(() => ApplyAccentColor(Settings.Current.CustomAccentColor));
        // 地点联想的数据源来自设置（Nominatim / Photon / 高德），先应用再建窗口。
        PlaceSearchService.Configure(Settings.Current.PlaceSearchProvider, Settings.Current.PlaceSearchAmapKey);
        Notifier = new Notifier();
        Notifier.Initialize();

        // 通知图标要在 SDK 注册完之后覆盖：注册动作会重新生成一张 709 字节的占位 PNG，
        // 提前写会被它盖掉。放到注册之后，并留一点时间让它落盘。
        ScheduleNotificationIconRefresh();

        CalendarCache = new CalendarRepository(AppPaths.DatabasePath);
        CalendarCache.Initialize();
        CalendarSync = new CalendarSyncService(CalendarCache, Settings);

        _window = new MainWindow(Repository, Settings, Notifier, CalendarSync);
        Notifier.Fallback = _window.ShowBalloon;
        _window.Startup(IsBackgroundLaunch(Environment.GetCommandLineArgs()));

        if (DatabaseRecovery.Report is { } recoveryReport)
        {
            _window.ShowBalloon("数据恢复", recoveryReport);
        }
        else if (DatabaseRecovery.UsingTemporaryDatabase)
        {
            _window.ShowBalloon("临时数据库", "当前改动不会写入原数据，数据目录里的文件请及时复制走。");
        }

        CountdownStore.SaveFailed += () => NotifyStorageProblem("倒数日保存失败");        StickyNoteStore.SaveFailed += () => NotifyStorageProblem("便签保存失败");
    }

    /// <summary>
    /// 写盘/写库失败时统一提示一次。同一分钟内只提示一条，避免一次故障刷满托盘。
    /// 重点是把「失败」说出来——静默吞掉会让用户以为已经保存好了。
    /// </summary>
    private void NotifyStorageProblem(string message)
    {
        Log(new InvalidOperationException(message));

        var now = DateTime.UtcNow;
        if ((now - _lastErrorNoticeUtc).TotalSeconds < 60)
        {
            return;
        }

        _lastErrorNoticeUtc = now;
        _dispatcher?.TryEnqueue(() =>
            _window?.ShowBalloon("没有保存成功", $"{message}，内容仍保留在窗口中，请稍后重试。"));
    }

    /// <summary>
    /// 非打包应用的 AppUserModelID 默认是 exe 路径，系统通知会因此落到一个没有图标注册的身份上，
    /// 左上角显示成默认占位图。固定一个稳定 ID，并在注册表里给这个 ID 挂上应用图标，
    /// 通知左上角、任务栏就都和托盘用同一张图。
    /// </summary>
    private static void EnsureAppUserModelId()
    {
        const string appId = "ToDooo.App";
        try
        {
            NativeMethods.SetCurrentProcessExplicitAppUserModelID(appId);

            var exePath = Environment.ProcessPath;
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            var displayIcon = File.Exists(icoPath) ? icoPath : exePath;

            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Classes\AppUserModelId\" + appId);
            key?.SetValue("DisplayName", "ToDooo");
            if (!string.IsNullOrEmpty(displayIcon))
            {
                key?.SetValue("DisplayIcon", displayIcon);
            }

        }
        catch
        {
            // 注册失败只影响通知图标，不影响通知本身
        }
    }

    /// <summary>
    /// SDK 注册通知后会异步生成占位图标 PNG。这里等它一会儿再覆盖成应用真实图标，
    /// 之后再重试一次，避免和 SDK 的写入抢先后顺序。
    /// </summary>
    private void ScheduleNotificationIconRefresh()
    {
        var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
        if (!File.Exists(pngPath))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (var delayMs in new[] { 1200, 3000, 6000 })
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                CopyNotificationIconPng("ToDooo.App", pngPath);
            }
        });
    }

    /// <summary>
    /// 把随包发布的 AppIcon.png 复制到 SDK 约定的通知图标位置。
    /// 这张 PNG 是构建时由同一个 ico 转出来的，和托盘、exe 图标同源。
    /// </summary>
    private static void CopyNotificationIconPng(string appId, string pngPath)
    {
        try
        {
            var target = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsAppSDK", appId + ".png");

            // 内容一致就不重写：SDK 每次启动都会在这里生成占位图，比较大小能快速判断是不是我们的。
            if (File.Exists(target) && new FileInfo(target).Length == new FileInfo(pngPath).Length)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(pngPath, target, overwrite: true);
        }
        catch
        {
            // 复制失败就沿用系统占位图，不影响通知
        }
    }

    /// <summary>
    /// 把主题强调色写进 AccentBrush / AccentGradientBrush 以及 WinUI 原生控件的
    /// SystemAccentColor / AccentFillColor* / ToggleSwitch / Slider / Button 资源：
    /// customHex 为空或无效时跟随系统强调色；就地改颜色，不用重启。
    /// </summary>
    public static void ApplyAccentColor(string? customHex = null)
    {
        Windows.UI.Color accent;
        Windows.UI.Color light1;
        Windows.UI.Color light2;
        Windows.UI.Color light3;
        Windows.UI.Color dark1;
        Windows.UI.Color dark2;
        Windows.UI.Color dark3;

        if (TryParseHexColor(customHex, out var custom))
        {
            accent = custom;
            light1 = BlendColor(custom, Microsoft.UI.Colors.White, 0.18);
            light2 = BlendColor(custom, Microsoft.UI.Colors.White, 0.35);
            light3 = BlendColor(custom, Microsoft.UI.Colors.White, 0.55);
            dark1 = BlendColor(custom, Microsoft.UI.Colors.Black, 0.15);
            dark2 = BlendColor(custom, Microsoft.UI.Colors.Black, 0.30);
            dark3 = BlendColor(custom, Microsoft.UI.Colors.Black, 0.45);
        }
        else
        {
            var ui = new Windows.UI.ViewManagement.UISettings();
            accent = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
            light1 = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight1);
            light2 = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight2);
            light3 = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentLight3);
            dark1 = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentDark1);
            dark2 = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentDark2);
            dark3 = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.AccentDark3);
        }

        var res = Application.Current.Resources;
        if (res["AccentBrush"] is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
        {
            brush.Color = accent;
        }

        if (res["AccentGradientBrush"] is Microsoft.UI.Xaml.Media.LinearGradientBrush gradient &&
            gradient.GradientStops.Count >= 2)
        {
            gradient.GradientStops[0].Color = light2;
            gradient.GradientStops[1].Color = accent;
        }

        res["SystemAccentColor"] = accent;
        res["SystemAccentColorLight1"] = light1;
        res["SystemAccentColorLight2"] = light2;
        res["SystemAccentColorLight3"] = light3;
        res["SystemAccentColorDark1"] = dark1;
        res["SystemAccentColorDark2"] = dark2;
        res["SystemAccentColorDark3"] = dark3;

        SetResourceBrush(res, "SystemControlHighlightAccentBrush", accent);
        SetResourceBrush(res, "AccentFillColorDefaultBrush", accent);
        SetResourceBrush(res, "AccentFillColorSecondaryBrush", WithAlpha(accent, 0xE6));
        SetResourceBrush(res, "AccentFillColorTertiaryBrush", WithAlpha(accent, 0xCC));
        SetResourceBrush(res, "AccentTextFillColorPrimaryBrush", light2);
        SetResourceBrush(res, "AccentTextFillColorSecondaryBrush", light3);
        SetResourceBrush(res, "AccentTextFillColorTertiaryBrush", light1);

        SetResourceBrush(res, "ToggleSwitchFillOn", accent);
        SetResourceBrush(res, "ToggleSwitchFillOnPointerOver", light1);
        SetResourceBrush(res, "ToggleSwitchFillOnPressed", dark1);
        SetResourceBrush(res, "ToggleSwitchStrokeOn", accent);
        SetResourceBrush(res, "ToggleSwitchStrokeOnPointerOver", light1);
        SetResourceBrush(res, "ToggleSwitchStrokeOnPressed", dark1);

        SetResourceBrush(res, "SliderTrackValueFill", accent);
        SetResourceBrush(res, "SliderTrackValueFillPointerOver", light1);
        SetResourceBrush(res, "SliderTrackValueFillPressed", dark1);
        SetResourceBrush(res, "SliderThumbBackground", accent);
        SetResourceBrush(res, "SliderThumbBackgroundPointerOver", light1);
        SetResourceBrush(res, "SliderThumbBackgroundPressed", dark1);

        SetResourceBrush(res, "AccentButtonBackground", accent);
        SetResourceBrush(res, "AccentButtonBackgroundPointerOver", light1);
        SetResourceBrush(res, "AccentButtonBackgroundPressed", dark1);

        SetResourceBrush(res, "CheckBoxCheckBackgroundFillChecked", accent);
        SetResourceBrush(res, "CheckBoxCheckBackgroundFillCheckedPointerOver", light1);
        SetResourceBrush(res, "CheckBoxCheckBackgroundFillCheckedPressed", dark1);
        SetResourceBrush(res, "CheckBoxCheckBackgroundStrokeChecked", accent);
        SetResourceBrush(res, "CheckBoxCheckBackgroundStrokeCheckedPointerOver", light1);
        SetResourceBrush(res, "CheckBoxCheckBackgroundStrokeCheckedPressed", dark1);
    }

    private static void SetResourceBrush(ResourceDictionary res, string key, Windows.UI.Color color)
    {
        if (res.ContainsKey(key) && res[key] is Microsoft.UI.Xaml.Media.SolidColorBrush existing)
        {
            existing.Color = color;
        }
        else
        {
            res[key] = new Microsoft.UI.Xaml.Media.SolidColorBrush(color);
        }
    }

    private static Windows.UI.Color WithAlpha(Windows.UI.Color c, byte alpha) =>
        Windows.UI.Color.FromArgb(alpha, c.R, c.G, c.B);

    private static Windows.UI.Color BlendColor(Windows.UI.Color from, Windows.UI.Color to, double amount) =>
        Windows.UI.Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round(from.R + (to.R - from.R) * amount), 0, 255),
            (byte)Math.Clamp((int)Math.Round(from.G + (to.G - from.G) * amount), 0, 255),
            (byte)Math.Clamp((int)Math.Round(from.B + (to.B - from.B) * amount), 0, 255));

    public static bool TryParseHexColor(string? hex, out Windows.UI.Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var raw = hex.Trim();
        if (raw.StartsWith('#'))
        {
            raw = raw[1..];
        }

        if (raw.Length != 6 ||
            !byte.TryParse(raw[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(raw[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(raw[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return false;
        }

        color = Windows.UI.Color.FromArgb(255, r, g, b);
        return true;
    }

    // Win32 弹出菜单（托盘右键菜单）跟随 App 的深色主题。
    // 不设置「首选应用模式」时，托盘菜单永远是经典亮色不透明样式，
    // 和界面里 WinUI 的深色亚克力 flyout 明显不是一套东西。
    private static void EnableDarkWin32Menus()
    {
        try
        {
            NativeMethods.SetPreferredAppMode(2); // 2 = ForceDark
            NativeMethods.FlushMenuThemes();
        }
        catch (Exception exception)
        {
            // 旧系统上这两个序号可能不存在，菜单退回系统默认样式，不影响功能。
            Log(exception);
        }
    }

    /// <summary>
    /// 命令行入口（td.exe）把 app 拉起来时会带 /bg：只待在托盘里待命，不把主窗弹到用户脸上。
    /// </summary>
    private static bool IsBackgroundLaunch(string[] commandLine) =>
        commandLine.Any(value =>
            string.Equals(value, "/bg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "--background", StringComparison.OrdinalIgnoreCase));

    private bool EnsureSingleInstance()
    {
        try
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            // key 跟着数据目录走：默认目录仍是 ToDooo-main，截图/调试用的独立目录互不干扰。
            var main = AppInstance.FindOrRegisterForKey(AppPaths.InstanceKey);
            if (main.IsCurrent)
            {
                main.Activated += (_, _) =>
                    _dispatcher?.TryEnqueue(() => _window?.ShowFromTray());
                return true;
            }

            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            main.RedirectActivationToAsync(activation).AsTask().Wait(3000);
            Environment.Exit(0);
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>把异常记进 error.log。除已知的「用户可自愈」错误外，一律留痕。</summary>
    public static void LogException(Exception exception) => Log(exception);

    private static void ReportUnexpected(Exception? exception, string source)
    {
        if (exception is null)
        {
            return;
        }

        Log(exception);

        // 后台线程的未处理异常没法恢复，只能记下来；界面线程的已经被兜住，继续跑。
        _ = source;
    }

    private const long MaxLogBytes = 1024 * 1024;

    private static void Log(Exception exception)
    {
        try
        {
            AppPaths.Ensure();
            RotateLogIfNeeded();
            File.AppendAllText(AppPaths.LogPath, $"[{DateTime.Now:O}] {exception}\r\n");
        }
        catch
        {
            // 日志失败忽略
        }
    }

    /// <summary>error.log 超过 1MB 就滚成 error.log.1，避免长年累月无限增长。</summary>
    private static void RotateLogIfNeeded()
    {
        var path = AppPaths.LogPath;
        if (!File.Exists(path) || new FileInfo(path).Length < MaxLogBytes)
        {
            return;
        }

        var archive = path + ".1";
        if (File.Exists(archive))
        {
            File.Delete(archive);
        }

        File.Move(path, archive);
    }
}
