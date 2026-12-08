using System.Runtime.InteropServices;

namespace MessageLink.Presentation.Services;

// Explorer's Send to → Message Link: a shortcut in the user's SendTo folder, written at each start of the installed
// package when it is missing or stale (App), off the interface thread. It runs the package's execution alias with --share
// before the chosen paths (ShareRequest), so a Store update never breaks it; its icon is the program's own, whose folder
// changes with each update, so the first start after one writes it again. A packaged app's new files in most of AppData
// go to the package's private copy, but SendTo is not among those folders: a shortcut written there from inside the
// package is the one Explorer reads (seen on package 0.1.523, Windows 11 26300). Windows removes nothing of it when the
// package is uninstalled. A development copy (MESSAGELINK_DATA_ROOT) never touches it.
//
// Here rather than in the app so the harness writes and reads real shortcuts in a scratch folder (SharedFileChecks).
public static class SendToShortcut
{
    public const string FileName = "Message Link.lnk";

    public sealed record Wanted(string Target, string Arguments, string Icon);
    public enum Outcome { Created, Refreshed, Current, Skipped, Failed }

    // The package's execution alias (WindowsStoreUpdates.AliasPath) with --share, and the icon of the program in installFolder.
    public static Wanted For(string alias, string installFolder) => new(alias, ShareRequest.Argument, Path.Combine(installFolder, "MessageLink.exe"));

    // sendToFolder is the user's (Environment.SpecialFolder.SendTo), which is never created here.
    public static Outcome Ensure(string sendToFolder, Wanted wanted, bool developmentCopy)
    {
        if (developmentCopy || !OperatingSystem.IsWindows() || !Directory.Exists(sendToFolder)) return Outcome.Skipped;
        var path = Path.Combine(sendToFolder, FileName);
        try
        {
            var had = File.Exists(path);
            if (had && Read(path) is { } existing && Same(existing, wanted)) return Outcome.Current;
            Write(path, wanted);
            return had ? Outcome.Refreshed : Outcome.Created;
        }
        catch (Exception) { return Outcome.Failed; }
    }

    // What a shortcut runs, or null when it can't be read.
    public static Wanted? Read(string path)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(path, 0);
            return new(Text((buffer, size) => link.GetPath(buffer, size, IntPtr.Zero, 0x4 /* SLGP_RAWPATH */)),
                Text((buffer, size) => link.GetArguments(buffer, size)),
                Text((buffer, size) => link.GetIconLocation(buffer, size, out _)));
        }
        catch (Exception) { return null; }
    }

    private static void Write(string path, Wanted wanted)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(wanted.Target);
        link.SetArguments(wanted.Arguments);
        link.SetIconLocation(wanted.Icon, 0);
        ((IPersistFile)link).Save(path, true);
    }

    private static bool Same(Wanted a, Wanted b) =>
        string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase) && a.Arguments == b.Arguments &&
        string.Equals(a.Icon, b.Icon, StringComparison.OrdinalIgnoreCase);

    private static string Text(Action<IntPtr, int> get)
    {
        const int Size = 1024;
        var buffer = Marshal.AllocCoTaskMem(Size * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            get(buffer, Size);
            return Marshal.PtrToStringUni(buffer) ?? "";
        }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr file, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription(IntPtr name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(IntPtr directory, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments(IntPtr arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation(IntPtr iconPath, int size, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
    }
}
