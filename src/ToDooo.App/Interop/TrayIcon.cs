using System.Runtime.InteropServices;
using System.IO;

namespace ToDooo.Interop;

public sealed class TrayIcon : IDisposable
{
    /// <summary>带橙色圆点角标的备用图标，用来表达「这里需要你看一眼」。</summary>
    private const string AttentionIconFile = "AttentionTray.ico";

    private readonly IntPtr _hwnd;
    private readonly uint _iconId;
    private readonly uint _callbackMessage;
    private readonly string _defaultTooltip;
    private readonly string? _iconFile;
    private NativeMethods.NOTIFYICONDATAW _data;
    private string _tooltip;
    private bool _attention;
    private bool _added;
    private bool _usesVersion4;

    public TrayIcon(IntPtr hwnd, uint iconId = 1, uint callbackMessage = NativeMethods.WM_TRAY,
        string tooltip = "ToDooo · 待办", string? iconFile = null)
    {
        _hwnd = hwnd;
        _iconId = iconId;
        _callbackMessage = callbackMessage;
        _iconFile = iconFile;
        _defaultTooltip = tooltip;
        _tooltip = tooltip;
    }

    public event Action? ShowRequested;

    public event Action? MenuRequested;

    public void Add()
    {
        if (_added)
        {
            return;
        }

        var icon = LoadIcon(_attention ? AttentionIconFile : _iconFile);
        _data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = _iconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP,
            uCallbackMessage = _callbackMessage,
            hIcon = icon,
            szTip = _tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };

        try
        {
            _added = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref _data);
            if (_added)
            {
                _data.uTimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
                _usesVersion4 = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_SETVERSION, ref _data);
            }
        }
        finally
        {
            // Explorer copies the icon during NIM_ADD; we own the loaded handle.
            if (icon != IntPtr.Zero && icon != new IntPtr(1))
            {
                NativeMethods.DestroyIcon(icon);
            }
        }
    }

    public void ReAdd()
    {
        _added = false;
        Add();
    }

    /// <summary>
    /// 需要用户注意时换成带橙色圆点角标的图标，并把悬浮提示换成具体原因；恢复正常后换回来。
    /// 状态没变化就直接返回——没有必要为了同样的状态反复调 NIM_MODIFY。
    /// </summary>
    public void SetAttention(bool attention, string? tooltip = null)
    {
        var nextTooltip = attention && !string.IsNullOrWhiteSpace(tooltip)
            ? tooltip
            : _defaultTooltip;
        if (_attention == attention && string.Equals(_tooltip, nextTooltip, StringComparison.Ordinal))
        {
            return;
        }

        _attention = attention;
        _tooltip = nextTooltip;
        if (!_added)
        {
            return;
        }

        var icon = LoadIcon(attention ? AttentionIconFile : _iconFile);
        _data.uFlags = NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP;
        _data.hIcon = icon;
        _data.szTip = nextTooltip;
        try
        {
            // Explorer copies the icon during the call; we own the handle afterwards.
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref _data);
        }
        finally
        {
            if (icon != IntPtr.Zero && icon != new IntPtr(1))
            {
                NativeMethods.DestroyIcon(icon);
            }
        }
    }

    /// <summary>
    /// 按文件名从 Assets 取图标；取不到（文件被删、便携版拷贝不全）就退回 exe 内嵌图标，
    /// 保证托盘上任何时候都有一张图，不会变成空白。
    /// </summary>
    private static IntPtr LoadIcon(string? iconFile)
    {
        const uint imageIcon = 1, loadFromFile = 0x10;
        if (iconFile is not null)
        {
            var loaded = NativeMethods.LoadImageW(
                IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", iconFile),
                imageIcon, 0, 0, loadFromFile);
            if (loaded != IntPtr.Zero)
            {
                return loaded;
            }
        }

        return NativeMethods.ExtractIconW(IntPtr.Zero, Environment.ProcessPath ?? string.Empty, 0);
    }

    public void HandleMessage(IntPtr lParam)
    {
        var message = (int)(lParam.ToInt64() & 0xFFFF);
        switch (message)
        {
            // A mouse click may also generate NIN_SELECT; only act on button release.
            case NativeMethods.NIN_KEYSELECT when _usesVersion4:
            case NativeMethods.WM_LBUTTONUP:
                ShowRequested?.Invoke();
                break;
            case NativeMethods.WM_CONTEXTMENU when _usesVersion4:
            case NativeMethods.WM_RBUTTONUP when !_usesVersion4:
                MenuRequested?.Invoke();
                break;
        }
    }

    public bool ContainsPoint(int x, int y)
    {
        if (!_added)
        {
            return false;
        }

        var identifier = new NativeMethods.NOTIFYICONIDENTIFIER
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONIDENTIFIER>(),
            hWnd = _hwnd,
            uID = _iconId,
        };
        return NativeMethods.Shell_NotifyIconGetRect(ref identifier, out var rect) == 0 &&
            x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    public void ShowBalloon(string title, string text)
    {
        if (!_added)
        {
            return;
        }

        _data.uFlags = NativeMethods.NIF_INFO;
        _data.szInfoTitle = title;
        _data.szInfo = text;
        _data.dwInfoFlags = NativeMethods.NIIF_INFO;
        _data.uTimeoutOrVersion = 5000;
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref _data);
    }

    public void Dispose()
    {
        if (_added)
        {
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref _data);
            _added = false;
        }
    }
}
