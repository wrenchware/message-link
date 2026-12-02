using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

// The conditions the app is running under, for the responsiveness log. Typing that is smooth for a while and then is
// not, in every conversation alike, with the interface thread neither allocating nor collecting, is as likely to be
// the machine's decision as the app's: Windows can put a process on efficiency cores, and a display can drop its
// refresh rate. Neither is visible from inside the app's own work, so neither could be ruled in or out.
internal static class MachineState
{
    // Windows may throttle a process to efficiency cores and lower clocks (EcoQoS). It is applied per process and can
    // be turned on and off while the app runs, which is exactly the shape of a fault that comes and goes.
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version, ControlMask, StateMask;
    }
    private const int ProcessPowerThrottling = 4;
    private const uint ThrottlingExecutionSpeed = 0x1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState information, int size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // "eco" when Windows has asked this process to run slowly, "fast" when it has asked for the opposite, "auto" when
    // it has said nothing, and "?" when the call is unavailable.
    public static string PowerThrottling()
    {
        try
        {
            var state = new PowerThrottlingState { Version = 1 };
            if (!GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>()))
                return "?";
            if ((state.ControlMask & ThrottlingExecutionSpeed) == 0) return "auto";
            return (state.StateMask & ThrottlingExecutionSpeed) != 0 ? "eco" : "fast";
        }
        catch (Exception) { return "?"; }
    }
}
