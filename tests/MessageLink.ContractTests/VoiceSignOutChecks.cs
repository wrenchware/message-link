using System.Collections.Concurrent;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// Removing a Google Voice number on the server's page, through the Windows server's administration over the real
// accounts (VoiceAccountsRig): a saved number that never came back at the start goes as a listed one does, a restore
// still running for it doesn't bring it back, and a browser profile another number still names stays.
internal static class VoiceSignOutChecks
{
    public static async Task RunAsync()
    {
        await RefusedAtRestoreAsync();
        await RemovedWhileRestoringAsync();
        await RestoredDuringRemovalAsync();
        await SignedInAgainAsync();
        await SignedInWhileForgettingAsync();
        await SweepAtStartAsync();
        await ListedAsync();
    }

    // Two saved numbers whose restore Google refuses, sharing one kept profile: each is removed though never listed,
    // and the profile goes with the last.
    private static async Task RefusedAtRestoreAsync()
    {
        await using var rig = new VoiceAccountsRig(_ => throw new InvalidOperationException("auth_required"));
        var profileId = rig.Profile();
        var (first, second) = (await rig.SaveAsync("+15550191", profileId), await rig.SaveAsync("+15550192", profileId));
        var failures = await rig.Accounts.RestoreAsync();
        Check(failures.Count(failure => failure == "auth_required") == 2 && rig.Accounts.Accounts.Count == 0 && rig.Accounts.RefusedAtRestore.Order().SequenceEqual(new[] { first, second }.Order()),
            string.Join(",", failures));
        await Until(() => rig.Heard(RealtimeKind.AuthenticationRequired, first) && rig.Heard(RealtimeKind.AuthenticationRequired, second), "the refused restores' sign-in stops");
        // The server's page lists both, not connected and removable, by the numbers their saved sessions hold.
        // Google refused them and nothing renewed them: by the Voice backend's own health, they wait on a sign-in.
        var voice = new GoogleVoiceBackend(rig.Accounts, null!);
        var rows = await MessageLink.Server.VoiceAccountRows.OfAsync(rig.Port, voice.Health, rig.Accounts.SavedNumberAsync);
        Check(rows.OrderBy(row => row.Name).SequenceEqual([
            ServerAccount.Of(ServerAccountProviders.GoogleVoice, AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut), true, first, "+15550191"),
            ServerAccount.Of(ServerAccountProviders.GoogleVoice, AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut), true, second, "+15550192")]) && rows.All(row => row.State == ServerAccountStates.Saved), string.Join(" | ", rows));

        // A key that is not a number's names no folder, even one whose path would reach a saved number's.
        var reaching = $"x{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}{first}";
        Check(Path.GetFullPath(Path.Combine(AppPaths.Combine("GoogleVoice"), reaching)) == Path.GetFullPath(rig.Folder(first)), "the malformed key would not reach the folder");
        Check(!(await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, reaching)).Removed);
        await rig.Port.SignOutAsync(reaching);
        Check(Directory.Exists(rig.Folder(first)), "a malformed key reached the disk");
        // A saved folder no key names is not offered for removal, since a sign-out would refuse it and the server would
        // be told of a removal that wasn't.
        var stray = rig.Folder(first.ToUpperInvariant() + "x");
        Directory.CreateDirectory(stray);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(stray, "session.protected"), [0xEE]);
            Check(!rig.Port.KnownAccountKeys.Contains(Path.GetFileName(stray)) && !(await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, Path.GetFileName(stray))).Removed
                && rig.Ended.Count == 0, "a folder no key names was offered for removal");
        }
        finally { Directory.Delete(stray, true); }

        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, first)).Removed, "the unlisted number was not removed");
        Check(!Directory.Exists(rig.Folder(first)) && !rig.Port.KnownAccountKeys.Contains(first) && rig.Accounts.RefusedAtRestore.SequenceEqual([second]), "the unlisted number was not signed out");
        Check(rig.Ended.SequenceEqual([$"voice:{first}"]), "the server was not told of the removal");
        await Until(() => rig.Heard(RealtimeKind.Disconnected, first), "the removed number's end");
        Check(rig.Browser.Deleted.IsEmpty, "the profile the other number names was deleted");
        Check(!rig.Heard(RealtimeKind.Disconnected, second), "the other number was told as gone");

        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, second)).Removed && !Directory.Exists(rig.Folder(second)));
        Check(rig.Browser.Deleted.SequenceEqual([profileId]), "the last number's profile was not let go");
        Check(!(await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, second)).Removed && rig.Ended.Count == 2, "a repeat removed again");
        Console.WriteLine("PASS A saved Voice number whose restore Google refused is removed on the server's page though never listed, keeping a profile another number names; a key not a number's reaches nothing");
    }

    // The restore reads the session and starts the helper before it takes the accounts' lock; a removal meanwhile wins,
    // and the restore lists nothing.
    private static async Task RemovedWhileRestoringAsync()
    {
        var login = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new VoiceAccountsRig(async number => { await login.Task; return number; });
        var key = await rig.SaveAsync("+15550193", null);
        var restore = rig.Accounts.RestoreAsync();
        await Until(() => rig.Helpers.Started.Any(helper => helper.Asked.Contains("login")), "the restore's login");
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, key)).Removed && !Directory.Exists(rig.Folder(key)), "the restoring number was not removed");
        login.SetResult();
        var failures = await restore;
        Check(failures.Count == 0, string.Join(",", failures));
        Check(rig.Accounts.Accounts.Count == 0 && !Directory.Exists(rig.Folder(key)) && rig.Port.KnownAccountKeys.Count == 0, "the restore brought the removed number back");
        Check(rig.Helpers.Started.Single().HasExited, "the restore's helper was left running");
        Console.WriteLine("PASS A Voice number removed while its restore is under way stays removed: the restore lists nothing and writes nothing back");
    }

    // A restore that starts while the removal is reading the session (after it was first counted, before the session
    // goes) is refused all the same.
    private static async Task RestoredDuringRemovalAsync()
    {
        await using var rig = new VoiceAccountsRig(number => Task.FromResult(number));
        var key = await rig.SaveAsync("+15550195", null);
        var reading = rig.Protector.HoldNextRead();
        var removal = rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, key);
        await reading.WaitAsync(TimeSpan.FromSeconds(4));
        var restore = rig.Accounts.RestoreAsync();
        await Until(() => rig.Helpers.Started.Any(helper => helper.Asked.Contains("session")), "the restore's helper reaching its listing");
        rig.Protector.Release();
        Check((await removal).Removed);
        var failures = await restore;
        Check(failures.Count == 0 && rig.Accounts.Accounts.Count == 0 && !Directory.Exists(rig.Folder(key)) && rig.Port.KnownAccountKeys.Count == 0,
            "a restore that began during the removal brought the number back");
        Console.WriteLine("PASS A Voice restore that begins while the removal reads the number's session lists nothing and writes nothing back");
    }

    // A saved number that never came back, signed in again with a new profile: the profile its old session named goes,
    // as a listed number's would.
    private static async Task SignedInAgainAsync()
    {
        var down = true;
        await using var rig = new VoiceAccountsRig(number => down ? throw new InvalidOperationException("network_unavailable") : Task.FromResult(number));
        var (old, fresh) = (rig.Profile(), rig.Profile());
        var key = await rig.SaveAsync("+15550196", old);
        Check((await rig.Accounts.RestoreAsync()).Count == 1 && rig.Accounts.Accounts.Count == 0);
        down = false;
        var account = await rig.Accounts.AddAsync(new() { ["SID"] = "+15550196" }, fresh);
        Check(account.Key == key && rig.Browser.Deleted.SequenceEqual([old]), "the profile the replaced session named was left behind");
        Console.WriteLine("PASS A saved Voice number signed in again with a new profile lets go of the profile its old session named");
    }

    // A number signed in again after its removal found it gone, while what the server kept of it is being forgotten:
    // the new sign-in is listed only once that is done, so nothing it makes is forgotten with the old; a plain removal
    // still forgets. Through the administration, as the server's page removes.
    private static async Task SignedInWhileForgettingAsync()
    {
        const string number = "+15550197";
        await using var rig = new VoiceAccountsRig(signedIn => Task.FromResult(signedIn));
        var key = (await rig.Accounts.AddAsync(new() { ["SID"] = number }, rig.Profile())).Key;
        // What the server holds of the number, by the sign-in that made it, forgotten by the number's key as its
        // history and scheduled sends are.
        var kept = new ConcurrentDictionary<string, string> { ["first"] = key };
        var (forgetting, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Forgetting = async gone =>
        {
            forgetting.TrySetResult();
            await release.Task;
            foreach (var row in kept.Where(row => row.Value == gone)) kept.TryRemove(row.Key, out _);
        };
        var removal = rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, key);
        await forgetting.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var again = Task.Run(async () =>
        {
            var account = await rig.Accounts.AddAsync(new() { ["SID"] = number }, rig.Profile());
            kept["again"] = account.Key;
            return account;
        });
        await Until(() => rig.Helpers.Started.Count(helper => helper.Asked.Contains("session")) == 2, "the new sign-in reaching its listing");
        await Task.Delay(100);
        Check(!again.IsCompleted && rig.Accounts.Accounts.All(account => account.Key != key), "the number was listed again while what the server kept of it was forgotten");
        release.SetResult();
        Check((await removal).Removed && (await again).Key == key && rig.Accounts.Accounts.Any(account => account.Key == key));
        Check(kept.Keys.SequenceEqual(["again"]) && rig.Ended.SequenceEqual([$"voice:{key}"]), "the new sign-in's rows were forgotten: " + string.Join(",", kept.Keys));
        // Removed with no sign-in meanwhile: what it kept goes.
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, key)).Removed && kept.IsEmpty && rig.Ended.SequenceEqual([$"voice:{key}", $"voice:{key}"]));
        Console.WriteLine("PASS A Voice number signed in again while its removal forgets what the server kept is listed only after, and keeps what it makes; a plain removal forgets");
    }

    // A server's start sweeps the Voice profiles no saved number names, on Windows too: one a saved session names
    // stays, and while a saved session can't be read none goes.
    private static async Task SweepAtStartAsync()
    {
        await using var rig = new VoiceAccountsRig(number => Task.FromResult(number));
        var (named, orphan) = (rig.Profile(), rig.Profile());
        var key = await rig.SaveAsync("+15550197", named);
        bool Alive(string id) => GoogleSignInProfile.TryOpen(id, out _);
        var lines = new List<string>();
        var unreadable = rig.Folder("0123456789abcdef");
        Directory.CreateDirectory(unreadable);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(unreadable, "session.protected"), [1, 2, 3]);
            await GoogleProfileSweep.SweepVoiceAsync(rig.Protector, lines.Add);
            Check(Alive(named) && Alive(orphan), "a profile went while a saved session couldn't be read");
        }
        finally { Directory.Delete(unreadable, true); }
        await GoogleProfileSweep.SweepVoiceAsync(rig.Protector, lines.Add);
        Check(Alive(named) && !Alive(orphan) && Directory.Exists(rig.Folder(key)), "the sweep kept a profile nothing names, or took the saved one's");
        // One held open (a browser not yet let go) costs one try, not the start's time, and goes at the next start.
        var held = rig.Profile();
        var delay = GoogleSignInProfile.DeleteRetryDelay;
        GoogleSignInProfile.DeleteRetryDelay = TimeSpan.FromSeconds(2);
        try
        {
            var folder = GoogleSignInProfile.TryOpen(held, out var profile) ? profile!.Path : throw new InvalidOperationException("no profile");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (File.Open(Path.Combine(folder, "Cookies"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                await GoogleProfileSweep.SweepVoiceAsync(rig.Protector, lines.Add);
            Check(watch.Elapsed < TimeSpan.FromSeconds(1) && Alive(held) && Alive(named), $"ms={watch.ElapsedMilliseconds}");
            await GoogleProfileSweep.SweepVoiceAsync(rig.Protector, lines.Add);
            Check(!Alive(held) && Alive(named), "the profile let go of was not swept at the next start");
        }
        finally { GoogleSignInProfile.DeleteRetryDelay = delay; }
        // The Windows server sweeps as it is composed, before its pipe and page open and before anything restores.
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MessageLink.slnx"))) root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))!;
        var startup = await File.ReadAllTextAsync(Path.Combine(root, "src", "MessageLink.Server.Windows", "WindowsServerStartup.cs"));
        var sweep = startup.IndexOf("GoogleProfileSweep.SweepVoiceAsync(protector, log)", StringComparison.Ordinal);
        Check(sweep > startup.IndexOf("public static WindowsServerStartup Compose", StringComparison.Ordinal) && sweep < startup.IndexOf("new ServerPlatform(protector", StringComparison.Ordinal),
            "the Windows server's start doesn't sweep the Voice profiles first");
        Console.WriteLine("PASS A server's start deletes the Voice profiles no saved number names, on Windows too, and none while a saved session can't be read");
    }

    // A listed number signs out: its helper ends, its session and profile go, and it is told as gone.
    private static async Task ListedAsync()
    {
        await using var rig = new VoiceAccountsRig(number => Task.FromResult(number));
        var profileId = rig.Profile();
        var key = await rig.SaveAsync("+15550194", profileId);
        Check((await rig.Accounts.RestoreAsync()).Count == 0 && rig.Accounts.Accounts.Single().Key == key);
        await Until(() => rig.Heard(RealtimeKind.Connected, key), "the listed number's connection");
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, key)).Removed);
        Check(rig.Accounts.Accounts.Count == 0 && !Directory.Exists(rig.Folder(key)) && rig.Helpers.Started.Single().HasExited && rig.Browser.Deleted.SequenceEqual([profileId]));
        await Until(() => rig.Heard(RealtimeKind.Disconnected, key), "the listed number's end");
        Console.WriteLine("PASS A listed Voice number removed on the server's page ends its helper, loses its session and profile, and is told as gone");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var waited = 0; waited < 4000; waited += 10)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(what + " never came");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at VoiceSignOutChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
