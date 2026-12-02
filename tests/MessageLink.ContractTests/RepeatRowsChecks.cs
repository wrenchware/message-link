using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;

// The window's repeat rows: the server's repeat: rows of a client's replica, read as the window's conversation view
// reads them, through the link the client composition makes over the replica, in a client composed against the
// shared-state suites' test server. The first checks of them; the server writes every row.
internal static class RepeatRowsChecks
{
    private const string Research = "hermes:research";
    private static readonly string OtherProfile = NotificationIdentity.ProfileOf("google-direct:another-device-profile")!;

    public static async Task RunAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var device = new TestClient(host, root.Sub("device"));
        var repeats = device.Composed.Repeats!;
        var changed = 0;
        repeats.RowsChanged += (_, _) => Interlocked.Increment(ref changed);

        // Under this profile: two repeats as the window keeps them, and three it leaves out (no days, no words, not a
        // Hermes conversation); one of another profile's.
        await host.Store.WriteOwnBatchAsync(
        [
            (Key("repeat-evening"), Row("repeat-evening", Research, "Evening review", RepeatRule.Everyday, 19 * 60)),
            (Key("repeat-morning"), Row("repeat-morning", Research, "Morning brief", RepeatRule.Everyday, 7 * 60)),
            (Key("repeat-no-days"), Row("repeat-no-days", Research, "No days", 0, 8 * 60)),
            (Key("repeat-no-text"), Row("repeat-no-text", Research, null, RepeatRule.Everyday, 9 * 60)),
            (Key("repeat-not-hermes"), Row("repeat-not-hermes", "messenger:alex", "Not Hermes", RepeatRule.Everyday, 10 * 60)),
            (SharedCategories.KeyOf(OtherProfile, SharedCategories.Repeat, "repeat-theirs"), Row("repeat-theirs", Research, "Theirs", RepeatRule.Everyday, 11 * 60)),
        ]);
        await Until(() => Volatile.Read(ref changed) > 0, "the server's rows raising the change");
        IReadOnlyList<RepeatingSend> read = [];
        await UntilAsync(async () => (read = await repeats.ReadAsync(Research)).Count >= 2, "the profile's repeats");
        var first = read.Select(r => "read " + r.Id).ToList();

        // Another device asks for one more: the server writes its row, and the window hears of it with no read of its
        // own.
        var before = Volatile.Read(ref changed);
        await host.Store.WriteOwnBatchAsync([(Key("repeat-noon"), Row("repeat-noon", Research, "Lunch plan", RepeatRule.Everyday, 12 * 60))]);
        await Until(() => Volatile.Read(ref changed) > before, "another device's repeat raising the change");
        await UntilAsync(async () => (read = await repeats.ReadAsync(Research)).Count >= 3, "the new repeat");
        FixtureFiles.Same("repeat-rows-window.txt", [.. first, $"changed after another device's repeat={Volatile.Read(ref changed) > before}", .. read.Select(r => "read " + r.Id)]);
        Console.WriteLine("PASS The window's repeat rows: the profile's valid Hermes repeats in time order, another profile's and the malformed ones left out, and another device's change raises the event");

