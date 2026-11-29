using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using ToDooo.Helpers;
using ToDooo.Interop;
using ToDooo.Models;
using ToDooo.Services;
using Windows.Graphics;

namespace ToDooo.Views;

/// <summary>
/// 新建/编辑倒数日的小窗，版式与日程编辑窗一致：主卡片（名称 + 日期）+ 备注 + 底部按钮。
/// </summary>
public sealed partial class CountdownDialog : Window
{
    private const int LogicalWidth = 420;

    // 只有「名称 + 日期」两行内容，窗口按内容收着点，别留一大片空白。
    private const int LogicalHeight = 236;

    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SettingsService _settings;
    private readonly CountdownItem? _editing;
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private DesktopAcrylicController? _acrylic;
    private SystemBackdropConfiguration? _backdropConfig;
    private bool _finished;
    private bool _saved;

    /// <summary>保存时收集的结果，供调用方写库。</summary>
    public (string Title, DateTime Date)? Result2 { get; private set; }

    public Task<bool> Result => _result.Task;

    public CountdownDialog(SettingsService settings, DateTime initialDate, CountdownItem? editing = null)
    {
        _settings = settings;
        _editing = editing;

        InitializeComponent();
        Root.RequestedTheme = Appearance.ToElementTheme((ThemeMode)settings.Current.ThemeMode);
        ThemePalette.ApplyTextControlPalette(Root.Resources);

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));

        ConfigureWindow();
        ApplyWindowMaterial();

        HeaderTitle.Text = editing is null ? "新建倒数日" : "编辑倒数日";
        TitleBox.Text = editing?.Title ?? string.Empty;
        DatePicker.Date = new DateTimeOffset((editing?.TargetDate ?? initialDate).Date);

        Closed += OnClosed;
    }

    public void ShowOver(AppWindow? owner, bool topmost = false)
    {
        ToDooo.Helpers.WindowOwnership.Attach(_hwnd, owner);
        MoveCenterOver(owner);
        ApplyLogicalSize(DpiScale.ForOwner(owner, _hwnd));
        MoveCenterOver(owner);
        WindowCloak.ShowCloaked(_hwnd, Root, DispatcherQueue, () =>
        {
            _appWindow.Show();
            if (topmost)
            {
                NativeMethods.SetWindowPos(
                    _hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            Activate();
            TitleBox.Focus(FocusState.Programmatic);
        });
    }

    private void ConfigureWindow()
    {
        _appWindow.Title = "倒数日";
        _appWindow.IsShownInSwitchers = false;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        var style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style &= ~(NativeMethods.WS_THICKFRAME | NativeMethods.WS_DLGFRAME
            | NativeMethods.WS_CAPTION | NativeMethods.WS_BORDER);
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

        var round = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var noBorder = NativeMethods.DWMWA_COLOR_NONE;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));

        ExtendsContentIntoTitleBar = false;
    }

    private void ApplyWindowMaterial()
    {
        var dark = Appearance.IsDark((ThemeMode)_settings.Current.ThemeMode);
        var darkFlag = dark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(
            _hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

        _backdropConfig = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light,
        };
        _acrylic = WindowAcrylic.Apply(
            this, Appearance.TintForOpacity(_settings.Current.WindowOpacity), dark, _backdropConfig,
            (Appearance.TintMode)Math.Clamp(_settings.Current.WindowTintMode, 0, Appearance.TintCount - 1),
            _settings.Current.CustomTintColor);
    }

    private void ApplyLogicalSize(double scale)
    {
        _appWindow.Resize(new SizeInt32(
            (int)Math.Round(LogicalWidth * scale),
            (int)Math.Round(LogicalHeight * scale)));
    }

    private void MoveCenterOver(AppWindow? owner)
    {
        var size = _appWindow.Size;
        var point = new PointInt32(0, 0);
        var placed = false;

        if (owner is not null)
        {
            var ownerHwnd = Win32Interop.GetWindowFromWindowId(owner.Id);
            if (NativeMethods.GetWindowRect(ownerHwnd, out var rect))
            {
                point = new PointInt32(
                    rect.Left + ((rect.Right - rect.Left) - size.Width) / 2,
                    rect.Top + ((rect.Bottom - rect.Top) - size.Height) / 2);
                placed = true;
            }
        }
        else if (NativeMethods.GetCursorPos(out var cursor))
        {
            // 没有宿主窗口时贴着光标出现，别动不动甩到屏幕正中。
            point = new PointInt32(
                cursor.X - (size.Width / 2),
                cursor.Y - 20);
            placed = true;
        }

        var area = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest).WorkArea;
        if (!placed)
        {
            point = new PointInt32(
                area.X + ((area.Width - size.Width) / 2),
                area.Y + ((area.Height - size.Height) / 2));
        }

        _appWindow.Move(new PointInt32(
            Math.Clamp(point.X, area.X, area.X + Math.Max(0, area.Width - size.Width)),
            Math.Clamp(point.Y, area.Y, area.Y + Math.Max(0, area.Height - size.Height))));
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        if (focused is TextBox)
        {
            // 点空白处把焦点从输入框收回来（否则回车会继续喂给输入框）。
            // 这里不需要等结果，但也不能让任务悄悄抛出：显式丢弃并观察异常。
            _ = FocusManager.TryFocusAsync(Root, FocusState.Pointer);
        }
    }

    private void TitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            Finish(true);
        }
    }

    // ---- 窗口拖动 ----------------------------------------------------------

    private bool _dragging;
    private NativeMethods.POINT _dragStartCursor;
    private NativeMethods.RECT _dragStartRect;

    private void HeaderBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed ||
            !NativeMethods.GetCursorPos(out _dragStartCursor) ||
            !NativeMethods.GetWindowRect(_hwnd, out _dragStartRect))
        {
            return;
        }

        _dragging = ((UIElement)sender).CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void HeaderBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || !NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        NativeMethods.SetWindowPos(
            _hwnd, IntPtr.Zero,
            _dragStartRect.Left + cursor.X - _dragStartCursor.X,
            _dragStartRect.Top + cursor.Y - _dragStartCursor.Y,
            _dragStartRect.Right - _dragStartRect.Left,
            _dragStartRect.Bottom - _dragStartRect.Top,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

        e.Handled = true;
    }

    private void HeaderBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void HeaderBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;

    // ---- 收尾 --------------------------------------------------------------

    private void SaveButton_Click(object sender, RoutedEventArgs e) => Finish(true);

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Finish(false);

    private void CancelAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Finish(false);
    }

    private void SaveAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Finish(true);
    }

    private void Finish(bool saved)
    {
        if (_finished)
        {
            return;
        }

        if (saved)
        {
            var title = TitleBox.Text.Trim();
            if (title.Length == 0)
            {
                TitleBox.Focus(FocusState.Programmatic);
                return;
            }

            var date = DatePicker.Date?.Date ?? DateTime.Today;
            Result2 = (title, date);
            _saved = true;
        }

        _appWindow.Hide();
        _finished = true;
        DispatcherQueue.TryEnqueue(Close);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _finished = true;
        WindowCloak.Cancel(_hwnd, reveal: false);
        _result.TrySetResult(_saved);
        WindowAcrylic.DetachAndDispose(ref _acrylic, ref _backdropConfig);
    }
}

