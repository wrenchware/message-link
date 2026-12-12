using MessageLink.Server.Backup;

// The backup location's browser: the folders a server offers a person choosing where backups go, on Windows (its
// drives) and Linux (its mapped folders, then the whole tree). Synthetic folders under the suite's own root only.
internal static partial class ServerBackupChecks
{
    private static async Task BrowseChecksAsync(string root)
    {
        MountedFolders();
        LocalFolders(root);
        Console.WriteLine("PASS The backup location's browser offers a container's mapped folders and lists only the folders a backup can go to");
        // Its own check: Windows takes 2 s to refuse the real connection it makes, and the folders above take as long.
        await ShareSignInAsync(root);
        Console.WriteLine("PASS Browsing a file server refuses an incomplete sign-in, says when the server doesn't answer, and holds the next try");
    }

    // A server's folder beside its own data and keys: the folders in it, by name whatever their case, the server's own
    // and hidden ones left out; a place that isn't there opens the nearest one above it that is; a new folder is made
    // only by a plain name, never in the server's own folders.
    private static void LocalFolders(string root)
    {
        var paths = NewServer(root, "browse", out var protector);
        var service = new ServerBackupService(paths, protector, null, null, "9.9.9", _ => { });
        var place = Path.Combine(root, "browse");
        Directory.CreateDirectory(Path.Combine(place, "beta"));
        Directory.CreateDirectory(Path.Combine(place, "Alpha"));
        var hidden = Directory.CreateDirectory(Path.Combine(place, ".hidden"));
        hidden.Attributes |= FileAttributes.Hidden;
        File.WriteAllText(Path.Combine(place, "a file.txt"), "not a folder");

        var listed = service.BrowseFolders(place);
        Check(listed.Outcome == "ok" && listed.Place == place && listed.Up == root, "place " + listed.Place + " up " + listed.Up);
        Check(listed.Folders.Select(f => f.Name).SequenceEqual(["Alpha", "beta"]) && listed.Folders[0].Path == Path.Combine(place, "Alpha"),
            "listed: " + string.Join(", ", listed.Folders.Select(f => f.Name)));
        Check(service.BrowseFolders(place + Path.DirectorySeparatorChar).Place == place, "a trailing separator is another place");

        var nearest = service.BrowseFolders(Path.Combine(place, "Alpha", "not there", "deeper"));
        Check(nearest.Outcome == "nearest" && nearest.Place == Path.Combine(place, "Alpha"), "a missing place didn't open the nearest one, saying so: " + nearest.Place);
        // Sorted before the most are cut: the first by name, whatever order the disk keeps them in.
        var many = Path.Combine(place, "many");
        foreach (var n in Enumerable.Range(0, BackupFolderBrowser.Most + 5).Reverse()) Directory.CreateDirectory(Path.Combine(many, $"f{n:0000}"));
        var cut = service.BrowseFolders(many);
        Check(cut.More && cut.Folders.Count == BackupFolderBrowser.Most && cut.Folders[0].Name == "f0000" && cut.Folders[^1].Name == $"f{BackupFolderBrowser.Most - 1:0000}", "the most shown aren't the first by name");
        Check(service.BrowseFolders(Path.Combine(paths.Data, "inside")) is { Outcome: "internal", Place: null }, "the server's own data was browsed");
        Check(service.BrowseFolders("relative") is { Outcome: "not_full", Place: null } && service.BrowseFolders(null) is { Outcome: "ok", Place: null });

        // The start: the drives on Windows, the mapped folders then the whole tree on Linux.
        var start = service.BrowseFolders("");
        if (OperatingSystem.IsWindows()) Check(start.Folders.Any(f => string.Equals(f.Path, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)), "the start lacks the system drive");
        else Check(start.Folders[^1].Path == "/", "the start lacks the whole tree");

        Check(service.MakeFolder(place, "Message Link") == "made" && Directory.Exists(Path.Combine(place, "Message Link")));
        Check(service.MakeFolder(place, "Message Link") == "exists");
        Check(service.MakeFolder(place, "..") == "name" && service.MakeFolder(place, "a/b") == "name" && service.MakeFolder(place, "") == "name");
        Check(service.MakeFolder(paths.Data, "x") == "internal" && !Directory.Exists(Path.Combine(paths.Data, "x")));
        Check(service.MakeFolder(Path.Combine(place, "absent"), "x") == "missing" && !Directory.Exists(Path.Combine(place, "absent")));
        Check(service.MakeFolder(place, "a file.txt") == "file", "a new folder over a file");
        if (OperatingSystem.IsWindows())
        {
            // Another spelling of the server's own folder is known by its final path, as the file system names it; a
            // device path is refused outright.
            Check(service.BrowseFolders(paths.Data.ToUpperInvariant()) is { Outcome: "internal", Place: null } && service.MakeFolder(paths.Data.ToUpperInvariant(), "x") == "internal"
                && string.Equals(ServerBackupService.FinalPath(paths.Data.ToUpperInvariant()), paths.Data, StringComparison.Ordinal), "another spelling of the server's own folder: " + ServerBackupService.FinalPath(paths.Data.ToUpperInvariant()));
            Check(service.BrowseFolders(@"\\?\" + paths.Data) is { Outcome: "not_full", Place: null } && service.MakeFolder(@"\\?\" + paths.Data, "x") == "missing"
                && service.ChooseFolder(@"\\?\" + paths.Data) == "not_full" && service.ChooseFolder(@"\??\" + paths.Data) == "not_full" && service.BrowseFolders(@"\??\" + paths.Data).Place is null
                && !Directory.Exists(Path.Combine(paths.Data, "x")), "a device path reached the server's own folder");
        }

        // The drive or mount a place is on, for the path's links: Windows' drive, Linux's root (no mount holds the
        // suite's temp folder in the list).
        Check(listed.Root is { Length: > 0 } && place.StartsWith(listed.Root, StringComparison.Ordinal) && listed.RootName is { Length: > 0 }, "root " + listed.Root + " named " + listed.RootName);
        // Free space beside each drive at the start, and a local drive's size.
        if (OperatingSystem.IsWindows())
        {
            var system = start.Folders.First(f => string.Equals(f.Path, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase));
            Check(system is { Kind: "drive", Available: true, Free: > 0, Total: > 0 } && system.Total >= system.Free, $"the system drive's space: {system.Free} of {system.Total}");
        }

        // Backups found here: the backup files right in the folder shown, whatever their extension's case, and the
        // newest one's time; not other files, nor a folder's own backups.
        Check(listed.Backups is { Count: 0, Newest: null }, "a folder with no backups found some");
        var older = Path.Combine(place, "Message Link backup 2026-11-01.msgbackup");
        var newer = Path.Combine(place, "Message Link backup 2026-11-20.MSGBACKUP");
        File.WriteAllText(older, "x");
        File.WriteAllText(newer, "x");
        File.WriteAllText(Path.Combine(place, "notes.msgbackup.txt"), "x");
        File.WriteAllText(Path.Combine(place, "Alpha", "inner.msgbackup"), "x");
        var stamp = new DateTime(2026, 11, 20, 3, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(older, stamp.AddDays(-19));
        File.SetLastWriteTimeUtc(newer, stamp);
        var found = service.BrowseFolders(place).Backups;
        Check(found is { Count: 2 } && found.Newest == new DateTimeOffset(stamp), $"backups found: {found?.Count} newest {found?.Newest}");
    }

    // Browsing a file server: an incomplete sign-in or a share name that isn't one goes nowhere; a server that doesn't
    // answer is said, and the next try within 30 seconds waits rather than signing in again (a share that refuses a
    // password must never be tried in a loop). A real share is the SMB fixture's.
    private static async Task ShareSignInAsync(string root)
    {
        var paths = NewServer(root, "share-browse", out var protector);
        var service = new ServerBackupService(paths, protector, null, null, "9.9.9", _ => { }) { FileServer = new SmbFileServer(1) };
        var signIn = new BackupDestination("smb", Server: "127.0.0.1", Share: "", Subfolder: "", User: "nobody", Domain: "", Password: "synthetic");
        using var limit = new CancellationTokenSource(Patience);
        Check((await service.BrowseSmbAsync(signIn with { User = "" }, limit.Token)).Outcome == "path");
        Check((await service.BrowseSmbAsync(signIn with { Password = "" }, limit.Token)).Outcome == "path");
        Check((await service.BrowseSmbAsync(signIn with { Share = "a/b" }, limit.Token)).Outcome == "path");
        Check((await service.BrowseSmbAsync(signIn with { Share = "backups", Subfolder = "..\\up" }, limit.Token)).Outcome == "path");
        var first = await service.BrowseSmbAsync(signIn, limit.Token);
        Check(first.Outcome == "unavailable" && first.Names.Count == 0, "unanswered: " + first.Outcome);
        Check((await service.BrowseSmbAsync(signIn, limit.Token)).Outcome == "wait", "a failed sign-in was tried again at once");
        Check(await service.ChooseSmbAsync("127.0.0.1", "backups", "", "nobody", "", "synthetic", limit.Token) == "wait", "choosing a share skipped the browser's wait");
        // A local folder signs in to nothing, so it doesn't wait.
        var local = Directory.CreateDirectory(Path.Combine(root, "share-browse-local")).FullName;
        Check(service.ChooseFolder(local) == "chosen", "a failed share browse held a local folder back");

        // New folder on a share: a name that isn't one, or no share, goes nowhere; the browser's wait holds it like any
        // other sign-in to a share.
        var place = signIn with { Share = "backups", Subfolder = "" };
        Check(await service.MakeSmbFolderAsync(place, "a/b", limit.Token) == "name" && await service.MakeSmbFolderAsync(place, " ", limit.Token) == "name");
        Check(await service.MakeSmbFolderAsync(signIn, "Message Link", limit.Token) == "path" && await service.MakeSmbFolderAsync(place with { Subfolder = "..\\up" }, "x", limit.Token) == "path");
        Check(await service.MakeSmbFolderAsync(place, "Message Link", limit.Token) == "wait", "a new folder on a share skipped the browser's wait");
        // A local folder in use has no sign-in to hold for Connect's line.
        Check(service.SavedShare is null, "a local folder offered a share's sign-in");
    }

    // A Docker container's /proc/self/mountinfo, shortened: the container's own root and the kernel's file systems are
    // never offered, the mapped folders are, with an escaped space read back, and a mapped file (resolv.conf)
    // is left to the caller's folder test.
    private static void MountedFolders()
    {
        const string mountinfo = """
            1210 1100 0:310 / / rw,relatime master:520 - overlay overlay rw,lowerdir=/x,upperdir=/y,workdir=/z
            1211 1210 0:313 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw
            1212 1210 0:314 / /dev rw,nosuid - tmpfs tmpfs rw,size=65536k,mode=755
            1215 1210 0:315 / /sys ro,nosuid,nodev,noexec,relatime - sysfs sysfs ro
            1220 1210 0:52 /appdata/messages /data rw,noatime - xfs /dev/md1p1 rw,attr2
            1221 1210 0:52 /appdata/keys /keys rw,noatime - xfs /dev/md1p1 rw,attr2
            1222 1210 0:61 /backups/Message\040Link /backups/Message\040Link rw,noatime - fuse.shfs shfs rw,user_id=0,group_id=0
            1223 1210 0:61 /media /mnt/media rw,noatime - fuse.shfs shfs rw,user_id=0,group_id=0
            1224 1210 0:52 /docker/containers/abc/resolv.conf /etc/resolv.conf rw,noatime - xfs /dev/md1p1 rw,attr2
            1225 1210 0:316 / /dev/shm rw,nosuid,nodev,noexec,relatime - tmpfs shm rw,size=65536k
            1226 1210 0:70 / /run/secrets rw - tmpfs tmpfs rw
            1227 1210 0:61 /media /mnt/media rw,noatime - fuse.shfs shfs rw
            1228 1210 0:61 /isos /mnt/isos ro,noatime - fuse.shfs shfs rw
            """;
        var mounted = BackupFolderBrowser.MountedFolders(mountinfo);
        Check(mounted.SequenceEqual(["/backups/Message Link", "/data", "/keys", "/mnt/media"]), "mapped folders: " + string.Join(", ", mounted));
        Check(BackupFolderBrowser.MountedFolders("").Count == 0 && BackupFolderBrowser.MountedFolders("garbage line\n\n").Count == 0);
    }
}
