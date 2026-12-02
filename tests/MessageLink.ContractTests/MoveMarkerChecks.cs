using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// The marker: <root>\Server\moved.json says which server this data root uses, its own or one elsewhere, or that an
// earlier version's move was left unfinished. Everything runs on scratch folders.
internal static class MoveMarkerChecks
{
    public static async Task RunAsync()
    {
        Absent();
        RoundTrip();
        Unreadable();
        MovedToNeedsTheServer();
        Atomic();
        Refusals();
        NeverInABackup();
        await RetryAsync();
        DeniedIsNotAbsent();
    }

    // File.Exists answers false for a file it is not allowed to look at, so a marker out of reach would read as no
    // marker, and the root would run as if it had never moved. Only a confirmed absence is local. The denial is
    // made with an access rule where Windows lets one hold (it is skipped where it does not bite).
    private static void DeniedIsNotAbsent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = new Root();
        MoveMarker.Write(root.Path, new(MoveState.Moved, "id", Server, At: 1));
        var folder = new DirectoryInfo(System.IO.Path.GetDirectoryName(root.File)!);
        var file = new FileInfo(root.File);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var denyFolder = new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.ListDirectory | System.Security.AccessControl.FileSystemRights.ReadAttributes
            | System.Security.AccessControl.FileSystemRights.Traverse, System.Security.AccessControl.AccessControlType.Deny);
        var denyFile = new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes
            | System.Security.AccessControl.FileSystemRights.ReadExtendedAttributes, System.Security.AccessControl.AccessControlType.Deny);
        MoveMark read;
        bool exists;
        try
        {
            var fileAcl = file.GetAccessControl(); fileAcl.AddAccessRule(denyFile); file.SetAccessControl(fileAcl);
            var folderAcl = folder.GetAccessControl(); folderAcl.AddAccessRule(denyFolder); folder.SetAccessControl(folderAcl);
            exists = File.Exists(root.File);
            read = MoveMarker.Read(root.Path, attempts: 2);
        }
        finally
        {
            try { var folderAcl = folder.GetAccessControl(); folderAcl.RemoveAccessRule(denyFolder); folder.SetAccessControl(folderAcl); } catch (Exception) { }
            try { var fileAcl = file.GetAccessControl(); fileAcl.RemoveAccessRule(denyFile); file.SetAccessControl(fileAcl); } catch (Exception) { }
        }
        if (exists) { Console.WriteLine("SKIP A marker the file system will not show is not read as absent (the access rule did not hide it from File.Exists here)"); return; }
        Check(read.State == MoveState.Unreadable, "a marker out of reach read as " + read.State);
        Check(MoveMarker.Read(root.Path).State == MoveState.Moved, "the marker was not read once it could be");
        Console.WriteLine("PASS A marker the file system will not let the app look at is unreadable, never absent: only a confirmed absence is local");
    }

    // A file locked for a moment (a scanner, a backup) is read again before it counts as unreadable; one that stays
    // locked, or is damaged, is unreadable.
    private static async Task RetryAsync()
    {
        using var root = new Root();
        MoveMarker.Write(root.Path, new(MoveState.Moved, "id", Server, At: 1));
        FileStream hold = new(root.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(400); hold.Dispose(); });
        var read = MoveMarker.Read(root.Path);
        await release;
        Check(read is { State: MoveState.Moved, At: 1 }, "a marker locked for a moment read as " + read.State);
        using (new FileStream(root.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(MoveMarker.Read(root.Path, attempts: 3).State == MoveState.Unreadable, "a marker that stays locked read as readable");
        Console.WriteLine("PASS A marker locked for a moment is read again before it counts as unreadable, and one that stays locked is unreadable");
    }

    private const string Server = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Other = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MoveMarkerChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Root : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-marker-" + Guid.NewGuid().ToString("N"));
        public Root() => Directory.CreateDirectory(Path);
        public string File => MoveMarker.PathFor(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    // No file is local, and asking makes none (the in-process app only ever reads).
    private static void Absent()
    {
        using var root = new Root();
        Check(MoveMarker.Read(root.Path) == MoveMark.Absent && MoveMarker.Read(root.Path).State == MoveState.Local);
        Check(!MoveMarker.MovedTo(root.Path, Server) && !Directory.Exists(System.IO.Path.Combine(root.Path, "Server")), "reading made a folder or a marker");
        Console.WriteLine("PASS A data root with no marker is local, and reading a marker that is not there writes nothing");
    }

    private static void RoundTrip()
    {
        using var root = new Root();
        Check(MoveMarker.PathFor(root.Path) == System.IO.Path.Combine(root.Path, "Server", "moved.json"), "the marker has another name or place");
        MoveMarker.Write(root.Path, new(MoveState.Moving, "id-1", Server, At: 1000));
        var moving = MoveMarker.Read(root.Path);
        Check(moving is { State: MoveState.Moving, Id: "id-1", Server: Server, At: 1000 });
        MoveMarker.Write(root.Path, new(MoveState.Moved, "id-1", Server, At: 2000));
        var moved = MoveMarker.Read(root.Path);
        Check(moved is { State: MoveState.Moved, Id: "id-1", Server: Server, At: 2000 }, "a confirmed record did not read back");
        // One file, nothing left beside it.
        Check(Directory.GetFiles(System.IO.Path.GetDirectoryName(root.File)!).Select(System.IO.Path.GetFileName).SequenceEqual(["moved.json"]), "a temporary file was left behind");
        // Plain JSON a person could read, holding no secret: a fingerprint, an id and numbers.
        var text = File.ReadAllText(root.File);
        Check(text.StartsWith('{') && !text.Contains("google-direct", StringComparison.Ordinal) && !text.Contains("local:", StringComparison.Ordinal));
        // A record an earlier version wrote, with its move's epoch, rev and key beside, still reads.
        File.WriteAllText(root.File, """{"Version":1,"State":"moved","Id":"id-2","Server":"local","Epoch":"e","Rev":5,"At":3000,"Key":"k"}""");
        Check(MoveMarker.Read(root.Path) is { State: MoveState.Moved, Id: "id-2", Server: MoveMarker.LocalServer, At: 3000 } && MoveMarker.ServerMayOpen(root.Path), "an earlier version's record did not read");
        Console.WriteLine("PASS The marker is Server\\moved.json: moving and moved read back with their id, server and time, leave no temporary file and hold no key, and an earlier version's record still reads");
    }

    // A file that is there and cannot be told is neither local nor moved: a damaged marker must never let the real data
    // be used as if it had never moved, or as if it had.
    private static void Unreadable()
    {
        using var root = new Root();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(root.File)!);
        foreach (var bad in new[]
        {
            "", "not json", "{}", "[]", "null",
            """{"Version":2,"State":"moved","Id":"a","Server":"b","Rev":1,"At":1}""",
            """{"Version":1,"State":"elsewhere","Id":"a","Server":"b","Rev":1,"At":1}""",
            """{"Version":1,"State":"moved","Server":"b","Rev":1,"At":1}""",
            """{"Version":1,"State":"moved","Id":"a","Rev":1,"At":1}""",
            """{"Version":1,"State":"moved","Id":"","Server":"b"}""",
            new string(' ', 5000),
        })
        {
            File.WriteAllText(root.File, bad);
            Check(MoveMarker.Read(root.Path).State == MoveState.Unreadable && !MoveMarker.MovedTo(root.Path, Server), "a damaged marker read as " + MoveMarker.Read(root.Path).State);
        }
        // Held open by another process: unreadable for now, not local.
        File.WriteAllText(root.File, """{"Version":1,"State":"moved","Id":"a","Server":"b","Rev":1,"At":1}""");
        using (new FileStream(root.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(MoveMarker.Read(root.Path).State == MoveState.Unreadable, "a locked marker read as local");
        Check(MoveMarker.Read(root.Path).State == MoveState.Moved);
        // A folder where the file should be.
        File.Delete(root.File);
        Directory.CreateDirectory(root.File);
        Check(MoveMarker.Read(root.Path).State == MoveState.Unreadable);
        Console.WriteLine("PASS A marker that is damaged, from another format, incomplete, too large or locked is unreadable, which is neither local nor moved");
    }

    // The narrow lift of the real-data refusal asks exactly this: moved, and to the very server the settings name.
    private static void MovedToNeedsTheServer()
    {
        using var root = new Root();
        Check(!MoveMarker.MovedTo(root.Path, Server));
        MoveMarker.Write(root.Path, new(MoveState.Moving, "id", Server));
        Check(!MoveMarker.MovedTo(root.Path, Server), "a move still in progress counted as moved");
        MoveMarker.Write(root.Path, new(MoveState.Moved, "id", Server, At: 1));
        Check(MoveMarker.MovedTo(root.Path, Server) && MoveMarker.MovedTo(root.Path, Server.ToUpperInvariant()));
        Check(!MoveMarker.MovedTo(root.Path, Other) && !MoveMarker.MovedTo(root.Path, null) && !MoveMarker.MovedTo(root.Path, ""), "another server counted");
        Console.WriteLine("PASS Moved to a server means a confirmed move to that very fingerprint: another server, none, or a move still in progress is not");
    }

    // A write that dies leaves the old marker whole, and a stray temporary file beside it is not the marker.
    private static void Atomic()
    {
        using var root = new Root();
        MoveMarker.Write(root.Path, new(MoveState.Moved, "id", Server, At: 7));
        var folder = System.IO.Path.GetDirectoryName(root.File)!;
        File.WriteAllText(System.IO.Path.Combine(folder, "moved.json.deadbeef.tmp"), "{ half a file");
        Check(MoveMarker.Read(root.Path) is { State: MoveState.Moved, At: 7 });
        // A write that cannot complete (the final name is a folder) throws and removes its temporary file.
        File.Delete(root.File);
        Directory.CreateDirectory(root.File);
        var before = Directory.GetFiles(folder).Length;
        var threw = false;
        try { MoveMarker.Write(root.Path, new(MoveState.Moved, "id", Server, At: 8)); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { threw = true; }
        Check(threw && Directory.GetFiles(folder).Length == before, "a failed write threw nothing or left its temporary file");
        Console.WriteLine("PASS A marker is written beside itself and moved into place: a failed write leaves no temporary file, and a stray one is never read");
    }

    private static void Refusals()
    {
        using var root = new Root();
        foreach (var bad in new MoveMark[] { MoveMark.Absent, new(MoveState.Unreadable), new(MoveState.Moved, null, Server), new(MoveState.Moved, "id", null), new(MoveState.Moving, "", Server) })
        {
            var threw = false;
            try { MoveMarker.Write(root.Path, bad); } catch (ArgumentException) { threw = true; }
            Check(threw && !File.Exists(root.File), "an incomplete marker was written");
        }
        Console.WriteLine("PASS Only a record with its state, id and server can be written");
    }

    // The marker is no row of the shared state and no category a backup carries, so a server never learns it.
    private static void NeverInABackup()
    {
        Check(!LocalStateBackup.Categories.Keys.Any(category => category.Contains("moved", StringComparison.OrdinalIgnoreCase)) && !SharedCategories.MayBeShared("moved:" + new string('A', 64))
            && !SharedCategories.All.Any(category => category.Category.Contains("moved", StringComparison.OrdinalIgnoreCase)), "the marker is a category somewhere");
        Console.WriteLine("PASS The move marker is in no backup and in no shared category, so no server ever learns it");
    }
}
