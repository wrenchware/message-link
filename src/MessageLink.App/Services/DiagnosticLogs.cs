using MessageLink.Protocol;

namespace MessageLink.App.Services;

// The sanitized diagnostic logs this app and its helpers write, for the Settings viewer.
//
// The list is fixed rather than discovered. The data folder also holds WebView2 profiles, protected sessions, the
// media cache and the Messenger archive, and several of those contain ordinary .log files full of exactly what this
// app is not allowed to show. A viewer that listed what it found would show one of them eventually; a viewer that
// names its sources cannot. Every entry here is a log written under the repository guide's sanitization rules: steps,
// counts, states, fixed reasons and one-way tags.
//
// Each read is bounded from the end of the file, so a long session cannot produce a window that takes forever to
// fill, and the reader never locks out the writer.
internal sealed record DiagnosticLogSource(string Name, string Description, string? Path);

// One entry in the viewer's list: a log as it is named there, and the run before it when that log keeps one.
internal sealed record DiagnosticLogView(string Name, DiagnosticLogSource Current, DiagnosticLogSource? Previous);

internal static class DiagnosticLogs
{
    public const int MaxLines = 2000;
    public const long MaxBytes = 512 * 1024;

    // Both lists run in the services' order (Google Messages, Messenger, Google Voice, Instagram), this run's logs first,
    // then the previous runs. A previous run is named "<its log> · previous run", which is how the viewer pairs the two.
    public static IReadOnlyList<DiagnosticLogSource> Sources { get; } =
    [
        new("Message Link", "Message Link itself: how quickly it responded, in times and counts.", AppLog.FilePath),
        new("Google Messages", "The Google Messages connection: counts, timings and outcomes.", AppPaths.Combine("GoogleMessages", "app.log")),
        // Google Messages' connection and sign-in lines, dated and kept across launches (GoogleMessagesLog.HistoryFile).
        new("Google Messages sign-in history", "Seven days of connection, sign-in, pairing and cookie-renewal lines, with dates.", MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.HistoryFile),
        new("Messenger", "Messenger in Message Link: counts, states, and conversation tags that don't say who.", AppPaths.Combine("Messenger", "app.log")),
        new("Messenger helper", "The part of Message Link that talks to Messenger, with the same tags.", AppPaths.Combine("Messenger", "helper.log")),
        new("Google Voice", "Google Voice sign-in steps, sign-in renewals, status codes and counts.", AppPaths.Combine("GoogleVoice", "app.log")),
        new("Instagram", "Instagram sign-in, connection state, what Message Link asked Instagram for, and how each connection ended.", MessageLink.App.Services.Instagram.InstagramLog.FilePath),
        // The run before this one, kept so a restart does not erase what explains it (LogRotation).
        new("Message Link" + PreviousRun, "The application's log from the run before this one.", LogRotation.PreviousPath(AppLog.FilePath)),
        new("Google Messages" + PreviousRun, "The Google Messages log from the run before this one.", LogRotation.PreviousPath(AppPaths.Combine("GoogleMessages", "app.log"))),
        new("Messenger" + PreviousRun, "The app's Messenger log from the run before this one.", LogRotation.PreviousPath(AppPaths.Combine("Messenger", "app.log"))),
        // The helper keeps its own previous run the same way (helpers/Messenger/helper/log.go), so a crash's export
        // has both halves of Messenger's last run.
        new("Messenger helper" + PreviousRun, "The helper's log from the run before this one.", LogRotation.PreviousPath(AppPaths.Combine("Messenger", "helper.log"))),
        new("Google Voice" + PreviousRun, "The Google Voice log from the run before this one.", LogRotation.PreviousPath(AppPaths.Combine("GoogleVoice", "app.log"))),
        new("Instagram" + PreviousRun, "The Instagram log from the run before this one.", LogRotation.PreviousPath(MessageLink.App.Services.Instagram.InstagramLog.FilePath)),
    ];

