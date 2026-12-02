using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The composer's attachment send (AttachmentSend): the three paths a staged set takes, where the words go, and what
// stops a set. A synthetic service records what reached it, in order; nothing here reaches a real one.
internal static class AttachmentSendChecks
{
    private const string Chat = "google-direct:attachment-send";

    public static async Task RunAsync()
    {
        await CaptionAsync();
        await OneByOneAsync();
        await AlbumAsync();
        await RefusedTextFirstAsync();
        await AtOnceAsync();
        await ConnectionChangedAsync();
        await FailedReadAfterPhotosAsync();
        await TakenForQuitAsync();
        await RefusedWordsAsync();
        await RefusedAsync();
        await UncertainCaptionAsync();
        await ChosenUnderAnotherAsync();
        await GateFirstAsync();
    }

    // Words queued with Enter from the composer's first callback wait on this send's gate, not the upload before (whose
    // gate may already be true): the gate exists before the send starts, and the send runs once.
    private static async Task GateFirstAsync()
    {
        var (service, tokens, view) = Setup();
        using var outbox = new Outbox(service, []);
        var sending = new AttachmentSend(service, tokens, outbox, service, _ => { }).Prepare(Chat, [await Picture(tokens, "a")], "", view);
        Task<bool>? tail = Task.FromResult(true);
        bool? first = null;
        view.Called = () => first ??= ReferenceEquals(tail, sending.Accepted) && !tail.IsCompleted;
        tail = sending.Accepted;
        var running = sending.RunAsync();
        Check(first == true);
        var again = false;
        try { _ = sending.RunAsync(); } catch (InvalidOperationException) { again = true; }
        Check(again && !await running && await sending.Accepted && service.Calls.SequenceEqual(["photo:a"]));
        Console.WriteLine("PASS Attachment send: words queued from the first moment of a send wait on that send, which runs once");
    }

