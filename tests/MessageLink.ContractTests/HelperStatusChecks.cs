using MessageLink.App.Services.Helpers;

// Connection health's helper lines come from the app's own registry: each service's helper by the scope it serves, how
// many times it started this session and how the last one ended. The stand-in helpers are Windows' own findstr (stops
// when its input ends) and cmd (says something on standard error and exits by itself), started with no window; no
// provider helper, session or account is involved.
internal static class HelperStatusChecks
{
    private static string FindText => Path.Combine(Environment.SystemDirectory, "findstr.exe");
    private static string Shell => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public static async Task RunAsync()
    {
        await StartsAndExitsAsync();
        await RingAsync();
        await HelperWordsAsync();
        OwnersSetScope();
    }

    private static async Task StartsAndExitsAsync()
    {
        var scope = $"test:{Guid.NewGuid():N}:";
        var before = HelperConnection.Snapshot().Count;
        var first = new HelperConnection(FindText, "x");
        // Unscoped (a pairing or renewal helper): not a service's own, and not listed.
        Check(HelperConnection.Snapshot().Count == before);
        first.Scope = scope;
        var running = Find(scope);
        Check(running is { Running: true, Starts: 1, LastExit: null, Name: "findstr" } && running.StartedAt <= DateTimeOffset.UtcNow);
        // Setting the same scope again is not another start.
        first.Scope = scope;
        Check(Find(scope)!.Starts == 1);

        await first.DisposeAsync();
        var stopped = Find(scope);
        Check(stopped is { Running: false, Starts: 1, LastExit: { } exit } && exit.How is "eof" or "killed" or "gone");
        Check(int.TryParse(stopped!.LastExit!.Code, out _) && stopped.LastExit.Scope == scope && stopped.LastExit.Uptime >= TimeSpan.Zero);
        Check(HelperConnection.RecentExits.Any(recent => recent.Scope == scope));
        Console.WriteLine("PASS A scoped helper is listed running with one start, and once closed it is stopped with how it ended and a numeric code");

        var second = new HelperConnection(FindText, "x") { Scope = scope };
        var again = Find(scope);
        Check(again is { Running: true, Starts: 2 } && again.StartedAt >= stopped.StartedAt);
        await second.DisposeAsync();
        Check(Find(scope) is { Running: false, Starts: 2 });
        Console.WriteLine("PASS A second helper on the same scope counts as a restart, and the scope shows the newest one");
    }

    private static async Task RingAsync()
    {
        var started = Enumerable.Range(0, HelperConnection.ExitHistory + 4).Select(_ => new HelperConnection(FindText, "x")).ToArray();
        await Task.WhenAll(started.Select(connection => connection.DisposeAsync().AsTask()));
        Check(HelperConnection.ExitHistory == 16 && HelperConnection.RecentExits.Count == 16);
        Console.WriteLine("PASS The record of helper exits keeps the newest sixteen and no more");
    }

    private static async Task HelperWordsAsync()
    {
        var scope = $"test-words:{Guid.NewGuid():N}:";
        // Says SECRET on standard error, then exits with code 2 by itself: a helper that died and said why.
        var talker = new HelperConnection(Shell, "/d /c \"(echo SECRET words)1>&2 & exit 2\"") { Scope = scope };
        try
        {
            await Until(() => talker.LastError?.Contains("SECRET", StringComparison.Ordinal) == true, "the helper's last words");
            Check(talker.LastError?.Contains("SECRET", StringComparison.Ordinal) == true);
            // Gone by itself and not yet closed by its owner: stopped, with its code, before anything closed it. Its exit is
            // noted a moment after its last words are read.
            await Until(() => Find(scope) is { Running: false, LastExit: { How: "gone", Code: "2" } }, "the helper noted as gone with its code");
            Check(!Describe(HelperConnection.Snapshot()).Contains("SECRET", StringComparison.Ordinal));
        }
        finally { await talker.DisposeAsync(); }
        Check(Find(scope) is { Running: false, LastExit: { How: "gone", Code: "2" } });
        Check(!Describe(HelperConnection.Snapshot()).Contains("SECRET", StringComparison.Ordinal));
        Check(!string.Join("\n", HelperConnection.RecentExits).Contains("SECRET", StringComparison.Ordinal));
        Console.WriteLine("PASS Helper status carries exit codes and fixed words only, never what a helper wrote on its error stream");
    }

    // The four owners each give their own helper its scope; the Google renewal helper stays unscoped and unlisted.
    private static void OwnersSetScope()
    {
        var root = RepositoryRoot();
        string Source(string path) => File.ReadAllText(Path.Combine(root, path));
        Check(Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.cs").Contains("var owner = await Helper.StartAsync(Models.Qualify(\"\"), Slot.HelperEnvironment, new(Received:", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/Messenger/MessengerBackend.cs").Contains("var started = await Helper.LaunchAsync(Models.Qualify(\"\"), Slot.HelperEnvironment, cancellationToken);", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/Instagram/InstagramBackend.cs").Contains("var started = await Helper.LaunchAsync(Slot.Ids.Qualify(\"instagram:\"), Slot.HelperEnvironment, cancellationToken);", StringComparison.Ordinal));
        var voice = Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceAccounts.cs");
        // A saved account is scoped before login, so a restore that fails at login is listed as stopped; a new sign-in,
        // or a replacement for a helper still running, once login names the account.
        Check(voice.Contains("var started = await Helper.LaunchAsync(knownKey is { Length: > 0 } ? GoogleVoiceModels.Qualify(knownKey, \"\") : null, null, cancellationToken);", StringComparison.Ordinal));
        Check(voice.Contains("recoveryOf is null || recoveryOf.HelperStopped ? expectedKey : null", StringComparison.Ordinal));
        Check(voice.Contains("started.Scope ??= GoogleVoiceModels.Qualify(Key, \"\");", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Authentication.cs") is var renewal && !renewal.Contains(".Scope =", StringComparison.Ordinal)
            && renewal.Contains("await Helper.LaunchAsync(null, Slot.HelperEnvironment, token)", StringComparison.Ordinal));
        Console.WriteLine("PASS Google Messages, Messenger, Instagram and each Voice account give their helper its scope; a renewal helper stays unlisted");
    }

    private static HelperStatus? Find(string scope) => HelperConnection.Snapshot().SingleOrDefault(status => status.Scope == scope);

    private static string Describe(IEnumerable<HelperStatus> statuses) => string.Join("\n", statuses.Select(status => status.ToString()));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Helper status regression at line {line}"); }
}
