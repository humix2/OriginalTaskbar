namespace OriginalTaskbar;

// Raises an event when a top-level window anywhere on the desktop is shown, hidden, destroyed,
// renamed, (un)minimized, (un)cloaked or brought to the foreground. Lets the running-apps list
// and the fullscreen check react to real changes instead of re-polling every few hundred ms,
// which kept the CPU from ever reaching its deeper idle states.
//
// Hooks are WINEVENT_OUTOFCONTEXT, so callbacks are delivered on the thread that installed them
// (the UI thread) through its message loop - no marshalling needed by subscribers.
internal sealed class WindowEventWatcher : IDisposable
{
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    public const uint EVENT_OBJECT_DESTROY = 0x8001;
    public const uint EVENT_OBJECT_SHOW = 0x8002;
    public const uint EVENT_OBJECT_HIDE = 0x8003;
    public const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    public const uint EVENT_OBJECT_CLOAKED = 0x8017;
    public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;

    private static readonly (uint Min, uint Max)[] Ranges =
    {
        (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND),
        (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
        (EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE),
        (EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE),
        (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED),
    };

    // Kept alive for the lifetime of the hooks so the GC can't collect it under the callback.
    private readonly NativeMethods.WinEventDelegate _proc;
    private readonly List<IntPtr> _hooks = new();

    /// <summary>(eventType, hwnd) for window-level events only (child objects are filtered out).</summary>
    public event Action<uint, IntPtr>? WindowChanged;

    public WindowEventWatcher()
    {
        _proc = OnWinEvent;
        foreach (var (min, max) in Ranges)
        {
            var hook = NativeMethods.SetWinEventHook(min, max, IntPtr.Zero, _proc, 0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (hook != IntPtr.Zero) _hooks.Add(hook);
        }
        Log.Write($"WindowEventWatcher installed {_hooks.Count}/{Ranges.Length} hooks.");
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint dwEventThread, uint dwmsEventTime)
    {
        // Every caret blink, button repaint, etc. also produces object events - only whole
        // windows matter here.
        if (hwnd == IntPtr.Zero || idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF)
            return;

        // A destroyed window can no longer be checked for being top-level; let subscribers decide.
        if (eventType != EVENT_OBJECT_DESTROY && NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd)
            return;

        WindowChanged?.Invoke(eventType, hwnd);
    }

    public void Dispose()
    {
        foreach (var hook in _hooks) NativeMethods.UnhookWinEvent(hook);
        _hooks.Clear();
    }
}
