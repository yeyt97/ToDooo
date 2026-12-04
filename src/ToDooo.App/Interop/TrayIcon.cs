using System.Runtime.InteropServices;
using System.IO;

namespace ToDooo.Interop;

public sealed class TrayIcon : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly uint _iconId;
    private readonly uint _callbackMessage;
    private readonly string _tooltip;
    private readonly string? _iconFile;
    private NativeMethods.NOTIFYICONDATAW _data;
    private bool _added;
    private bool _usesVersion4;

    public TrayIcon(IntPtr hwnd, uint iconId = 1, uint callbackMessage = NativeMethods.WM_TRAY,
        string tooltip = "ToDooo · 待办", string? iconFile = null)
    {
        _hwnd = hwnd;
        _iconId = iconId;
        _callbackMessage = callbackMessage;
        _tooltip = tooltip;
        _iconFile = iconFile;
    }

    public event Action? ShowRequested;

    public event Action? MenuRequested;

    public void Add()
    {
        if (_added)
        {
            return;
        }

        const uint imageIcon = 1, loadFromFile = 0x10;
        var icon = _iconFile is null ? IntPtr.Zero : NativeMethods.LoadImageW(
            IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", _iconFile), imageIcon, 0, 0, loadFromFile);
        if (icon == IntPtr.Zero)
        {
            icon = NativeMethods.ExtractIconW(IntPtr.Zero, Environment.ProcessPath ?? string.Empty, 0);
        }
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
