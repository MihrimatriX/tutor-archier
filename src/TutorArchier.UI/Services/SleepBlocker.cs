using System.Runtime.InteropServices;

namespace TutorArchier.UI.Services;

/// <summary>
/// Keeps the PC (not the screen) awake while a job runs. Windows ties the request to the calling thread, so it has to
/// be set and cleared on the UI thread; it ends with the process on its own.
/// </summary>
public static class SleepBlocker
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;

    private static bool _active;

    public static void Set(bool active)
    {
        if (active == _active)
            return;
        _active = active;
        _ = SetThreadExecutionState(active ? Continuous | SystemRequired : Continuous);
    }

#pragma warning disable SYSLIB1054 // DllImport keeps this file free of unsafe code / source-generated marshalling.
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
#pragma warning restore SYSLIB1054
}