    // This PC's copies of a Message Link Server's logs (ServerLogCopies), which any paired device is given; each is listed once its copy exists.
    public static IReadOnlyList<DiagnosticLogSource> ServerSources { get; } =
    [
        Server("Server", "The Message Link Server itself: connections, devices, its steps and counts.", ServerLogNames.Server),
        Server("Server · Google Messages", "The server's Google Messages connection: counts, timings and outcomes.", ServerLogNames.GoogleMessages),
        Server("Server · Google Messages sign-in history", "The server's dated Google Messages connection and sign-in lines.", ServerLogNames.GoogleSignInHistory),
        Server("Server · Messenger", "The server's Messenger connection: counts, states and outcomes, beside its helper's log.", ServerLogNames.Messenger),
        Server("Server · Messenger helper", "The part of the server that talks to Messenger: counts, states and conversation tags.", ServerLogNames.MessengerHelper),
        Server("Server · Google Voice", "The server's Google Voice accounts: sign-in steps, status codes and counts.", ServerLogNames.GoogleVoice),
        Server("Server · Instagram", "The server's Instagram: sign-in, connection state and what it asked Instagram for.", ServerLogNames.Instagram),
        Server("Server" + PreviousRun, "The server's log from the run before this one.", ServerLogNames.ServerPrevious),
        Server("Server · Google Messages" + PreviousRun, "The server's Google Messages log from the run before this one.", ServerLogNames.GoogleMessagesPrevious),
        Server("Server · Messenger helper" + PreviousRun, "The server's Messenger helper log from the run before this one.", ServerLogNames.MessengerHelperPrevious),
        Server("Server · Google Voice" + PreviousRun, "The server's Google Voice log from the run before this one.", ServerLogNames.GoogleVoicePrevious),
        Server("Server · Instagram" + PreviousRun, "The server's Instagram log from the run before this one.", ServerLogNames.InstagramPrevious),
    ];

    // This PC's own Message Link Server writes its logs into the same data folder, under the names its page serves them by (MessageLink.Server.Windows's
    // ServerLogs.Paths: server.log beside each provider's folder). On such a PC they hold nearly everything an export is for, so they are read where
    // they are, not copied. The Messenger helper's log is the same file as this PC's "Messenger helper" above, so it is not listed twice.
    public static IReadOnlyList<DiagnosticLogSource> LocalServerSources { get; } =
    [
        new("Server", ServerSources[0].Description, AppPaths.Combine("server.log")),
        new("Server · Google Messages", ServerSources[1].Description, AppPaths.Combine("GoogleMessages", "server.log")),
        new("Server · Google Messages sign-in history", ServerSources[2].Description, AppPaths.Combine("GoogleMessages", "sign-in-history.server.log")),
        new("Server · Messenger", ServerSources[3].Description, AppPaths.Combine("Messenger", "server.log")),
        new("Server · Google Voice", ServerSources[5].Description, AppPaths.Combine("GoogleVoice", "server.log")),
        new("Server · Instagram", ServerSources[6].Description, AppPaths.Combine("Instagram", "server.log")),
        new("Server" + PreviousRun, ServerSources[7].Description, LogRotation.PreviousPath(AppPaths.Combine("server.log"))),
        new("Server · Google Messages" + PreviousRun, ServerSources[8].Description, LogRotation.PreviousPath(AppPaths.Combine("GoogleMessages", "server.log"))),
        new("Server · Google Voice" + PreviousRun, ServerSources[10].Description, LogRotation.PreviousPath(AppPaths.Combine("GoogleVoice", "server.log"))),
        new("Server · Instagram" + PreviousRun, ServerSources[11].Description, LogRotation.PreviousPath(AppPaths.Combine("Instagram", "server.log"))),
    ];

    // The server's logs this PC can read: its own server's files, or its copies of another machine's.
    private static IReadOnlyList<DiagnosticLogSource> ActiveServerSources => ProtocolMode.Current.OwnServer ? LocalServerSources : ServerSources;

