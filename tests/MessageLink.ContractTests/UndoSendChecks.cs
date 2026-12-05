using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Undo send: a composer's message waits on this PC for the chosen time before the provider is called. Undo takes it
// back whole, the words return to where they were typed, and nothing reaches the provider; once the wait ends it is
// sent once. Every send here goes to a counting fake.
internal static class UndoSendChecks
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(300);
    // The quick lookups after a receipt, 2, 4 and 6 s apart in the app, which each send here would otherwise sit
    // through.
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(RunOnUiAsync);
    }

    // Outbox is interface-thread owned. Without a synchronization context the hold's timer resumes on a pool thread
    // and removes holds while IsHolding enumerates its dictionary on the check's thread, and that unsupported
    // concurrent walk can yield a cleared/null key to IsHeld. The timer continuations and the assertions run on the
    // app's interface thread.
    private static async Task RunOnUiAsync()
    {
        await WaitsThenSendsOnceAsync();
        await UndoTakesItBackAsync();
        await ReleaseAndOffAsync();
        await ComposerAsync();
        await QuitReturnsToDraftsAsync();
    }

    private static async Task WaitsThenSendsOnceAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
        var ownerThread = Environment.CurrentManagedThreadId;
        var changedOnOwner = true;
        outbox.ItemChanged += (_, _) => changedOnOwner &= Environment.CurrentManagedThreadId == ownerThread;
        var owner = new object();
        var sending = outbox.SendAsync("messenger:1", "Held words", owner);
        var held = outbox.ForChat("messenger:1").Single();
        Check(held.State == OutgoingState.Held && outbox.IsHeld(held.LocalId) && sender.Sends == 0);
        // Fixed: the wait has to pass in real time to show nothing was sent during it.
        await Task.Delay(100);
        Check(sender.Sends == 0 && outbox.IsHolding);
        await sending;
        Check(sender.Sends == 1 && !outbox.IsHolding && !outbox.TryUndo(held.LocalId) && changedOnOwner);
        Console.WriteLine("PASS Undo send: a held message reaches no provider until its wait ends, then is sent once and cannot be taken back");
    }

    private static async Task UndoTakesItBackAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
        var owner = new object();
        Outbox.UndoneSend? undone = null;
        outbox.Undone += (_, value) => undone = value;
        var sending = outbox.SendOperationAsync("messenger:1", "Take this back", ct => sender.SendTextAsync("messenger:1", "Take this back", ct), true,
            replyToId: "quoted", holdFor: owner);
        var held = outbox.ForChat("messenger:1").Single();
        Check(outbox.TryUndo(held.LocalId));
        await sending;
        // Fixed: the wait has to pass in real time to show nothing was sent after it.
        await Task.Delay(Hold + TimeSpan.FromMilliseconds(100));
        Check(sender.Sends == 0 && outbox.ForChat("messenger:1").Count == 0 && !outbox.HasUnsettled);
        Check(undone is { } back && ReferenceEquals(back.Owner, owner) && back.Message.Text == "Take this back" && back.Message.ReplyToId == "quoted");
        Check(!outbox.TryUndo(held.LocalId));
        Console.WriteLine("PASS Undo send: Undo removes the held message, calls no provider and hands its words and reply to the composer that sent it");
    }

    private static async Task ReleaseAndOffAsync()
    {
        {
            // Quitting takes back what is held: it ends the wait as Undo does, and nothing is sent, then or later.
            var sender = new CountingSender();
            using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
            var owner = new object();
            var sending = outbox.SendAsync("messenger:1", "Held at quit", owner);
            var taken = outbox.TakeHeld();
            Check(taken.Count == 1 && taken[0].Message.Text == "Held at quit" && ReferenceEquals(taken[0].Owner, owner));
            await sending;
            // Fixed: the wait has to pass in real time to show nothing was sent after it.
            await Task.Delay(Hold + TimeSpan.FromMilliseconds(100));
            Check(sender.Sends == 0 && !outbox.IsHolding && !outbox.HasUnsettled && outbox.TakeHeld().Count == 0);
        }
        {
            // Words queued behind photos still uploading are taken back too: otherwise the end of a Windows session
            // during an upload leaves them in neither the conversation nor the draft. Taken, they are never sent,
            // even when the photos are then accepted.
            var sender = new CountingSender();
            using var outbox = new Outbox(sender, [], Step);
            var photos = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (_, accepted) = outbox.SendAfter("messenger:1", "Queued behind a photo", photos.Task);
            var taken = outbox.TakeQueued();
            Check(taken.Count == 1 && taken[0].Message.Text == "Queued behind a photo" && outbox.ForChat("messenger:1").Count == 0);
            photos.SetResult(true);
            Check(!await Within(accepted));
            // Fixed: nothing signals that a taken-back message was not sent after the photos were accepted.
            await Task.Delay(100);
            Check(sender.Sends == 0 && outbox.TakeQueued().Count == 0 && !outbox.HasUnsettled);
            // One already let go is not taken back: it is the provider's now.
            var ready = outbox.SendAfter("messenger:1", "Let go", Task.FromResult(true));
            Check(await Within(ready.Accepted) && outbox.TakeQueued().Count == 0 && sender.Sends == 1);
        }
        {
            // With no wait chosen, or with no composer asking (the console's sends), nothing waits.
            var sender = new CountingSender();
            using var off = new Outbox(sender, [], Step);
            await off.SendAsync("messenger:1", "At once", new object());
            using var console = new Outbox(sender, [], Step) { Hold = Hold };
            console.Submit("messenger:1", "Console words");
            Check(sender.Sends == 2 && !off.IsHolding && !console.IsHolding);
        }
        {
            // Signing out (Clear) during the wait sends nothing.
            var sender = new CountingSender();
            using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
            var sending = outbox.SendAsync("messenger:1", "Never sent", new object());
            outbox.Clear();
            await sending;
            // Fixed: the wait has to pass in real time to show nothing was sent after it.
            await Task.Delay(Hold);
            Check(sender.Sends == 0 && !outbox.HasUnsettled);
        }
        {
            // A send whose wait has ended is on its way: neither Undo nor quitting can take it back, and it is sent
            // once.
            var sender = new CountingSender { Block = new() };
            using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMilliseconds(50) };
            var sending = outbox.SendAsync("messenger:1", "Already going", new object());
            var local = outbox.ForChat("messenger:1").Single().LocalId;
            await Until(() => sender.Sends != 0, "the send to start");
            Check(sender.Sends == 1 && outbox.Find(local)?.State == OutgoingState.Sending);
            Check(!outbox.IsHeld(local) && !outbox.IsHolding && outbox.TakeHeld().Count == 0 && !outbox.TryUndo(local));
            Check(outbox.Find(local) is not null);
            sender.Block.SetResult(new("messenger:1", "pending-1"));
            await sending;
            Check(sender.Sends == 1);
        }
        Console.WriteLine("PASS Undo send: quitting takes a held message back unsent; no wait without the setting or for the console; signing out sends nothing; a send under way is never taken back");
    }

    // Undo send at quit: every held message goes back to its conversation's saved draft (HeldSends) — into the box of a
    // composer showing it, after anything typed since; to a conversation's saved draft, after what was saved there;
    // with its reply — and is written, so a launch after the quit finds it. Nothing reaches the provider.
    private static async Task QuitReturnsToDraftsAsync()
    {
        var sender = new CountingSender();
        var state = new PrivateState(new MemoryStore(), new Tokens());
        using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMinutes(5) };
        using (var earlier = new ComposerViewModel(sender, outbox, privateState: state))
        { await earlier.SelectAsync("messenger:3"); earlier.Text = "Saved before"; Check(await earlier.FlushDraftsAsync()); }

        using var main = new ComposerViewModel(sender, outbox, privateState: state) { IsLive = true };
        using var window = new ComposerViewModel(sender, outbox, privateState: state) { IsLive = true };
        await main.SelectAsync("messenger:1");
        main.Text = "First thought";
        var mainSending = main.SendCommand.ExecuteAsync(null);
        main.Text = "Typed meanwhile";
        await window.SelectAsync("messenger:2");
        window.Text = "Window words";
        var windowSending = window.SendCommand.ExecuteAsync(null);
        // Sent from somewhere no longer open (a closed window): the main composer takes it, adding to the saved draft.
        var orphan = outbox.SendAsync("messenger:3", "Orphan words", new object());
        var reply = outbox.SendOperationAsync("messenger:4", "Replied words", ct => sender.SendTextAsync("messenger:4", "Replied words", ct), true,
            replyToId: "quoted", holdFor: new object());
        Check(outbox.IsHolding && outbox.Unsettled.Count == 4 && sender.Sends == 0);

        var outcome = await HeldSends.ReturnToDraftsAsync(outbox, [main, window]);
        await Task.WhenAll(mainSending, windowSending, orphan, reply);
        Check(outcome == new HeldSends.Outcome(4, 4) && sender.Sends == 0 && !outbox.IsHolding && !outbox.HasUnsettled);
        Check(main.Text == "Typed meanwhile" + Environment.NewLine + "First thought" && window.Text == "Window words");
        Check(await HeldSends.ReturnToDraftsAsync(outbox, [main, window]) == new HeldSends.Outcome(0, 0));

        // What the next launch finds.
        using var next = new ComposerViewModel(sender, outbox, privateState: state);
        await next.SelectAsync("messenger:1"); Check(next.Text == "Typed meanwhile" + Environment.NewLine + "First thought");
        await next.SelectAsync("messenger:2"); Check(next.Text == "Window words");
        await next.SelectAsync("messenger:3"); Check(next.Text == "Saved before" + Environment.NewLine + "Orphan words");
        await next.SelectAsync("messenger:4"); Check(next.Text == "Replied words" && next.HasReply);
        // Fixed: nothing signals that nothing was sent while the drafts loaded.
        await Task.Delay(100);
        Check(sender.Sends == 0);
        Console.WriteLine("PASS Undo send: quitting puts each held message back in its conversation's saved draft, after what was there, with its reply, and sends nothing");
    }

    private static async Task ComposerAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMinutes(5) };
        using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
        await composer.SelectAsync("messenger:1");
        composer.Text = "First thought";
        var sending = composer.SendCommand.ExecuteAsync(null);
        Check(composer.Text == "" && outbox.ForChat("messenger:1").Single().State == OutgoingState.Held);
        composer.Text = "Typed meanwhile";
        Check(outbox.TryUndo(outbox.ForChat("messenger:1").Single().LocalId));
        await sending;
        // Back in the box, after what was typed meanwhile, as Restore puts a refused message back.
        Check(composer.Text == "Typed meanwhile" + Environment.NewLine + "First thought" && sender.Sends == 0);
        // Another composer's Undo is not this one's to take.
        using var other = new ComposerViewModel(sender, outbox) { IsLive = true };
        await other.SelectAsync("messenger:1");
        other.Text = "Other window";
        var otherSending = other.SendCommand.ExecuteAsync(null);
        Check(outbox.TryUndo(outbox.ForChat("messenger:1").Single().LocalId));
        await otherSending;
        Check(other.Text == "Other window" && composer.Text == "Typed meanwhile" + Environment.NewLine + "First thought");
        Console.WriteLine("PASS Undo send: the composer that sent a held message gets its words back after anything typed since, and no other composer does");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Undo send assertion failed at UndoSendChecks.cs:{line}"); }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-undo-send-token");
    }

    private sealed class MemoryStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.TryGetValue(key, out var value) ? value.ToArray() : null); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value.ToArray(); return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]); }
    }

    private sealed class CountingSender : IMessageSender
    {
        public int Sends;
        // A submission that has not come back yet, as a send still on the wire.
        public TaskCompletionSource<SendReceipt>? Block;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Sends++; return Block?.Task ?? Task.FromResult(new SendReceipt(chatId, "pending-" + Sends)); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.NotReady, $"Generated send is not known yet.");
    }
}
