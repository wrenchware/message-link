using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using MessageLink.App.Services;

// The window shell's pieces that run without WinUI: the minimize hook that sends Message Link to the tray, and the
// preferences file it is switched by.
internal static class ShellChecks
{
    public static Task RunAsync()
    {
        MinimizeHook();
        KeptOnTaskbar();
        DamagedPreferences();
        Preferences();
        return Task.CompletedTask;
    }

    // A preferences file that exists but cannot be read must not turn private reading off (it would send read receipts
    // for a restored conversation), and nothing may replace it before the user changes a setting. Each case reloads the
    // file as a launch does.
    private static void DamagedPreferences()
    {
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP Damaged preferences checks need MESSAGELINK_DATA_ROOT; they write the preferences file"); return; }
        var path = AppPaths.Combine("app-preferences.json");
        var copy = path + ".unreadable";
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        var recording = Diagnostics.Recording;
        var failures = 0;
        void Failed() => failures++;
        void Clean()
        {
            if (Directory.Exists(copy)) Directory.Delete(copy, true);
            foreach (var kept in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(copy) + "*")) File.Delete(kept);
        }
        bool AllPrivate() => AppPreferences.PrivateReading.Order().SequenceEqual(MessageLink.Presentation.Services.PrivateReading.All.Order());
        string Log() { AppLog.Flush(); using var file = new FileStream(AppLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var reader = new StreamReader(file); return reader.ReadToEnd(); }
        AppPreferences.SaveFailed += Failed;
        try
        {
            Clean();
            foreach (var damaged in new[] { "{ not json", "", "null", "[]", """{"KeepRunningInTray":"yes"}""", """{"PrivateReading":"messenger"}""" })
            {
                File.WriteAllText(path, damaged);
                AppPreferences.Reload();
                Check(AllPrivate() && !AppPreferences.LoadLinkPreviews && !AppPreferences.JumpListPhotos);
                // The rest keep their defaults, and diagnostics keep recording the failure.
                Check(AppPreferences.KeepRunningInTray && !AppPreferences.MinimizeToTray && AppPreferences.RecordDiagnostics);
                // What Message Link records by itself does not replace the file.
                AppPreferences.MarkTourShown();
                Check(File.ReadAllText(path) == damaged && !File.Exists(copy) && failures == 0);
            }
            Check(Log().Contains("preferences unreadable error=JsonException", StringComparison.Ordinal));
            Console.WriteLine("PASS An unreadable or malformed preferences file loads with private reading on for every service, previews off, and is left as it was");

            // The first change the user makes keeps the damaged file aside and then writes the whole choice, private
            // reading included.
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            AppPreferences.MinimizeToTray = true;
            var saved = JsonNode.Parse(File.ReadAllText(path))!;
            Check(File.ReadAllText(copy) == "{ not json" && saved["MinimizeToTray"]!.GetValue<bool>() && saved["PrivateReading"]!.AsArray().Count == 4 &&
                !saved["LoadLinkPreviews"]!.GetValue<bool>() && failures == 0);
            AppPreferences.Reload();
            Check(AllPrivate() && AppPreferences.MinimizeToTray && Log().Contains("preferences unreadable copy kept", StringComparison.Ordinal));
            // A second incident does not overwrite the first copy.
            File.WriteAllText(path, "{ again");
            AppPreferences.Reload();
            AppPreferences.MinimizeToTray = true;
            Check(File.ReadAllText(copy) == "{ not json" && Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(copy) + "*").Count(file => file.StartsWith(copy + ".", StringComparison.Ordinal)) == 1);
            Console.WriteLine("PASS The first change after a damaged file keeps a copy beside it, never over an earlier copy, and then saves");

            // A restore into a damaged file does not undo the fail-closed choices.
            Clean();
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            var (added, skipped) = AppPreferences.RestoreMissing(new JsonObject { ["PrivateReading"] = new JsonArray("messenger"), ["LoadLinkPreviews"] = true, ["MinimizeToTray"] = true });
            Check(added == 1 && skipped >= 1 && AllPrivate() && !AppPreferences.LoadLinkPreviews && AppPreferences.MinimizeToTray && File.ReadAllText(copy) == "{ not json");
            Console.WriteLine("PASS A restore into a damaged preferences file adds only what this PC never set and leaves the private choices");

            // A file that is locked for the whole launch counts as unreadable, not as defaults.
            Clean();
            File.WriteAllText(path, """{"PrivateReading":[]}""");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) AppPreferences.Reload();
            Check(AllPrivate());
            Console.WriteLine("PASS A preferences file that cannot be opened loads with private reading on");