    public const string PreviousRun = " · previous run";
    private const string ServerPrefix = "Server · ";

    private static DiagnosticLogSource Server(string name, string description, string log) =>
        new(name, description, ServerLogCopies.PathOf(AppPaths.Combine(ServerLogCopies.FolderName), log));

    private static bool Exists(DiagnosticLogSource? source) => source?.Path is { } path && File.Exists(path);

    /// <summary>What an export holds: Message Link's own log, and every other log that exists, this PC's then the server's copies.</summary>
    // A PC whose accounts are on a server writes almost none of the per-service logs, and one that runs its own accounts
    // has no server copies, so listing only what exists keeps "No log yet" sections out of what gets sent for help.
    public static IReadOnlyList<DiagnosticLogSource> Listed => [Sources[0], .. Sources.Skip(1).Where(Exists), .. ActiveServerSources.Where(Exists)];

    /// <summary>
    /// What the viewer offers: each log once, with its previous run beside it, when either exists (Message Link's own
    /// always). On a PC whose accounts are on another machine's server (<see cref="ProtocolChoice.Remote"/>), the server's
    /// logs are the services' logs, so they lose "Server ·" and lead, and the few this PC still writes for a service (its
    /// pictures and read faces, for one) say "on this PC" and come last.
    /// </summary>
    public static IReadOnlyList<DiagnosticLogView> Views(bool remote)
    {
        static List<DiagnosticLogView> Pair(IReadOnlyList<DiagnosticLogSource> list) =>
        [
            .. list.Where(source => !source.Name.EndsWith(PreviousRun, StringComparison.Ordinal))
                .Select(source => new DiagnosticLogView(source.Name, source, list.FirstOrDefault(previous => previous.Name == source.Name + PreviousRun)))
                .Where(view => view.Current == Sources[0] || Exists(view.Current) || Exists(view.Previous)),
        ];
        var own = Pair(Sources);
        var server = Pair(ActiveServerSources);
        if (!remote) return [.. own, .. server];
        return
        [
            own[0],
            .. server.Select(view => view.Name.StartsWith(ServerPrefix, StringComparison.Ordinal) ? view with { Name = view.Name[ServerPrefix.Length..] } : view),
            .. own.Skip(1).Select(view => view with { Name = $"{view.Name} on this PC" }),
        ];
    }

    public static async Task<string> ReadAsync(DiagnosticLogSource source, CancellationToken cancellationToken = default)
    {
        if (source.Path is null) return "Google Messages does not write an application log yet, so there is nothing to show here.";
        try
        {
            // Shared read: the provider keeps writing while this is open, and the viewer must never be what stops it.
            await using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
            var skipped = Math.Max(0, stream.Length - MaxBytes);
            stream.Seek(skipped, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync(cancellationToken);
            // Starting mid-file lands mid-line; drop that fragment rather than showing half a record.
            if (skipped > 0 && text.IndexOf('\n') is var cut && cut >= 0) text = text[(cut + 1)..];
            var lines = text.Split('\n');
            var trimmed = lines.Length > MaxLines;
            if (trimmed) lines = lines[^MaxLines..];
            var body = string.Join("\n", lines).TrimEnd();
            if (body.Length == 0) return "This log is empty. It's written while that service is connected.";
            return (skipped > 0 || trimmed ? $"… earlier lines not shown; this log is {stream.Length / 1024} KB.\n\n" : "") + body;
        }
        catch (Exception failure) when (failure is FileNotFoundException or DirectoryNotFoundException)
        { return "No log yet. It's written while that service is connected."; }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return "This log couldn't be read."; }
    }

