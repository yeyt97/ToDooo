using System.Runtime.InteropServices;

namespace ToDooo.Interop;

internal static class TaskbarTab
{
    // Windows normally parks taskbar-minimized windows at this position.
    private const int IconicParkingCoordinate = -32000;

    public static void RedirectIconicPosition(IntPtr hwnd, IntPtr lParam)
    {
        if (lParam == IntPtr.Zero || !NativeMethods.IsIconic(hwnd))
        {
            return;
        }

        var position = Marshal.PtrToStructure<NativeMethods.WINDOWPOS>(lParam);
        if ((position.flags & NativeMethods.SWP_NOMOVE) != 0)
        {
            return;
        }

        // Redirect the system's first iconic move, before the desktop caption can be painted.
        position.x = IconicParkingCoordinate;
        position.y = IconicParkingCoordinate;
        Marshal.StructureToPtr(position, lParam, false);
    }

    // Change the shell tab without hiding the HWND and losing foreground activation.
    public static void PromoteMinimizedWindow(IntPtr hwnd)
    {
        // Windows can minimize a tool window directly, leaving a legacy caption on the desktop.
        // Move only its iconic rectangle, without restoring it or changing activation/Z order.
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, IconicParkingCoordinate, IconicParkingCoordinate, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        SetPresence(hwnd, true);
    }

    public static void Remove(IntPtr hwnd) => SetPresence(hwnd, false);

    private static void SetPresence(IntPtr hwnd, bool present)
    {
        object? instance = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"));
            if (type is null)
            {
                return;
            }

            instance = Activator.CreateInstance(type);
            if (instance is ITaskbarList taskbar && taskbar.HrInit() >= 0)
            {
                _ = present ? taskbar.AddTab(hwnd) : taskbar.DeleteTab(hwnd);
            }
        }
        catch (COMException)
        {
            // IsShownInSwitchers has already been set to false; Explorer may be restarting.
        }
        finally
        {
            if (instance is not null)
            {
                Marshal.ReleaseComObject(instance);
            }
        }
    }

    [ComImport]
    [Guid("56FDF342-FD6D-11D0-958A-006097C9A090")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
    }
}
