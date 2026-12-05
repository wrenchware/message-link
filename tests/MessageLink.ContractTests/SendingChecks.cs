using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class SendingChecks
{
    public static async Task RunAsync()
    {
        await PhotoBatchConfirmationChecks.RunAsync();
        var count = 0;
        async Task Test(string name, Func<Task> action) { await action(); count++; Console.WriteLine("PASS " + name); }
        await Test("Authentication failure keeps the draft and explains renewal without sending", async () =>
        {
            var rejected = true;
            var sends = 0;
            var sender = new Sender
            {
                Permission = () => rejected
                    ? throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.AuthenticationRequired,$"Renew Google sign-in in Settings.")
                    : Task.FromResult(new SendPermission(true,$"")),
                Send = (id,_) => { sends++; return Task.FromResult(new SendReceipt(id,"pending")); }
            };
            using var outbox = new Outbox(sender);
            using var composer = new ComposerViewModel(sender,outbox) { IsLive=true };
            await composer.SelectAsync("c");
            composer.Text="Keep this draft";
            Check(composer.Status.Contains("Renew Google sign-in") && !composer.SendCommand.CanExecute(null));
            rejected=false;
            await composer.RefreshPermissionAsync();
            Check(composer.Text=="Keep this draft" && composer.SendCommand.CanExecute(null) && sends==0);
        });
        await Test("A provider still connecting keeps sending closed without an actionable notice", async () =>
        {
            var connecting = true;
            var sender = new Sender
            {
                Permission = () => Task.FromResult(connecting
                    ? new SendPermission(false, $"Waiting for Messenger to connect…", Pending: true)
                    : new SendPermission(false, $"Connect Messenger in Settings to send messages.")),
                Send = (id, _) => Task.FromResult(new SendReceipt(id, "pending"))
            };
            using var outbox = new Outbox(sender);
            using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
            await composer.SelectAsync("c");
            Check(composer.StatusIsAdvisory && !composer.SendCommand.CanExecute(null));
            connecting = false;
            await composer.RefreshPermissionAsync();
            Check(!composer.StatusIsAdvisory && composer.Status.Contains("Connect Messenger") && !composer.SendCommand.CanExecute(null));
        });
        await Test("Optimistic message is replaced by canonical ID, even if the event arrived first", async () =>
        {
            var ack = new TaskCompletionSource<SendReceipt>();
            var sender = new Sender { Send = (_, _) => ack.Task };
            using var outbox = new Outbox(sender);
            using var history = new ConversationViewModel(new Reader(), new());
            history.AttachOutbox(outbox); await history.OpenAsync(Chat("c"));
            bool? preserveSendAnchor = null;
            history.HistoryChanged += (_, preserve) => preserveSendAnchor = preserve;
            var sending = outbox.SendAsync("c", "message");
            Check(preserveSendAnchor == false);
            Check(history.Messages.Single().Status == "Sending…");
            await history.ApplyEventsAsync(sender, [new(RealtimeKind.MessageChanged, "c", ["canonical"])], false, default);
            ack.SetResult(new("c", "pending")); await sending;
            Check(history.Messages.Count == 1 && history.Messages[0].Message.Id == "canonical" && !outbox.HasUnsettled);
        });
        await Test("Unknown sends remain visible and cannot be restored as rejected drafts", async () =>
        {
            var sends = 0;
            using var outbox = new Outbox(new Sender { Send = (_, _) => { sends++; throw new SendException(true, $"Unknown"); } });
            await outbox.SendAsync("c", "message"); await outbox.ReconcileAsync();
            Check(sends == 1 && outbox.ForChat("c").Single().State == OutgoingState.Unknown && outbox.TakeRejected("c") is null);
        });
        await Test("An unknown send whose copy arrives is one message, and the outbox lets it go", async () =>
        {
            var sends = 0;
            using var outbox = new Outbox(new Sender { Send = (_, _) => { sends++; throw new SendException(true, $"Unknown"); } });
            using var history = new ConversationViewModel(new Reader(), new());
            history.AttachOutbox(outbox); await history.OpenAsync(Chat("c"));
            await outbox.SendAsync("c", "message");
            Check(outbox.ForChat("c").Single().State == OutgoingState.Unknown);
            await history.ApplyEventsAsync(new Sender(), [new(RealtimeKind.MessageChanged, "c", ["canonical"])], false, default);
            Check(history.Messages.Count == 1 && history.Messages[0].Message.Id == "canonical" && !outbox.HasUnsettled && sends == 1);
        });
        await Test("Confirmation keeps the realized outgoing row and stable own-message grouping", async () =>
        {
            var ack=new TaskCompletionSource<SendReceipt>();
            var sender=new Sender { Send=(_,_)=>ack.Task };
            using var outbox=new Outbox(sender);
            using var history=new ConversationViewModel(new Reader(),new());
            history.AttachOutbox(outbox); await history.OpenAsync(Chat("c"));
            var sending=outbox.SendAsync("c","message");
            var row=history.Messages.Single();
            ack.SetResult(new("c","pending")); await sending;
            Check(ReferenceEquals(row,history.Messages.Single()) && row.Message.Id=="canonical");
            var previous=Message("c");
            Check(ConversationReading.ContinuesGroup(previous with { Id="local", SenderId="local:self", Timestamp=previous.Timestamp.AddSeconds(1) },previous));
        });
        await Test("Attachment submission finishes while confirmation remains pending without resending", async () =>
        {
            var confirmation = new TaskCompletionSource<ChatMessage>();
            var sender = new Sender { Resolve = _ => confirmation.Task };
            using var outbox = new Outbox(sender);
            var sends = 0;
            var sending = outbox.SendOperationAsync("c", "GIF", _ => { sends++; return Task.FromResult(new SendReceipt("c", "pending")); }, waitForConfirmation: false);
            Check(sending.IsCompletedSuccessfully && outbox.ForChat("c").Single().State == OutgoingState.Pending && sends == 1);
            confirmation.SetResult(Message("c"));
            await sending;
            Check(!outbox.HasUnsettled && sends == 1);
        });
        await Test("A send awaiting confirmation keeps its ordinary sending status", async () =>
        {
            var confirmation = new TaskCompletionSource<ChatMessage>();
            var sender = new Sender { Resolve = _ => confirmation.Task };
            using var outbox = new Outbox(sender, []);
            using var history = new ConversationViewModel(new Reader(), new());
            history.AttachOutbox(outbox); await history.OpenAsync(Chat("c"));
            var sending = outbox.SendAsync("c", "hello");
            Check(outbox.ForChat("c").Single() is { State: OutgoingState.Pending });
            Check(history.Messages.Single() is { Status: "Sending…", AttentionText: "" });
            confirmation.SetResult(Message("c"));
            await sending;
            Check(!outbox.HasUnsettled);
        });
        await Test("A sent message is drawn at once and the states that follow it share one render", async () =>
        {
            // A render walks the whole loaded history and builds a row for every message in it, so a send that moves
            // through submitted, accepted and resolved must not run one per state. The first one cannot wait — that
            // is the message appearing — but the rest are decorations on a row already on screen.
            var confirmation = new TaskCompletionSource<ChatMessage>();
            var sender = new Sender { Resolve = _ => confirmation.Task };
            using var outbox = new Outbox(sender, []);
            using var history = new ConversationViewModel(new Reader(), new());
            history.AttachOutbox(outbox); await history.OpenAsync(Chat("c"));
            var renders = 0;
            history.HistoryChanged += (_, _) => renders++;
            var sending = outbox.SendAsync("c", "hello");
            // Drawn before anything is awaited, and with exactly one render, not one per state.
            Check(renders == 1 && history.Messages.Single() is { Status: "Sending…" });
            confirmation.SetResult(Message("c"));
            await sending;
            Check(renders <= 2);
            // The coalesced render still lands, and the row ends up settled rather than stuck mid-send.
            await Until(() => !outbox.HasUnsettled);
            Check(!outbox.HasUnsettled);
        });
        await Test("A send still unknown after its background checks reads Not confirmed yet and is never resent", async () =>
        {
            var sends = 0; var lookups = 0; var known = false;
            var sender = new Sender
            {
                Send = (id, _) => { sends++; return Task.FromResult(new SendReceipt(id, "pending")); },
                Resolve = chat => { Interlocked.Increment(ref lookups); return known ? Task.FromResult(Message(chat)) : throw new InvalidOperationException("Lookup unavailable"); },
            };
            using var outbox = new Outbox(sender, [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)], Quick.Lookup);
            using var history = new ConversationViewModel(new Reader(), new());
            history.AttachOutbox(outbox); await history.OpenAsync(Chat("c"));
            await outbox.SendAsync("c", "hello");
            await Until(() => outbox.ForChat("c").Single().State == OutgoingState.Unconfirmed, "the send to become unconfirmed");
            Check(outbox.ForChat("c").Single() is { State: OutgoingState.Unconfirmed } && sends == 1 && lookups == 6);
            // Six: a lookup that throws is "not yet" like any other, so the four quick lookups all run, then the two
            // follow-ups. The outbox knows at once; the row follows within the coalescing window: everything after the
            // message first appearing shares one render. See ConversationViewModel.OutboxChanged.
            await Until(() => history.Messages.Single().AttentionText == "Not confirmed yet");
            Check(history.Messages.Single() is { AttentionText: "Not confirmed yet", ReceiptStage: "sending" } row && row.Status.Contains("won't be sent twice"));
            // Check again (and realtime reconciliation) is a lookup: once the provider knows the message it settles.
            known = true;
            await outbox.ReconcileAsync("c");
            Check(!outbox.HasUnsettled && sends == 1);
        });
        await Test("A send left open when the app closes is explained after restart, looked up once and never resent", async () =>
        {
            var store = new MemoryState(); var tokens = new Profile("synthetic-profile");
            var sends = 0; var lookups = 0; var outcome = "missing";
            Sender NewSender() => new()
            {
                Send = (id, _) => { sends++; return Task.FromResult(new SendReceipt(id, "pending-1")); },
                Resolve = chat =>
                {
                    lookups++;
                    return outcome switch
                    {
                        "connecting" => throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.NotReady, $"Connecting"),
                        "known" => Task.FromResult(Message(chat)),
                        "lookup-broken" => throw new InvalidOperationException("Lookup unavailable"),
                        _ => throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, $"Not found"),
                    };
                },
            };
            // First session: the send is accepted but never confirmed before the app closes.
            outcome = "lookup-broken";
            using (var outbox = new Outbox(NewSender(), [TimeSpan.FromHours(1)], Quick.Lookup))
            using (var journal = new InterruptedSends(outbox, NewSender(), new PrivateState(store, tokens)))
            {
                await journal.LoadAsync();
                await outbox.SendAsync("c", "hello");
                // Fixed: nothing signals that the code under test decided to do nothing.
                await Task.Delay(50);
                Check(outbox.Unsettled.Count == 1 && sends == 1);
            }
            // Next launch: explained in the composer, looked up (never resent), kept while unknown, retried while
            // connecting.
            outcome = "connecting"; lookups = 0;
            using (var outbox = new Outbox(NewSender(), []))
            using (var journal = new InterruptedSends(outbox, NewSender(), new PrivateState(store, tokens)))
            using (var composer = new ComposerViewModel(NewSender(), outbox, interruptedSends: journal) { IsLive = true })
            {
                await composer.SelectAsync("c");
                await journal.CheckAsync();
                Check(journal.ForChat("c").Count == 1 && composer.HasInterruptedSend && composer.InterruptedSendText.Contains("wasn't confirmed") && lookups == 1);
                outcome = "missing";
                await journal.CheckAsync(); await journal.CheckAsync();
                Check(journal.ForChat("c").Count == 1 && lookups == 2 && sends == 1);
                await composer.DismissInterruptedSendCommand.ExecuteAsync(null);
                Check(!composer.HasInterruptedSend && journal.ForChat("c").Count == 0);
            }
            using (var outbox = new Outbox(NewSender(), []))
            using (var journal = new InterruptedSends(outbox, NewSender(), new PrivateState(store, tokens)))
            {
                await journal.LoadAsync();
                Check(journal.ForChat("c").Count == 0);
            }
            // A carried send the provider knows is dropped quietly.
            outcome = "lookup-broken";
            using (var outbox = new Outbox(NewSender(), [TimeSpan.FromHours(1)], Quick.Lookup))
            using (var journal = new InterruptedSends(outbox, NewSender(), new PrivateState(store, tokens)))
            {
                await journal.LoadAsync();
                await outbox.SendAsync("c", "again");
                // Fixed: nothing signals that the code under test decided to do nothing.
                await Task.Delay(50);
            }
            outcome = "known";
            using (var outbox = new Outbox(NewSender(), []))
            using (var journal = new InterruptedSends(outbox, NewSender(), new PrivateState(store, tokens)))
            {
                await journal.CheckAsync();
                Check(journal.ForChat("c").Count == 0 && sends == 2);
            }
        });
        await Test("Rejected sends can be restored without resending", async () =>
        {
            var sends = 0;
            using var outbox = new Outbox(new Sender { Send = (_, _) => { sends++; throw new SendException(false, $"Rejected"); } });
            await outbox.SendAsync("c", "message");
            Check(outbox.TakeRejected("c") == "message" && !outbox.HasUnsettled && sends == 1);
        });
        await Test("A refused send goes again from its row once per Retry, and its server record leaves the banner and the server", async () =>
        {
            // The sender reads the send's planned name as a server's proxy does; the server keeps its refusal under
            // that name.
            var sends = 0; var names = new List<string?>();
            var host = new UnsettledHost();
            using var outbox = new Outbox(new Sender { Send = (id, _) =>
            {
                sends++; names.Add(PlannedOperation.Take());
                return sends == 1 ? throw new SendException(false, $"Refused") : Task.FromResult(new SendReceipt(id, "pending"));
            } }, [], TimeSpan.FromMilliseconds(1));
            using var journal = new InterruptedSends(outbox, new Sender(), host: host);
            await outbox.SendAsync("c", "message");
            var row = outbox.ForChat("c").Single();
            var refused = names[0]!;
            Check(row.State == OutgoingState.Rejected && outbox.CanRetry(row.LocalId) && sends == 1 && outbox.MadeHere(refused) && !outbox.MadeHere("elsewhere"));
            // This PC draws its own refusal on the message; another device's stays in the banner.
            host.Rows = [new(refused, "c", null, UnsettledStates.Failed, DateTimeOffset.UtcNow), new("elsewhere", "c", null, UnsettledStates.Failed, DateTimeOffset.UtcNow)];
            await journal.RefreshServerAsync();
            Check(journal.ForChat("c").Select(send => send.OperationId).SequenceEqual(["elsewhere"]));
            await outbox.RetryAsync(row.LocalId);
            // Sent again under a new name, as the same row; the refusal's record is dismissed for every device.
            Check(sends == 2 && names[1] is { } again && again != refused && outbox.MadeHere(again));
            Check(host.Dismissed.SequenceEqual([refused]) && !outbox.CanRetry(row.LocalId) && outbox.Find(row.LocalId)?.State is null or OutgoingState.Pending);
            await outbox.RetryAsync(row.LocalId);
            Check(sends == 2);
        });
        await Test("A disposed record no longer follows the server's unsettled sends", async () =>
        {
            var host = new UnsettledHost { Rows = [new("elsewhere", "c", null, UnsettledStates.Failed, DateTimeOffset.UtcNow)] };
            using var outbox = new Outbox(new Sender());
            var journal = new InterruptedSends(outbox, new Sender(), host: host);
            var changed = 0;
            journal.Changed += (_, _) => changed++;
            host.RaiseChanged();
            Check(host.Reads == 1 && changed == 1);
            journal.Dispose();
            host.Rows = [];
            host.RaiseChanged();
            await Task.Yield();
            Check(host.Reads == 1 && changed == 1);
        });
        await Test("Removing a refused send settles its record; one refused before it reached the service has no Retry", async () =>
        {
            var host = new UnsettledHost(); string? name = null;
            using var outbox = new Outbox(new Sender { Send = (_, _) => { name = PlannedOperation.Take(); throw new SendException(false, $"Refused"); } }, [], TimeSpan.FromMilliseconds(1));
            using var journal = new InterruptedSends(outbox, new Sender(), host: host);
            await outbox.SendAsync("c", "message");
            var row = outbox.ForChat("c").Single();
            Check(outbox.DiscardRejected(row.LocalId) && host.Dismissed.SequenceEqual([name!]) && !outbox.CanRetry(row.LocalId));
            // Send later's sends are followed by their own engine: refused, they are not offered again from the row.
            await outbox.SendOperationAsync("c", "later", _ => throw new SendException(false, $"Refused"), true, retryable: false);
            Check(outbox.ForChat("c").Single() is { State: OutgoingState.Rejected } later && !outbox.CanRetry(later.LocalId));
        });
        await Test("Banner Dismiss leaves this PC's own records alone, and a settled refusal the server missed is dismissed at the next read", async () =>
        {
            var host = new UnsettledHost { Unreachable = true }; string? name = null;
            using var outbox = new Outbox(new Sender { Send = (_, _) => { name = PlannedOperation.Take(); throw new SendException(false, $"Refused"); } }, [], TimeSpan.FromMilliseconds(1));
            using var journal = new InterruptedSends(outbox, new Sender(), host: host);
            await outbox.SendAsync("c", "message");
            host.Rows = [new(name!, "c", null, UnsettledStates.Failed, DateTimeOffset.UtcNow), new("elsewhere", "c", null, UnsettledStates.Failed, DateTimeOffset.UtcNow)];
            await journal.RefreshServerAsync();
            // Removed while the server can't be reached: owed, not forgotten.
            Check(outbox.DiscardRejected(outbox.ForChat("c").Single().LocalId) && host.Dismissed.Count == 0);
            host.Unreachable = false;
            await journal.RefreshServerAsync();
            Check(host.Dismissed.SequenceEqual([name!]));
            // The banner's Dismiss takes only what it showed.
            host.Rows = [new("elsewhere", "c", null, UnsettledStates.Failed, DateTimeOffset.UtcNow), new(name!, "c", null, UnsettledStates.Unknown, DateTimeOffset.UtcNow)];
            await journal.RefreshServerAsync(); host.Dismissed.Clear();
            await journal.DismissAsync("c");
            Check(host.Dismissed.SequenceEqual(["elsewhere"]));
            await journal.DismissAsync("c", all: true);
            Check(host.Dismissed.SequenceEqual(["elsewhere", name!]));
        });
        await Test("A reset of renumbered conversations takes their refused sends and ends their Retry; Edit fills the message's own draft", async () =>
        {
            var refuse = true;
            var sender = new Sender { Send = (id, _) => refuse ? throw new SendException(false, $"Refused") : Task.FromResult(new SendReceipt(id, "pending")) };
            using var outbox = new Outbox(sender, [], TimeSpan.FromMilliseconds(1));
            await outbox.SendAsync("g", "to a number"); await outbox.SendAsync("m", "elsewhere");
            Check(outbox.ForgetRefused(id => id == "g") == 1 && outbox.ForChat("g").Count == 0 && outbox.CanRetry(outbox.ForChat("m").Single().LocalId));
            // Edit from a row of another conversation than the box's: the words wait in that conversation's draft, not
            // in this box.
            using var composer = new ComposerViewModel(sender, outbox);
            await composer.SelectAsync("a"); composer.Text = "typing here";
            Check(!composer.EditNotSent(outbox.ForChat("m").Single().LocalId) && composer.Text == "typing here" && outbox.ForChat("m").Count == 0);
            await composer.SelectAsync("m");
            Check(composer.Text == "elsewhere");
            await outbox.SendAsync("a", "back here");
            await composer.SelectAsync("a");
            Check(composer.EditNotSent(outbox.ForChat("a").Single().LocalId) && composer.Text == "typing here" + Environment.NewLine + "back here");
        });
        await Test("Drafts follow their chat; offline and whitespace disable Send", async () =>
        {
            var sender = new Sender(); using var outbox = new Outbox(sender); using var composer = new ComposerViewModel(sender, outbox);
            await composer.SelectAsync("a"); composer.Text = "draft a";
            Check(!composer.SendCommand.CanExecute(null));
            composer.IsLive = true; Check(composer.SendCommand.CanExecute(null));
            await composer.SelectAsync("b"); Check(composer.Text == ""); composer.Text = "draft b";
            await composer.SelectAsync("a"); Check(composer.Text == "draft a");
            composer.Text = " \n"; Check(!composer.SendCommand.CanExecute(null));
        });
        await Test("Enter while the send check runs sends once it allows; editing the text first cancels it", async () =>
        {
            var gate = new TaskCompletionSource<SendPermission>(); var sent = new List<string>();
            var sender = new Sender { Permission = () => gate.Task, Send = (id, text) => { sent.Add(text); return Task.FromResult(new SendReceipt(id, "pending")); } };
            using var outbox = new Outbox(sender); using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
            var selecting = composer.SelectAsync("c");
            composer.Text = "hello"; await composer.SendOrQueueAsync();
            Check(sent.Count == 0 && composer.IsChecking);
            gate.SetResult(new(true, $"")); await selecting;
            Check(sent.SequenceEqual(["hello"]) && composer.Text == "");
            gate = new();
            var refreshing = composer.RefreshPermissionAsync();
            composer.Text = "draft"; await composer.SendOrQueueAsync(); composer.Text = "draft, edited";
            gate.SetResult(new(true, $"")); await refreshing;
            Check(sent.Count == 1 && composer.Text == "draft, edited");
        });
        await Test("Enter while the send check runs keeps its reply: a reply changed, cancelled (even if chosen again) or chosen meanwhile sends nothing and keeps the draft until Enter again", async () =>
        {
            foreach (var change in new[] { "same", "switched", "cancelled", "reselected", "chosen" })
            {
                var gate = new TaskCompletionSource<SendPermission>(); var sent = new List<string>();
                var sender = new Sender { Permission = () => gate.Task, Send = (id, text) => { sent.Add(text); return Task.FromResult(new SendReceipt(id, "pending")); } };
                using var outbox = new Outbox(sender); using var composer = new ComposerViewModel(sender, outbox, sender) { IsLive = true };
                var selecting = composer.SelectAsync("c");
                composer.Text = "words";
                if (change != "chosen") Check(composer.SelectReply("c", "first", "First words"));
                await composer.SendOrQueueAsync();
                Check(sent.Count == 0 && sender.Replies.Count == 0 && composer.IsChecking);
                if (change == "switched" || change == "chosen") Check(composer.SelectReply("c", "second", "Second words"));
                if (change is "cancelled" or "reselected") composer.CancelReplyCommand.Execute(null);
                if (change == "reselected") Check(composer.SelectReply("c", "first", "First words"));
                gate.SetResult(new(true, $"")); await selecting;
                if (change == "same")
                    Check(sender.Replies.SequenceEqual([("first", "words")]) && sent.Count == 0 && composer.Text == "" && !composer.HasReply
                        && composer.Status != ComposerViewModel.QueuedReplyChangedStatus);
                else
                    Check(sender.Replies.Count == 0 && sent.Count == 0 && outbox.ForChat("c").Count == 0 && composer.Text == "words"
                        && composer.Status == ComposerViewModel.QueuedReplyChangedStatus && !composer.StatusIsAdvisory
                        && composer.HasReply == (change != "cancelled") && composer.ReplyPreview == (change switch { "cancelled" => "", "reselected" => "First words", _ => "Second words" }));
                if (change == "switched")
                {
                    // Enter again sends it once, with the reply now chosen, and the notice goes.
                    await composer.SendOrQueueAsync();
                    Check(sender.Replies.SequenceEqual([("second", "words")]) && composer.Text == "" && composer.Status != ComposerViewModel.QueuedReplyChangedStatus);
                }
            }
        });
        await Test("Helper calls: user actions wait ahead of background reads and a cancelled wait never blocks the queue", async () =>
        {
            var gate = new MessageLink.App.Services.Helpers.HelperCallGate();
            await gate.EnterAsync(false, default);
            var order = new List<string>();
            var background = gate.EnterAsync(false, default).ContinueWith(_ => { lock (order) order.Add("background"); }, TaskScheduler.Default);
            using var abandon = new CancellationTokenSource();
            var abandoned = gate.EnterAsync(true, abandon.Token);
            var send = gate.EnterAsync(true, default).ContinueWith(_ => { lock (order) order.Add("send"); }, TaskScheduler.Default);
            abandon.Cancel();
            Check(!gate.TryEnter());
            gate.Release(); await send;
            gate.Release(); await background;
            gate.Release();
            // The cancelled waiter finishes on the thread pool (RunContinuationsAsynchronously): wait for it rather
            // than read IsCanceled while it may still be running on a loaded machine.
            try { await abandoned; } catch (OperationCanceledException) { }
            Check(order.SequenceEqual(["send", "background"]) && abandoned.IsCanceled && gate.TryEnter());
        });
        await Test("Session clear cancels sends and discards late acknowledgements", async () =>
        {
            var ack = new TaskCompletionSource<SendReceipt>();
            using var outbox = new Outbox(new Sender { Send = (_, _) => ack.Task });
            var sending = outbox.SendAsync("c", "message"); outbox.Clear(); ack.SetResult(new("c", "p")); await sending;
            Check(!outbox.HasUnsettled);
        });
        await Test("Realtime edit and deletion replace and remove the existing row", async () =>
        {
            var sender = new Sender(); using var history = new ConversationViewModel(new Reader(), new());
            await history.OpenAsync(Chat("c"));
            await history.ApplyEventsAsync(sender, [new(RealtimeKind.MessageChanged, "c", ["canonical"])], false, default);
            Check(history.Messages.Count == 1);
            await history.ApplyEventsAsync(sender, [new(RealtimeKind.MessageDeleted, "c", ["canonical"])], false, default);
            Check(history.Messages.Count == 0);
        });
        Console.WriteLine($"{count} sending/realtime checks passed.");
    }
    // The line says which check: one can fail under a full run's load and pass alone eight times.
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Sending assertion failed at SendingChecks.cs:{line}");
    }
    private static ChatSummary Chat(string id) => new(id, "a", id, "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
    private static ChatMessage Message(string chatId) => new("canonical", chatId, "self", "You", DateTimeOffset.UtcNow, "1", "message", "text", true, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
    private sealed class MemoryState : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
    }
    private sealed class Profile(string value) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(value);
    }
    private sealed class Sender : IMessageSender, IMessageActions
    {
        public Func<Task<SendPermission>> Permission { get; init; } = () => Task.FromResult(new SendPermission(true,$""));
        public Func<string, Task<ChatMessage>> Resolve { get; init; } = id => Task.FromResult(Message(id));
        public Func<string, string, Task<SendReceipt>> Send { get; init; } = (id, _) => Task.FromResult(new SendReceipt(id, "pending"));
        public List<(string MessageId, string Text)> Replies { get; } = [];
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Permission();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => Send(chatId, text);
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Resolve(chatId);
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(new MessageActionOptions(true, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
        { Replies.Add((messageId, text)); return Task.FromResult(new SendReceipt(chatId, "pending")); }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class UnsettledHost : IServerUnsettledLink
    {
        public IReadOnlyList<SharedUnsettledSend> Rows { get; set; } = [];
        public List<string> Dismissed { get; } = [];
        public int Reads { get; private set; }
        public Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(CancellationToken cancellationToken = default) { Reads++; return Task.FromResult(Rows); }
        public event EventHandler? UnsettledChanged;
        public void RaiseChanged() => UnsettledChanged?.Invoke(this, EventArgs.Empty);
        public bool Unreachable { get; set; }
        public Task DismissUnsettledAsync(string operationId, CancellationToken cancellationToken = default)
        {
            if (Unreachable) return Task.FromException(new IOException("Server unavailable"));
            Dismissed.Add(operationId); return Task.CompletedTask;
        }
    }
    private sealed class Reader : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat("c")], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat(chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