    // The chat console's live /logs: the lines written after an earlier read's byte position. Zero is the tail, bounded
    // like ReadAsync; a file now shorter than the position started again (a new run or a rotation), and more than
    // MaxBytes since the last read is a fresh tail too, so both come back with Reset. Only complete lines are returned:
    // a line still being written stays unread, and the position returned is just after the last newline. Same shared
    // read as ReadAsync, and only ever one of the fixed Sources.
    public static async Task<MessageLink.Presentation.Services.ConsoleLogRead> ReadFromAsync(DiagnosticLogSource source, long from,
        CancellationToken cancellationToken)
    {
        if (source.Path is null || !(Sources.Contains(source) || ServerSources.Contains(source) || LocalServerSources.Contains(source))) return new([], 0, true);
        try
        {
            await using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
            var length = stream.Length;
            var tail = from <= 0 || length < from || length - from > MaxBytes;
            var start = tail ? Math.Max(0, length - MaxBytes) : from;
            var count = (int)(length - start);
            if (count == 0) return new([], start, tail);
            var bytes = new byte[count];
            stream.Seek(start, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            // A newline byte never occurs inside a UTF-8 sequence, so cutting at one never splits a character.
            var first = 0;
            if (tail && start > 0)
            {
                // Starting mid-file lands mid-line; that fragment is dropped rather than shown as half a record.
                var cut = Array.IndexOf(bytes, (byte)'\n');
                if (cut < 0) return new([], start, true);
                first = cut + 1;
            }
            var last = Array.LastIndexOf(bytes, (byte)'\n');
            if (last < first) return new([], start + first, tail);
            var text = System.Text.Encoding.UTF8.GetString(bytes, first, last - first);
            var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            if (tail && lines.Length > MaxLines) lines = lines[^MaxLines..];
            return new(lines, start + last + 1, tail);
        }
        catch (Exception failure) when (failure is FileNotFoundException or DirectoryNotFoundException) { return new([], 0, true); }
        catch (OperationCanceledException) { throw; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return new([], from, false); }
    }

    // A single file for support: every source in turn, each under its own heading, with the same bounds applied.
    public static async Task<string> ExportAsync(CancellationToken cancellationToken = default)
    {
        var parts = new List<string> { $"Message Link diagnostic logs · exported {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}" };
        foreach (var source in Listed)
            parts.Add($"===== {source.Name} =====\n{source.Description}\n\n{await ReadAsync(source, cancellationToken)}");
        return string.Join("\n\n", parts) + "\n";
    }

    public static string ExportFileName => $"MessageLink-logs-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.txt";

    // Nothing here accumulates. Every log starts afresh when the app or its helper starts, keeps the one previous run,
    // and is kept to its own cap, so the space taken is bounded by the caps rather than by how long the app has been in
    // use. The application's own log rolls at its cap, keeping its start and its latest lines (AppLog.Roll); the others
    // stop writing there. 1 MB for the application's own log (plus its small reserve), 2 MB for Google Messages, 1 MB for
    // Voice, 2 MB for the Messenger app side, 4 MB for the Messenger helper and 1 MB for Instagram (plus its own small
    // reserve), each twice over for the previous run. The Google Messages sign-in history is the one kept across runs:
    // seven days, and at most 1 MB.
    public const long MaxTotalBytes = 2 * (1 + 2 + 1 + 2 + 4 + 1) * 1024L * 1024L + MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.HistoryLimit;

    public static string RetentionSummary =>
        "Each log starts afresh when Message Link starts, keeps only the run before it, and stays within its size limit " +
        "(Message Link's own keeps its start and its latest lines; the others stop there); the Google Messages sign-in " +
        "history keeps seven days. These never grow over time: " +
        $"at most {MaxTotalBytes / (1024 * 1024)} MB on disk in total." +
        // The server's copies follow the server's own logs, each kept to its cap and one older part (ServerLogCopies).
        (ServerSources.Any(source => File.Exists(source.Path)) ? " The copies of the server's logs take at most 4 MB each." : "");

    // A server's client writes Message Link's own log and little else, so the per-service caps above say nothing useful there.
    public const string RemoteRetentionSummary =
        "This PC's logs start afresh when Message Link starts, keep only the run before it, and stay within their size " +
        "limits. The copies of the server's logs take at most 4 MB each. None of these grow over time.";
}
