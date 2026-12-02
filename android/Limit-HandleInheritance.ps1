# Build.ps1 and Test-Protocol.ps1 run this first. Gradle's daemon, and the Kotlin compile daemon it starts, stay up after a build
# so the next one is quick. Gradle keeps its own standard handles from passing to the daemon, but Windows PowerShell holds a
# second, inheritable copy of its output handle, which would pass through gradle.bat and Gradle's client to both daemons: a
# caller reading the script's output redirected or piped would then wait for end of file until they left, 30 idle minutes
# later. From here on, no pipe or file handle of this process passes to a child except the standard ones.
if (-not ('MessageLinkAndroid.HandleInheritance' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace MessageLinkAndroid {
    public static class HandleInheritance {
        [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr buffer, int length, out int returned);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
        [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        const int ProcessHandleInformation = 51;
        const uint StatusInfoLengthMismatch = 0xC0000004;
        const uint ObjInherit = 2, HandleFlagInherit = 1, FileTypeDisk = 1, FileTypePipe = 3;

        // Returns how many handles stopped being inheritable.
        public static int Limit() {
            IntPtr self = GetCurrentProcess();
            IntPtr[] standard = { GetStdHandle(-10), GetStdHandle(-11), GetStdHandle(-12) };
            int size = 1 << 16, returned;
            IntPtr buffer;
            for (;;) {
                buffer = Marshal.AllocHGlobal(size);
                int status = NtQueryInformationProcess(self, ProcessHandleInformation, buffer, size, out returned);
                if (status == 0) break;
                Marshal.FreeHGlobal(buffer);
                if ((uint)status != StatusInfoLengthMismatch || size >= (1 << 26)) throw new InvalidOperationException("Handle query failed: 0x" + status.ToString("X8"));
                size = Math.Max(size * 2, returned);
            }
            int changed = 0;
            try {
                // PROCESS_HANDLE_SNAPSHOT_INFORMATION: a count, a reserved word, then entries of
                // { HANDLE value; ULONG_PTR handleCount, pointerCount; ACCESS_MASK access; ULONG typeIndex, attributes, reserved; }.
                long count = Marshal.ReadIntPtr(buffer).ToInt64();
                int entrySize = 3 * IntPtr.Size + 16;
                for (long i = 0; i < count; i++) {
                    IntPtr entry = buffer + 2 * IntPtr.Size + (int)(i * entrySize);
                    IntPtr handle = Marshal.ReadIntPtr(entry);
                    uint attributes = (uint)Marshal.ReadInt32(entry + 3 * IntPtr.Size + 8);
                    if ((attributes & ObjInherit) == 0 || Array.IndexOf(standard, handle) >= 0) continue;
                    uint type = GetFileType(handle);
                    if ((type == FileTypePipe || type == FileTypeDisk) && SetHandleInformation(handle, HandleFlagInherit, 0)) changed++;
                }
            } finally { Marshal.FreeHGlobal(buffer); }
            return changed;
        }
    }
}
'@
}
[void][MessageLinkAndroid.HandleInheritance]::Limit()
