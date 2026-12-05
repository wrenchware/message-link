using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;

// A conversation read ahead of its opening (ThreadCopies.ReadAheadAsync) against a real server's whole history: a saved
// copy brought up to date by a held sync, which reads no service, opens drawn held and current; one the server does not
// hold is refused and left as it was; an opening during a read ahead asks its own sync; and a server below 34 is asked
// nothing.
internal static partial class WholeHistoryChecks
{
    private static async Task ReadAheadAsync(string folder)
    {
        var service = new Service();
        service.Thread(A, 12);
        service.Thread(B, 6);
        using var rig = new CopyRig(folder, service);
        await rig.Opened;
        var rows = new MemoryRows();

        // An earlier run opened A and saved its copy; a message came while the app was closed.
        var (first, before, _) = rig.Client(rows);
        await SubscribedAsync(first);
        await before.GetMessagesAsync(A);
        await before.Copies.FlushAsync();
        first.Dispose();
        var revision = (await rows.Copies.ReadAsync(A))!.Revision;
        service.Add(A, "a13");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a13"], true));
        await Until(async () => (await rig.History.SyncAsync(new(A, revision))).Messages.Any(m => m.Id == "a13"), "the server takes the message");
        // B, saved on this PC from a server that holds it no longer.
        var savedB = new SavedThreadCopy([Message(B, "b-saved", -1)], "another-run.4", false);
        await rows.Copies.WriteAsync(B, savedB);

        var (client, proxy, _) = rig.Client(rows);
        await SubscribedAsync(client);
        var readsA = service.ReadsOf(A);
        var askedA = rig.Whole.Asked(A).Length;
        Check(await proxy.Copies.ReadAheadAsync(A) == ReadAhead.Kept, "a conversation the server holds is kept");
        Check(rig.Whole.Asked(A)[askedA..] is [{ HeldOnly: true } held] && held.Since == revision, "with one held sync from the saved copy's revision");
        Check(proxy.Copies.Copy(A) is { Fresh: true } copy && copy.Messages[^1].Id == "a13", "and the copy is current with what came meanwhile");
        await Task.Delay(150);
        await rig.History.SettledAsync();
        Check(service.ReadsOf(A) == readsA, "no service was read for it");

        // Opening it draws the copy held and current: no "checking for updates", and the open line says held.
        var lines = new List<string>();
        using (var history = new ConversationViewModel(proxy, new ConversationCache(), copies: proxy.Copies))
        {
            history.Timed += (_, line) => { lock (lines) lines.Add(line); };
            var statuses = new List<string?>();
            history.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(history.Status)) lock (statuses) statuses.Add(history.Status); };
            await history.OpenAsync(await rig.History.GetChatAsync(A));
            Check(history.Messages[^1].Message.Id == "a13", "opened");
            Check(lines.Any(line => line.StartsWith("history open", StringComparison.Ordinal) && line.Contains(" first=held ", StringComparison.Ordinal)),
                "the open line says held: " + string.Join(" | ", lines));
            Check(!statuses.Contains("Cached history · checking for updates…"), "never said to be checking");
        }

        // B: the server does not hold it, so the held sync is refused, nothing is read for it, and its copy stays as saved.
        Check(await proxy.Copies.ReadAheadAsync(B) == ReadAhead.Refused, "one the server does not hold is refused");
        Check(rig.Whole.Asked(B) is [{ HeldOnly: true }], "with one held sync");
        Check(proxy.Copies.Copy(B) is { Fresh: false } stale && stale.Revision == savedB.Revision && stale.Messages.Select(m => m.Id).SequenceEqual(["b-saved"]),
            "and its copy is left as it was");
        await Task.Delay(150);
        await rig.History.SettledAsync();
        Check(service.ReadsOf(B) == 0, $"no service was read for it ({service.ReadsOf(B)})");
        Console.WriteLine("PASS A conversation read ahead is brought up to date by a held sync and opens held and current; one not held is refused and left as it was");

        // An opening while a read ahead is out waits for it, then asks its own sync: only that one has the server read a
        // stale conversation again behind its answer.
        service.Add(A, "a14");
        service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a14"], true));
        await Until(() => proxy.Copies.Copy(A)?.Messages[^1].Id == "a14", "the copy takes the message");
        client.Dispose();
        await proxy.Copies.FlushAsync();
        var (again, after, _) = rig.Client(rows);
        await SubscribedAsync(again);
        var asked = rig.Whole.Asked(A).Length;
        rig.Whole.HoldSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ahead = after.Copies.ReadAheadAsync(A);
        await Within(rig.Whole.SyncHeld.Task);
        var opening = after.GetMessagesAsync(A);
        await Task.Delay(50);
        Check(rig.Whole.Asked(A).Length == asked + 1, "the opening waits while the read ahead is out");
        rig.Whole.ReleaseSync();
        Check(await ahead == ReadAhead.Kept, "the read ahead is kept");
        var page = await opening;
        var syncs = rig.Whole.Asked(A)[asked..];
        Check(syncs is [{ HeldOnly: true }, { HeldOnly: null }] && page.Items[^1].Id == "a14", "then the opening asks its own: " + string.Join(",", syncs.Select(s => s.HeldOnly)));
        Check(await after.Copies.CheckAsync() is { Same: 1, Differ: 0 }, "history.verify finds no drift");
        again.Dispose();

        // A server below 34 would fill the conversation from its service: it is asked nothing.
        var (old, older, _) = rig.Client(rows, protocol: ProtocolVersion.HeldSync - 1);
        await SubscribedAsync(old);
        var askedB = rig.Whole.Asked(B).Length;
        Check(await older.Copies.ReadAheadAsync(B) == ReadAhead.NotSupported && rig.Whole.Asked(B).Length == askedB, "a server below 34 is asked nothing");
        Console.WriteLine("PASS An opening during a read ahead asks its own sync, and a server below 34 is never asked to read ahead");
    }
}