            // A copy that cannot be kept stops the rewrite: the damaged file stays, and the failure is reported.
            Clean();
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            Directory.CreateDirectory(copy);
            failures = 0;
            AppPreferences.MinimizeToTray = true;
            Check(failures == 1 && File.ReadAllText(path) == "{ not json");
            Clean();

            // A healthy file is read and written as usual.
            File.WriteAllText(path, """{"PrivateReading":["messenger"],"MinimizeToTray":true}""");
            AppPreferences.Reload();
            failures = 0;
            Check(AppPreferences.PrivateReading.SequenceEqual([MessageLink.Presentation.Services.ReadService.Messenger]) && AppPreferences.LoadLinkPreviews && AppPreferences.JumpListPhotos);
            AppPreferences.MarkTourShown();
            Check(JsonNode.Parse(File.ReadAllText(path))!["TourShown"]!.GetValue<bool>() && !File.Exists(copy) && failures == 0);
            File.Delete(path);
            AppPreferences.Reload();
            Check(AppPreferences.PrivateReading.Count == 0 && AppPreferences.LoadLinkPreviews);
            Console.WriteLine("PASS A healthy or missing preferences file loads as before: private reading as chosen, otherwise off");

            // A file refused for a moment (another program replacing it) is read again, not taken for damage.
            File.WriteAllText(path, """{"MinimizeToTray":true,"UndoSendSeconds":5}""");
            var denials = 0;
            AppPreferences.ReadText = file => { if (++denials <= 5) throw new UnauthorizedAccessException("synthetic denial"); return File.ReadAllText(file); };
            AppPreferences.Reload();
            Check(denials == 6 && AppPreferences.PrivateReading.Count == 0 && AppPreferences.MinimizeToTray && AppPreferences.UndoSendSeconds == 5 && !AppPreferences.TakeUnreadableNotice());
            // Denied throughout, it is damage after all.
            AppPreferences.ReadText = _ => throw new UnauthorizedAccessException("synthetic denial");
            AppPreferences.Reload();
            Check(AllPrivate() && AppPreferences.TakeUnreadableNotice());
            AppPreferences.ReadText = File.ReadAllText;
            Console.WriteLine("PASS A preferences file refused for a moment is read again before it counts as damaged");

            // Whether the file is there cannot always be told (the folder denies the lookup, a filesystem error), and
            // File.Exists says false then: that is not "no file". The path below has nothing on disk, as File.Exists
            // would report for a file it cannot see; the read is what decides.
            Clean();
            File.Delete(path);
            var reads = 0;
            foreach (Exception unknown in new Exception[] { new UnauthorizedAccessException("synthetic denial"), new IOException("synthetic filesystem error"), new DirectoryNotFoundException("folder is there") })
            {
                reads = 0;
                AppPreferences.ReadText = _ => { reads++; throw unknown; };
                AppPreferences.Reload();
                Check(AllPrivate() && !AppPreferences.LoadLinkPreviews && !AppPreferences.JumpListPhotos && AppPreferences.TakeUnreadableNotice() && Log().Contains($"preferences unreadable error={unknown.GetType().Name}", StringComparison.Ordinal));
                Check(reads == (unknown is DirectoryNotFoundException ? 1 : 10));
            }
            // A read that confirms there is no file is the first run: the defaults, asked once, with no notice.
            reads = 0;
            AppPreferences.ReadText = _ => { reads++; throw new FileNotFoundException(); };
            AppPreferences.Reload();
            Check(reads == 1 && AppPreferences.PrivateReading.Count == 0 && AppPreferences.LoadLinkPreviews && !AppPreferences.TakeUnreadableNotice());
            AppPreferences.ReadText = File.ReadAllText;
            Console.WriteLine("PASS A preferences file whose existence cannot be told loads with private reading on, and only a confirmed absence loads the defaults");

            // The user is told once per run that the file could not be read, and not when it could.
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            Check(AppPreferences.TakeUnreadableNotice() && !AppPreferences.TakeUnreadableNotice());
            AppPreferences.MinimizeToTray = true;
            Check(!AppPreferences.TakeUnreadableNotice() && File.ReadAllText(copy) == "{ not json" && AllPrivate());
            Clean();
            Console.WriteLine("PASS A file that is still unreadable at the first change is replaced by the fail-closed set, and the notice comes once");

