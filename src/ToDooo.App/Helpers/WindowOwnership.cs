using Microsoft.UI;
using Microsoft.UI.Windowing;
using ToDooo.Interop;

namespace ToDooo.Helpers;

/// <summary>
/// 让弹窗成为某个窗口的「拥有窗口」。Windows 里被拥有的窗口始终浮在拥有者之上，
/// 这样从日历拖放弹出的编辑框就不会被日历窗重新激活后盖住。
/// </summary>
internal static class WindowOwnership
{
    /// <summary>把 child 的拥有者设成 owner。owner 为空时保持系统默认（无拥有者）。</summary>
    public static void Attach(IntPtr child, AppWindow? owner)
    {
        if (child == IntPtr.Zero || owner is null)
        {
            return;
        }

        var ownerHwnd = Win32Interop.GetWindowFromWindowId(owner.Id);
        if (ownerHwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowLongPtr(child, NativeMethods.GWLP_HWNDPARENT, ownerHwnd);
        }
    }
}
