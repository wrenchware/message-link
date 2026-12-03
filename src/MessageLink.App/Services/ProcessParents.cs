using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

/// <summary>
/// Which processes were started by <c>MessageLinkServer.exe</c>. A helper of this install folder started after this launch is not necessarily this run's: a server
/// beside the application (for this data folder, or for a development copy's under another instance key) runs helpers from the same folder, and ending those
/// would cut off accounts nobody here asked to stop (<c>Program.StartAgain</c>). The parent is read from a process snapshot, which names it as it was at creation.
/// </summary>
internal static class ProcessParents
{
    private const uint SnapshotProcess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>Every running process as (id, parent id, executable file name). Empty when the snapshot cannot be taken.</summary>
    public static IReadOnlyList<(int Id, int Parent, string Exe)> Snapshot()
    {
        var all = new List<(int, int, string)>();
        var handle = CreateToolhelp32Snapshot(SnapshotProcess, 0);
        if (handle == InvalidHandle || handle == IntPtr.Zero) return all;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32First(handle, ref entry); more; more = Process32Next(handle, ref entry))
                all.Add(((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile ?? ""));
        }
        finally { CloseHandle(handle); }
        return all;
    }

    /// <summary>
    /// The ids among <paramref name="children"/> whose parent is a running <paramref name="parentExe"/>. A parent id can name another process by now (ids are
    /// reused), so a parent that started after its child is not one: the child cannot have been made by it.
    /// </summary>
    public static HashSet<int> ChildrenOf(string parentExe, IEnumerable<(int Id, DateTime Started)> children, IReadOnlyList<(int Id, int Parent, string Exe)>? snapshot = null,
        Func<int, DateTime?>? startOf = null)
    {
        snapshot ??= Snapshot();
        startOf ??= Started;
        var parents = new Dictionary<int, (int Id, int Parent, string Exe)>();
        foreach (var entry in snapshot) parents[entry.Id] = entry;
        var found = new HashSet<int>();
        foreach (var (id, started) in children)
        {
            if (!parents.TryGetValue(id, out var child) || !parents.TryGetValue(child.Parent, out var parent)) continue;
            if (!string.Equals(parent.Exe, parentExe, StringComparison.OrdinalIgnoreCase)) continue;
            if (startOf(parent.Id) is { } parentStarted && parentStarted > started) continue;
            found.Add(id);
        }
        return found;
    }

    private static DateTime? Started(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.StartTime;
        }
        catch (Exception) { return null; }
    }
}