            // Read as damaged, then healthy by the first change: the change goes onto the file and nothing in it is
            // lost.
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            AppPreferences.MarkTourShown();
            File.WriteAllText(path, """{"PrivateReading":["messenger"],"LoadLinkPreviews":true,"MinimizeToTray":true,"UndoSendSeconds":10,"ShowShortcut":"off","TrayHintShown":true}""");
            failures = 0;
            // Off, since words are the default: a change that differs from it is what gets saved.
            AppPreferences.ReceiptsAsText = false;
            var merged = JsonNode.Parse(File.ReadAllText(path))!;
            Check(failures == 0 && !File.Exists(copy) && merged["ReceiptsAsText"]?.GetValue<bool>() == false && merged["MinimizeToTray"]!.GetValue<bool>() &&
                merged["UndoSendSeconds"]!.GetValue<int>() == 10 && merged["ShowShortcut"]!.GetValue<string>() == "off" && merged["LoadLinkPreviews"]!.GetValue<bool>() &&
                merged["PrivateReading"]!.AsArray().Count == 1 && merged["TrayHintShown"]!.GetValue<bool>() && merged["TourShown"] is null);
            Check(AppPreferences.PrivateReading.SequenceEqual([MessageLink.Presentation.Services.ReadService.Messenger]) && AppPreferences.UndoSendSeconds == 10 &&
                AppPreferences.LoadLinkPreviews && !AppPreferences.ReceiptsAsText && !AppPreferences.TakeUnreadableNotice());
            // It is healthy from here: the next change writes straight through.
            AppPreferences.JumpListPhotos = !AppPreferences.JumpListPhotos;
            Check(JsonNode.Parse(File.ReadAllText(path))!["UndoSendSeconds"]!.GetValue<int>() == 10 && !File.Exists(copy) && Log().Contains("preferences readable again", StringComparison.Ordinal));
            // A choice made while it read as damaged is the user's and wins over the file's.
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            File.WriteAllText(path, """{"PrivateReading":["messenger"],"MinimizeToTray":false}""");
            AppPreferences.PrivateReading = [MessageLink.Presentation.Services.ReadService.Instagram];
            merged = JsonNode.Parse(File.ReadAllText(path))!;
            Check(merged["PrivateReading"]!.AsArray().Select(word => word!.GetValue<string>()).SequenceEqual(["instagram"]) && !merged["MinimizeToTray"]!.GetValue<bool>() && !File.Exists(copy));
            Console.WriteLine("PASS A preferences file that reads fine by the first change takes the change on top of what it holds, losing no other choice");