        await CommandsAsync(device);
    }

    // The module's commands over a stand-in for the server: each asked once under a new operation id, and each way it
    // can end sorted for both hosts. Only the server's clear refusal and "not connected" changed nothing; anything else
    // is unknown, so neither host invites a second repeat.
    private static async Task CommandsAsync(TestClient device)
    {
        var keeps = new ServerLimits() with { Repeats = true };
        Check(RepeatServerLink.Offers(Research, keeps) && !RepeatServerLink.Offers("messenger:alex", keeps) && !RepeatServerLink.Offers(null, keeps)
            && !RepeatServerLink.Offers(Research, new ServerLimits()) && !RepeatServerLink.Offers(Research, null), "the offer");
        var commands = new Commands();
        using var link = new RepeatServerLink(device.Replica, device.Tokens, commands);
        var due = DateTimeOffset.UnixEpoch.AddDays(20_001);
        commands.Next = () => new RepeatAnswer(RepeatStatuses.Done, "repeat-1", NextDue: due);
        Check(await link.CreateAsync(Research, "Morning brief", RepeatRule.Weekdays, 7 * 60) == new RepeatResult(RepeatOutcome.Done, NextDue: due)
            && commands.Created.Single() is { ChatId: Research, Text: "Morning brief", Days: RepeatRule.Weekdays, Minute: 420 }, "a create");
        Check(await link.CancelAsync("repeat-1") is { Outcome: RepeatOutcome.Done } && commands.Cancelled.Single().Id == "repeat-1", "a cancel");
        commands.Next = () => new RepeatAnswer(RepeatStatuses.Refused, Message: "You can have up to 20 repeats.");
        Check(await link.CancelAsync("repeat-1") == new RepeatResult(RepeatOutcome.Refused, "You can have up to 20 repeats."), "the server's refusal");
        commands.Next = () => new RepeatAnswer(RepeatStatuses.Refused);
        Check(await link.CancelAsync("repeat-1") == new RepeatResult(RepeatOutcome.Refused), "a refusal without words");
        // A status this build does not know (or none) may have made it.
        commands.Next = () => new RepeatAnswer("");
        Check(await link.CancelAsync("repeat-1") == new RepeatResult(RepeatOutcome.Unknown), "an answer of no known status");
        foreach (var (thrown, outcome) in new (Exception, RepeatOutcome)[]
        {
            (new SendException(true, "lost"), RepeatOutcome.Unknown),
            (new SendException(false, "Not done."), RepeatOutcome.Refused),
            (new BackendException(BackendFailure.Unavailable, "Not connected."), RepeatOutcome.Offline),
            (new BackendException(BackendFailure.ServerError, "Not done."), RepeatOutcome.Refused),
            (new NotSupportedException(), RepeatOutcome.Unsupported),
            (new ArgumentException("Too long."), RepeatOutcome.Refused),
            // Neither the server's refusal nor "not connected": a "Try again" here could make a second repeat.
            (new InvalidOperationException("boom"), RepeatOutcome.Unknown),
            // The server's answer that the request was not one it takes (ProtocolClient makes this of a
            // ProtocolException).
            (new BackendException(BackendFailure.InvalidResponse, "Not done."), RepeatOutcome.Refused),
            (new SendException(false, "Made.") { Done = true }, RepeatOutcome.Done),
            (new TimeoutException(), RepeatOutcome.Unknown),
        })
        {
            commands.Next = () => throw thrown;
            Check((await link.CreateAsync(Research, "Brief", RepeatRule.Everyday, 0)).Outcome == outcome && (await link.CancelAsync("repeat-1")).Outcome == outcome,
                $"{thrown.GetType().Name} was not sorted as {outcome}");
        }
        // Asked once each, every time under an operation id of its own.
        var ids = commands.Created.Select(c => c.ClientOpId).Concat(commands.Cancelled.Select(c => c.ClientOpId)).ToList();
        Check(ids.Count == 1 + 10 + 1 + 3 + 10 && ids.Distinct().Count() == ids.Count, "a command asked more than once, or under one id twice");
        Console.WriteLine("PASS The repeats module offers repeats in a Hermes conversation on a server that keeps them, asks each command once, and sorts every ending the same for the window and mlink: anything but the server's refusal or not connected is unknown");
    }

    private sealed class Commands : IRepeatCommands
    {
        public Func<RepeatAnswer> Next = () => new(RepeatStatuses.Done);
        public List<RepeatCreateParams> Created { get; } = [];
        public List<RepeatCancelParams> Cancelled { get; } = [];
        public Task<RepeatAnswer> CreateAsync(RepeatCreateParams request, CancellationToken cancellationToken = default) { Created.Add(request); return Task.FromResult(Next()); }
        public Task<RepeatAnswer> CancelAsync(RepeatCancelParams request, CancellationToken cancellationToken = default) { Cancelled.Add(request); return Task.FromResult(Next()); }
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Repeat rows assertion failed at RepeatRowsChecks.cs:{line} {what}");
    }

    private static string Key(string id) => SharedCategories.KeyOf(Profile, SharedCategories.Repeat, id);

    private static byte[] Row(string id, string chatId, string? text, int days, int minute) =>
        JsonSerializer.SerializeToUtf8Bytes(new RepeatingSend(id, chatId, text!, days, minute, DateTimeOffset.UnixEpoch.AddDays(19_990), DateTimeOffset.UnixEpoch.AddDays(20_000)));
}
