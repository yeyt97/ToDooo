using System.Runtime.InteropServices;

namespace ToDooo.Interop;

internal static class TaskbarTab
{
    // Removing the shell tab directly avoids hiding the HWND and losing foreground activation.
    public static void Remove(IntPtr hwnd)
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
                _ = taskbar.DeleteTab(hwnd);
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
