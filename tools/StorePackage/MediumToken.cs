// Starts a program in this logon session with the token UAC gives a standard user: the administrators group made
// deny-only and integrity lowered to medium (Inside-Sandbox.ps1, run 3). Windows Sandbox runs elevated with UAC off, and
// neither runas /trustlevel nor Start-Process can start a non-elevated process there.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

public static class MediumToken
{
    const uint TokenAll = 0xF01FF;
    const uint LuaToken = 0x4, DisableMaxPrivilege = 0x1;
    const int TokenIntegrityLevel = 25;

    [StructLayout(LayoutKind.Sequential)] struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] struct MandatoryLabel { public SidAndAttributes Label; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo { public int cb; public string lpReserved, lpDesktop, lpTitle; public int x, y, w, h, xc, yc, fill, flags; public short show, reserved2; public IntPtr reserved3, stdin, stdout, stderr; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInformation { public IntPtr hProcess, hThread; public int pid, tid; }

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool CreateRestrictedToken(IntPtr token, uint flags, uint disableCount, IntPtr disable, uint deleteCount, IntPtr delete, uint restrictCount, IntPtr restrict, out IntPtr result);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ConvertStringSidToSid(string sid, out IntPtr result);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int infoClass, ref MandatoryLabel info, int length);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string application, string commandLine, uint creationFlags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("advapi32.dll")] static extern uint GetLengthSid(IntPtr sid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    // A running process's integrity level: 8192 medium, 12288 high, -1 when it cannot be read.
    public static int IntegrityOf(int processId)
    {
        try
        {
            using (var process = Process.GetProcessById(processId))
            {
                IntPtr token;
                if (!OpenProcessToken(process.Handle, 0x8, out token)) return -1;
                var buffer = Marshal.AllocHGlobal(256);
                try
                {
                    int returned;
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, 256, out returned)) return -1;
                    var sid = Marshal.ReadIntPtr(buffer);
                    var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                }
                finally { Marshal.FreeHGlobal(buffer); CloseHandle(token); }
            }
        }
        catch (Exception) { return -1; }
    }

    public static int Start(string commandLine, string directory)
    {
        IntPtr own, restricted, medium;
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TokenAll, out own)) throw new Win32Exception();
        if (!CreateRestrictedToken(own, LuaToken | DisableMaxPrivilege, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, out restricted)) throw new Win32Exception();
        if (!ConvertStringSidToSid("S-1-16-8192", out medium)) throw new Win32Exception();
        var label = new MandatoryLabel { Label = new SidAndAttributes { Sid = medium, Attributes = 0x20 } };
        if (!SetTokenInformation(restricted, TokenIntegrityLevel, ref label, Marshal.SizeOf(label) + (int)GetLengthSid(medium))) throw new Win32Exception();
        var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)), lpDesktop = "winsta0\\default" };
        ProcessInformation info;
        if (!CreateProcessWithTokenW(restricted, 0, null, commandLine, 0, IntPtr.Zero, directory, ref startup, out info)) throw new Win32Exception();
        CloseHandle(info.hThread); CloseHandle(info.hProcess); CloseHandle(restricted); CloseHandle(own);
        return info.pid;
    }
}