    // One photo where the service takes a caption: the words go with it, out of the box as it is drawn.
    private static async Task CaptionAsync()
    {
        var (service, tokens, view) = Setup(captions: true);
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a")], "Synthetic words");
        Check(await sending.TextHandled && await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a+caption"]) && view.Events.SequenceEqual(["advise", "leaving", "drawn:a", "submitted:a", "advise"]));
        Console.WriteLine("PASS Attachment send: one photo where the service takes a caption carries the words, which leave the box as it is drawn");
    }

    // No album and no copy it can name: one at a time, each drawn as it goes, and the words after the last was
    // accepted.
    private static async Task OneByOneAsync()
    {
        var (service, tokens, view) = Setup();
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
        Check(await sending.TextHandled && await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a", "photo:b", "text:Synthetic words"]));
        Check(view.Events.SequenceEqual(["advise", "leaving", "drawn:a", "submitted:a", "drawn:b", "submitted:b", "advise"]) && !view.Events.Contains("returned"));
        Console.WriteLine("PASS Attachment send: photos with no album go one at a time, each drawn as it goes, and the words follow the last");
    }

    // Words that can't go as their own message are refused before the service is asked for an album, so a failed album
    // question never hides the reason to edit them.
    private static async Task RefusedTextFirstAsync()
    {
        var (service, tokens, view) = Setup(album: true);
        service.TextRefused = true;
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
        Check(!await sending.TextHandled && !await sending.Accepted);
        Check(service.AlbumQuestions == 0 && service.Calls.Count == 0 && view.Notices.Single().StartsWith("This network cannot send this text", StringComparison.Ordinal));
        Console.WriteLine("PASS Attachment send: words that can't go are refused before the service is asked for an album, and nothing is sent");
    }

    private static async Task AlbumAsync()
    {
        var (service, tokens, view) = Setup(album: true);
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b"), await Picture(tokens, "c")], "Synthetic words");
        Check(await sending.TextHandled && await sending.Accepted);
        Check(service.Calls.SequenceEqual(["album:a,b,c", "text:Synthetic words"]) && view.Events.Contains("drawn:a,b,c") && view.Events.Contains("submitted:a,b,c"));
        Console.WriteLine("PASS Attachment send: a service with an album gets the set as one message, in the order shown, and the words after it");
    }

    // A service that names each copy: every photo drawn when Send is pressed, sent one at a time, the words under them.
    private static async Task AtOnceAsync()
    {
        var (service, tokens, view) = Setup(atOnce: true);
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
        Check(await sending.TextHandled && await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a", "photo:b", "text:Synthetic words"]));
        Check(view.Events.Take(3).SequenceEqual(["advise", "drawn:a,b", "leaving"]) && view.Events.Count(e => e.StartsWith("drawn", StringComparison.Ordinal)) == 1);
        Console.WriteLine("PASS Attachment send: photos a service can name are all drawn at Send, go one at a time, and the words go last");
    }

    // The connection changed after the first photo went: the rest stay in the draft and the words come back unsent.
    private static async Task ConnectionChangedAsync()
    {
        foreach (var atOnce in new[] { false, true })
        {
            var (service, tokens, view) = Setup(atOnce: atOnce);
            service.AfterPhoto = index => { if (index == 0) tokens.Value = "synthetic-other-account"; };
            using var outbox = new Outbox(service, []);
            var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
            Check(!await sending.TextHandled && !await sending.Accepted, atOnce ? "at once" : "one by one");
            Check(service.Calls.SequenceEqual(["photo:a"]) && view.Events.Contains("submitted:a") && !view.Events.Contains("submitted:b") && !view.Events.Contains("submitted:a,b") &&
                view.Events.Count(e => e == "returned") == 1 && view.Notices.Any(n => n.StartsWith("Connection changed.", StringComparison.Ordinal)), atOnce ? "at once" : "one by one");
        }
        Console.WriteLine("PASS Attachment send: a connection that changes mid-set stops it before the next photo, and the words come back unsent");
    }

    // The account read after the last photo fails: the words after them were never let go, so they come back to the
    // box, withheld from the outbox, and the send ends instead of waiting on them forever. The photos are not sent
    // again.
    private static async Task FailedReadAfterPhotosAsync()
    {
        var (service, tokens, view) = Setup(atOnce: true);
        service.AfterPhoto = index => { if (index == 1) tokens.Broken = true; };
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
        var ended = Task.WhenAll(sending.TextHandled, sending.Accepted);
        Check(await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(2))) == ended, "the send ended");
        Check(!await sending.TextHandled && !await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a", "photo:b"]) && view.Events.Count(e => e == "returned") == 1 &&
            view.Notices.Any(n => n.StartsWith("The send didn't finish.", StringComparison.Ordinal)));
        await Until(() => !outbox.ForChat(Chat).Any(item => item.Text == "Synthetic words"), "the words left the outbox");
        Console.WriteLine("PASS Attachment send: a failed account read after photos drawn at once gives the words back unsent");
    }

    // Quitting takes words queued behind photos back to their draft (HeldSends, Outbox.TakeQueued) while the last photo goes;
    // the send then neither gives them back a second time (its account read failing) nor counts them as sent, which would clear
    // them from the draft again (the photos all accepted).
    private static async Task TakenForQuitAsync()
    {
        foreach (var broken in new[] { true, false })
        {
            var (service, tokens, view) = Setup(atOnce: true);
            using var outbox = new Outbox(service, []);
            var taken = 0;
            // At the account read after the photos, when the words are queued behind them.
            service.AfterPhoto = index => { if (index == 1) { tokens.Broken = broken; tokens.NextRead = () => taken = outbox.TakeQueued().Count; } };
            var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
            Check(!await sending.TextHandled && !await sending.Accepted && taken == 1, broken ? "read failed" : "read succeeded");
            Check(service.Calls.SequenceEqual(["photo:a", "photo:b"]) && !view.Events.Contains("returned"), broken ? "read failed" : "read succeeded");
        }
        Console.WriteLine("PASS Attachment send: words taken back to their draft for quitting are neither given back again nor counted as sent");
    }

    // The outbox is too full to hold the words behind photos drawn at once: they go back to the box, and the upload's
    // gate stays shut, so words queued behind it do not go ahead of them.
    private static async Task RefusedWordsAsync()
    {
        var (service, tokens, view) = Setup(atOnce: true);
        using var outbox = new Outbox(service, []);
        var never = new TaskCompletionSource<bool>();
        for (var i = 0; i < 98; i++) outbox.SendAfter("google-direct:other", "Synthetic waiting " + i, never.Task);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
        Check(!await sending.TextHandled && !await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a", "photo:b"]) && view.Events.Count(e => e == "returned") == 1, "the photos went and the words came back");
        Console.WriteLine("PASS Attachment send: words the outbox refuses behind photos drawn at once come back, and nothing queued behind them goes first");
    }

    private static async Task Until(Func<bool> ready, string what)
    {
        for (var until = DateTimeOffset.UtcNow.AddSeconds(2); DateTimeOffset.UtcNow < until; await Task.Delay(10))
            if (ready()) return;
        Check(ready(), what);
    }

    // A refused photo ends the set: it stays on its row with Retry, the rest stay in the draft, and the words come
    // back.
    private static async Task RefusedAsync()
    {
        var (service, tokens, view) = Setup();
        service.Fail = index => index == 0 ? new SendException(false, "Synthetic refusal") : null;
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a"), await Picture(tokens, "b")], "Synthetic words");
        Check(!await sending.TextHandled && !await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a"]) && view.Events.Contains("submitted:a") && view.Events.Count(e => e == "returned") == 1);
        Check(outbox.ForChat(Chat).Single() is { State: OutgoingState.Rejected });
        Console.WriteLine("PASS Attachment send: a refused photo stops the set on its row, and the words after it come back unsent");
    }

    // An uncertain photo with its caption is never sent again, and its caption is gone with it, not given back.
    private static async Task UncertainCaptionAsync()
    {
        var (service, tokens, view) = Setup(captions: true);
        service.Fail = _ => new SendException(true, "Synthetic lost answer");
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [await Picture(tokens, "a")], "Synthetic words");
        Check(await sending.TextHandled && !await sending.Accepted);
        Check(service.Calls.SequenceEqual(["photo:a+caption"]) && !view.Events.Contains("returned") && outbox.ForChat(Chat).Single() is { State: OutgoingState.Unknown });
        Console.WriteLine("PASS Attachment send: an uncertain photo is not sent again, and its caption goes with it");
    }

    // Chosen under another account: nothing is sent, and the words stay in the box.
    private static async Task ChosenUnderAnotherAsync()
    {
        var (service, tokens, view) = Setup();
        var chosen = await Picture(tokens, "a");
        tokens.Value = "synthetic-other-account";
        using var outbox = new Outbox(service, []);
        var sending = Send(service, tokens, outbox, view, [chosen], "Synthetic words");
        Check(!await sending.TextHandled && !await sending.Accepted);
        Check(service.Calls.Count == 0 && !view.Events.Contains("leaving") && view.Notices.Single().StartsWith("Connection changed. Remove these attachments", StringComparison.Ordinal));
        Console.WriteLine("PASS Attachment send: attachments chosen under another account send nothing");
    }

    private static (Service, Tokens, View) Setup(bool captions = false, bool album = false, bool atOnce = false) =>
        (new Service { Captions = captions, Album = album, AtOnce = atOnce }, new Tokens(), new View());

    private sealed record Sent(Task<bool> Accepted, Task<bool> TextHandled);

    // As the window does: the gate taken before the send starts.
    private static Sent Send(Service service, Tokens tokens, Outbox outbox, View view, StagedAttachment[] batch, string text)
    {
        var sending = new AttachmentSend(service, tokens, outbox, service, _ => { }).Prepare(Chat, batch, text, view);
        var accepted = sending.Accepted;
        return new(accepted, sending.RunAsync());
    }

    private static async Task<StagedAttachment> Picture(Tokens tokens, string id) =>
        new(id, [1, 2, 3], await NotificationIdentity.ProfileAsync(tokens), File: new AttachmentFile(id, "image/png", 3,
            _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]))));

    private sealed class Tokens : IAccessTokenStore
    {
        public string Value = "synthetic-account";
        public bool Broken;
        public Action? NextRead;
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default)
        {
            var next = NextRead; NextRead = null; next?.Invoke();
            return Broken ? ValueTask.FromException<string?>(new IOException("Synthetic unreadable account")) : ValueTask.FromResult<string?>(Value);
        }
    }

    private sealed class View : IAttachmentSendView
    {
        public List<string> Events { get; } = [];
        public List<string> Notices { get; } = [];
        public Action? Called;
        public void Notice(string text) { Called?.Invoke(); Notices.Add(text); }
        public void Advise(string text) { Called?.Invoke(); Events.Add("advise"); }
        public void Drawn(IReadOnlyCollection<string> ids) { Called?.Invoke(); Events.Add("drawn:" + string.Join(",", ids)); }
        public void Submitted(IReadOnlyCollection<string> ids) { Called?.Invoke(); Events.Add("submitted:" + string.Join(",", ids)); }
        public void TextLeaving() { Called?.Invoke(); Events.Add("leaving"); }
        public void TextReturned() { Called?.Invoke(); Events.Add("returned"); }
    }

    private sealed class Service : IMessageSender, IAttachmentBackend, IAttachmentBatchBackend
    {
        public bool Captions, Album, AtOnce;
        public bool TextRefused;
        public int AlbumQuestions;
        public Func<int, Exception?>? Fail;
        public Action<int>? AfterPhoto;
        public List<string> Calls { get; } = [];
        private int photos;

        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(!TextRefused, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Calls.Add("text:" + text);
            return Task.FromResult(new SendReceipt(chatId, "pending:text"));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.Unavailable, "Synthetic unresolved");

        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AttachmentCaptionSupport(Captions, null));
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
        {
            var index = photos++;
            Calls.Add("photo:" + file.Name + (caption is null ? "" : "+caption"));
            if (Fail?.Invoke(index) is { } failure) return Task.FromException<SendReceipt>(failure);
            AfterPhoto?.Invoke(index);
            return Task.FromResult(new SendReceipt(chatId, "pending:" + file.Name));
        }
        public bool CanSave(MessageAttachment attachment) => false;
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) { AlbumQuestions++; return Album; }
        public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default)
        {
            Calls.Add("album:" + string.Join(",", files.Select(file => file.Name)));
            return Task.FromResult(new SendReceipt(chatId, "pending:" + files[0].Name, files.Select(file => "pending:" + file.Name).ToArray()));
        }
        public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files) => AtOnce;
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Attachment send assertion failed at line {line}{(what is null ? "" : " (" + what + ")")}");
    }
}