            // A write that fails is logged by type, reported, and does not lose the choice for this run.
            File.WriteAllText(path, """{"MinimizeToTray":false}""");
            AppPreferences.Reload();
            failures = 0;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                AppPreferences.PrivateReading = [MessageLink.Presentation.Services.ReadService.Instagram];
                Check(failures == 1 && AppPreferences.PrivateReading.SequenceEqual([MessageLink.Presentation.Services.ReadService.Instagram]));
                // Any other choice the user makes is reported the same way.
                AppPreferences.ShowServiceBadges = !AppPreferences.ShowServiceBadges;
                Check(failures == 2);
            }
            Check(Log().Contains("preferences save failed error=IOException", StringComparison.Ordinal) && !File.ReadAllText(path).Contains("PrivateReading", StringComparison.Ordinal));
            AppPreferences.PrivateReading = [];
            Check(failures == 2 &&File.ReadAllText(path).Contains("PrivateReading", StringComparison.Ordinal));
            Console.WriteLine("PASS A preferences save that fails is logged by type and reported, and the choice still holds until Message Link closes");
        }
        finally
        {
            AppPreferences.SaveFailed -= Failed;
            AppPreferences.ReadText = File.ReadAllText;
            Clean();
            if (original is null) File.Delete(path); else File.WriteAllText(path, original);
            AppPreferences.Reload();
            Diagnostics.Recording = recording;
        }
    }

    // A message-only window stands in for the main one: it never reaches the desktop or the taskbar. A subclass of the
    // test's own sits beneath the hook and answers every minimize itself, so the check can see whether one got past the
    // hook without Windows ever minimizing anything.
    private static void MinimizeHook()
    {
        var window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        Check(window != 0);
        var passedThrough = 0;
        SubclassProc below = (handle, message, wParam, lParam, id, data) =>
        {
            if (message == SystemCommand) { passedThrough++; return 0; }
            return DefSubclassProc(handle, message, wParam, lParam);
        };
        try
        {
            Check(SetWindowSubclass(window, below, 99, 0));
            var calls = 0; var take = true;
            Check(WindowCommands.Install(window, () => { calls++; return take; }));
            Check(WindowCommands.Install(window, () => throw new InvalidOperationException("second install replaced the first")));

            SendMessage(window, SystemCommand, WindowCommands.Minimize, 0);
            Check(calls == 1 && passedThrough == 0);
            // The low four bits are Windows' own detail of how the command was given, and do not make it another
            // command.
            SendMessage(window, SystemCommand, WindowCommands.Minimize | 2, 0);
            Check(calls == 2 && passedThrough == 0);
            Console.WriteLine("PASS A minimize the tray takes is swallowed before Windows sees it, however it was given");

            take = false;
            SendMessage(window, SystemCommand, WindowCommands.Minimize, 0);
            Check(calls == 3 && passedThrough == 1);
            SendMessage(window, SystemCommand, Restore, 0);
            Check(calls == 3 && passedThrough == 2);
            Console.WriteLine("PASS A minimize the tray declines, and every other window command, reach Windows untouched");

            WindowCommands.Remove(window);
            take = true;
            SendMessage(window, SystemCommand, WindowCommands.Minimize, 0);
            Check(calls == 3 && passedThrough == 3);
            Console.WriteLine("PASS A removed minimize hook no longer sees the window's commands");
        }
        finally
        {
            WindowCommands.Remove(window);
            RemoveWindowSubclass(window, below, 99);
            DestroyWindow(window);
            GC.KeepAlive(below);
        }
    }

    // Which of the window's states leave a minimize to Windows, and which one app.log names when several apply. What
    // raises each state (the launch hold, the photo viewer, the dialog flags and the open-popup scan) needs WinUI and
    // is checked on the dev copy.
    private static void KeptOnTaskbar()
    {
        Check(WindowCommands.KeptOnTaskbar(false, false, false) is null);
        Check(WindowCommands.KeptOnTaskbar(true, false, false) == "launch");
        Check(WindowCommands.KeptOnTaskbar(false, true, false) == "photo");
        Check(WindowCommands.KeptOnTaskbar(false, false, true) == "dialog");
        Check(WindowCommands.KeptOnTaskbar(true, true, true) == "launch" && WindowCommands.KeptOnTaskbar(false, true, true) == "photo");
        Console.WriteLine("PASS A minimize goes to the tray only with no launch hold, photo viewer or dialog up, and names the first that is");
    }

    private static void Preferences()
    {
        // The preferences file lives in the data root. Without an isolated one that is the installed app's own file.
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP App preferences checks need MESSAGELINK_DATA_ROOT; they write the preferences file"); return; }
        var path = AppPaths.Combine("app-preferences.json");
        var recording = Diagnostics.Recording;
        try
        {
            Check(!AppPreferences.MinimizeToTray);
            Console.WriteLine("PASS Minimize to the tray is off until chosen");

            // A backup made on a PC that chose it carries the choice, with no code of its own, to one that never did.
            var (added, _) = AppPreferences.RestoreMissing(new JsonObject { ["MinimizeToTray"] = true });
            Check(added == 1 && AppPreferences.MinimizeToTray && JsonNode.Parse(File.ReadAllText(path))!["MinimizeToTray"]!.GetValue<bool>());
            Check(AppPreferences.RestoreMissing(new JsonObject { ["MinimizeToTray"] = false }) == (0, 1) && AppPreferences.MinimizeToTray);
            Console.WriteLine("PASS Minimize to the tray is restored from a backup only where this PC never set it");

            // A save is a new file renamed over the old one, never the old one truncated and rewritten, so a crash part
            // way leaves the earlier version whole. NTFS gives the renamed file its own identity; an in-place write
            // keeps it.
            var before = FileIdentity(path);
            AppPreferences.MinimizeToTray = false;
            Check(FileIdentity(path) != before && !JsonNode.Parse(File.ReadAllText(path))!["MinimizeToTray"]!.GetValue<bool>());
            Check(Temporaries(path) == 0);
            Console.WriteLine("PASS Saving preferences replaces the file whole and leaves no temporary file behind");

            // While something reads the file, as a backup does, the save fails. The file is left as it was, and so is
            // the directory: the temporary copy goes too.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                AppPreferences.MinimizeToTray = true;
            Check(!JsonNode.Parse(File.ReadAllText(path))!["MinimizeToTray"]!.GetValue<bool>() && Temporaries(path) == 0);
            Console.WriteLine("PASS A preferences save refused by a reader leaves the file whole and no temporary file");
        }
        finally { Diagnostics.Recording = recording; }
    }

    private static void Check(bool value) { if (!value) throw new Exception("Shell assertion failed"); }
    private static int Temporaries(string path) => Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp").Length;

    private static (uint Volume, uint High, uint Low) FileIdentity(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Check(GetFileInformationByHandle(file.SafeFileHandle, out var info));
        return (info.Volume, info.IndexHigh, info.IndexLow);
    }

    // BY_HANDLE_FILE_INFORMATION: its FILETIMEs are pairs of DWORDs, so nothing is aligned past four bytes.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes; public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInformation information);

    private const uint SystemCommand = 0x0112;
    private const int Restore = 0xF120;
    private static readonly nint MessageOnly = -3;
    private delegate nint SubclassProc(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint handle, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint handle, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint handle, uint message, nint wParam, nint lParam);
}
