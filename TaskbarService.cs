using System.Diagnostics;
using System.Text;

namespace OriginalTaskbar;

// Controls visibility of the standard Windows taskbar (primary + one per additional monitor).
internal static class TaskbarService
{
    // Finding the taskbar windows means enumerating every process (for explorer's PIDs) and every
    // top-level window, which is far too expensive to repeat on each enforce tick. The handles
    // stay valid until Explorer restarts or a monitor is added, so cache them and re-enumerate
    // only when a cached handle stops being a live taskbar window.
    private static List<IntPtr> _cached = new();

    private static List<IntPtr> GetTaskbarWindows()
    {
        if (_cached.Count > 0 && _cached.All(IsTaskbarWindow)) return _cached;
        _cached = FindTaskbarWindows();
        return _cached;
    }

    // Forces a fresh enumeration next time (e.g. after a display change adds a secondary taskbar).
    public static void Invalidate() => _cached = new();

    private static bool IsTaskbarWindow(IntPtr hWnd)
    {
        if (!NativeMethods.IsWindow(hWnd)) return false;
        var sb = new StringBuilder(64);
        NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    private static List<IntPtr> FindTaskbarWindows()
    {
        var handles = new List<IntPtr>();

        // Match by class name alone (Shell_TrayWnd / Shell_SecondaryTrayWnd) is spoofable: any
        // same-user process can create a window with that class name. Only act on windows that
        // are actually owned by a running explorer.exe process.
        var explorerPids = GetExplorerProcessIds();
        if (explorerPids.Count == 0) return handles;

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            var sb = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
            var className = sb.ToString();
            if (className is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
            if (explorerPids.Contains(pid)) handles.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        return handles;
    }

    private static HashSet<uint> GetExplorerProcessIds()
    {
        var pids = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName("explorer"))
        {
            using (process) pids.Add((uint)process.Id);
        }
        return pids;
    }

    public static void HideAll()
    {
        foreach (var hWnd in GetTaskbarWindows())
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
    }

    // Cheap periodic check: only touches a taskbar that is actually visible again.
    public static void EnsureHidden()
    {
        foreach (var hWnd in GetTaskbarWindows())
        {
            if (NativeMethods.IsWindowVisible(hWnd))
                NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
        }
    }

    public static void ShowAll()
    {
        // A monitor added since the last enumeration has a taskbar that TaskbarWatcher hid but the
        // cache doesn't know about; without a fresh lookup it would stay hidden after we exit.
        Invalidate();
        foreach (var hWnd in GetTaskbarWindows())
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_SHOW);
    }
}
