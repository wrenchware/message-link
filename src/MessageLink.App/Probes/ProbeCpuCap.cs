using System.Runtime.InteropServices;

namespace MessageLink.App;

// Holds the probe's own process to part of one processor core with a job object's CPU rate cap, which stands in for a
// slower PC (Run-Probes.ps1 -CpuShare). Only the processor is slowed: the GPU and the composition thread's frame rate
// are not. MESSAGELINK_PROBE_CPU_SHARE is the share of one core in percent.
internal static class ProbeCpuCap
{
    public static string? Apply()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_CPU_SHARE"), out var share) || share is < 1 or > 100) return null;
        // The rate is cycles per 10,000 of the whole machine's, every core counted.
        var rate = (uint)Math.Max(1, share * 100 / Environment.ProcessorCount);
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return $"CPU cap failed: CreateJobObject error {Marshal.GetLastWin32Error()}";
        var limit = new CpuRateControl { ControlFlags = Enable | HardCap, CpuRate = rate };
        if (!SetInformationJobObject(job, CpuRateControlInformation, ref limit, (uint)Marshal.SizeOf<CpuRateControl>()))
            return $"CPU cap failed: SetInformationJobObject error {Marshal.GetLastWin32Error()}";
        if (!AssignProcessToJobObject(job, System.Diagnostics.Process.GetCurrentProcess().Handle))
            return $"CPU cap failed: AssignProcessToJobObject error {Marshal.GetLastWin32Error()}";
        // The job lives as long as the process: its handle is never closed.
        return $"CPU capped at {share}% of one core ({rate} of 10,000 cycles across {Environment.ProcessorCount} processors)";
    }

    private const int CpuRateControlInformation = 15;
    private const uint Enable = 0x1, HardCap = 0x4;
    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRateControl { public uint ControlFlags; public uint CpuRate; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref CpuRateControl info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
