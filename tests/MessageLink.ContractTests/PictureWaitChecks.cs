using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;
using static TestKit;

// "Not yet" against "gone": a picture is called gone only when its provider said so after handing its message out, and
// everything that decides that, the words a gone picture says, the cards asked for ahead and the disk cache's renewal.
internal static class PictureWaitChecks
{
    private static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException("Picture wait assertion failed: " + what); }

    public static async Task RunAsync()
    {
        HandedOut();
        Verdicts();
        ViewerRetries();
        GoogleCatchUpNames();
        await GoogleCardsAsync();
        await DiskRenewalAsync();
    }

    private static void GoogleCatchUpNames()
    {
        var boundary = DateTimeOffset.UtcNow.AddHours(-2);
        GoogleMessage Message(string id, int minutes, string text = "", bool picture = false, string chat = "c1") =>
            new(id, chat, "+15551234567", text, boundary.AddMinutes(minutes), "INCOMING_COMPLETE",
                Media: picture ? [new GoogleMedia(id + "-photo", "photo.jpg", "image/jpeg", 10, 100, 100)] : null);
        var page = new[]
        {
            Message("photo", 30, picture: true), Message("link", 20, "see HTTPS://example.com"), Message("chatter", 10, "on my way"),
            Message("elsewhere", 25, picture: true, chat: "c2"), Message("before", -5, picture: true),
        };
        Check(GoogleCaughtUp.Named("c1", page, boundary).SequenceEqual(["google-direct:photo", "google-direct:link"]), "after the boundary");
        Check(GoogleCaughtUp.Named("c1", page, null).SequenceEqual(["google-direct:photo", "google-direct:link", "google-direct:before"]), "boundary not reached");
        Check(GoogleCaughtUp.Named("c1", [Message("plain", 5, "hello")], boundary).Length == 0, "nothing to prepare");
        Console.WriteLine("PASS Google's catch-up names only its own conversation's messages after the boundary that hold a picture or a link");
    }

    private sealed class HeardNews : IMediaNewsListener
    {
        public readonly List<(string Chat, IReadOnlyList<string>? Ids)> Names = [];
        public void Heard(string chatId, IReadOnlyList<string>? messageIds) => Names.Add((chatId, messageIds));
    }

    private static void HandedOut()
    {
        var news = new MediaNews();
        var heard = new HeardNews();
        news.Listen(heard, null);
        // A read that began before its message was handed out learns nothing from it; one that began after does.
        var before = news.Sequence;
        news.Read("instagram:chat", ["m1", "m1", ""]);
        var after = news.Sequence;
        Check(!news.NamedBefore("instagram:chat", ["m1"], before) && news.NamedBefore("instagram:chat", ["m1"], after), "named before");
        Check(!news.NamedBefore("instagram:other", ["m1"], after) && !news.NamedBefore("instagram:chat", ["m2"], after), "named elsewhere");
        Check(news.NamedBefore("instagram:chat", ["m2", "m1"], after), "any of a set");
        Check(heard.Names.Count == 1 && heard.Names[0].Chat == "instagram:chat" && heard.Names[0].Ids!.SequenceEqual(["m1"]), "arrival names each message once");
        // A conversation read without saying which messages it held is heard, and names nothing.
        news.Read("google-direct:chat", null);
        Check(heard.Names.Count == 2 && heard.Names[1].Ids is null && !news.NamedBefore("google-direct:chat", ["m1"], news.Sequence), "unnamed read");
        news.Read("messenger:chat", ["m9"]);
        news.Forget();
        Check(!news.NamedBefore("messenger:chat", ["m9"], news.Sequence) && news.Count == 0, "forget all");
        // Bounded: the oldest names go first.
        for (var index = 0; index < 5000; index++) news.Read("google-direct:many", [index.ToString()]);
        Check(news.Count == 4096 && !news.NamedBefore("google-direct:many", ["0"], news.Sequence) &&
            news.NamedBefore("google-direct:many", ["4999"], news.Sequence), "bounded");
        // Each composition keeps its own: what one names, another has not heard.
        Check(!new MediaNews().NamedBefore("google-direct:many", ["4999"], long.MaxValue), "shared between compositions");
        Console.WriteLine("PASS a picture's message counts as handed out only for reads begun after it was named, per conversation, until forgotten");
        ServerFeed();
    }

    // What the window hears from its server, as the feed arrives and as its batches are applied.
    private static void ServerFeed()
    {
        var news = new MediaNews();
        var heard = new HeardNews();
        news.Listen(heard, null);
        RealtimeEvent Changed(string chat, params string[] ids) => new(RealtimeKind.MessageChanged, chat, ids);
        bool Named(string chat, string id) => news.NamedBefore(chat, [id], news.Sequence);
        var added = "messenger:account:" + new string('a', 32) + ":";
        var arrived = new RealtimeEvent[]
        {
            Changed("google-direct:a", "g1"), Changed("google-direct:a", "g2"), new(RealtimeKind.MessageChanged, "google-direct:b", ["r1"], ReceiptOnly: true),
            Changed("instagram:c", "i1"), Changed("messenger:d", "e1"), Changed(added + "e", "f1"),
        };
        foreach (var change in arrived) news.Observe(change);
        // A message counts from its own event, before any batch is applied; a receipt and Instagram's polled words never do.
        Check(Named("google-direct:a", "g1") && Named("messenger:d", "e1") && Named(added + "e", "f1"), "a message did not count as it arrived");
        Check(!Named("google-direct:b", "r1") && !Named("instagram:c", "i1"), "a receipt or Instagram's words counted");
        Check(heard.Names.Count == 0, "an arrival woke a picture before its batch was applied");

        // Its account's helper disconnecting ends what it handed out, and no other account's.
        news.Observe(new(RealtimeKind.Disconnected, Scope: "messenger:"));
        Check(!Named("messenger:d", "e1") && Named(added + "e", "f1") && Named("google-direct:a", "g1"), "a disconnect did not forget its own account alone");
        news.Observe(new(RealtimeKind.Connected, Scope: added));
        Check(!Named(added + "e", "f1") && Named("google-direct:a", "g1"), "a connection did not forget its own account alone");
        news.Observe(Changed("messenger:d", "e2"));
        news.Observe(new(RealtimeKind.AuthenticationRequired, Scope: "messenger:", SignInOnly: true));
        Check(!Named("messenger:d", "e2") && Named("google-direct:a", "g1"), "a refused sign-in did not forget its own account alone");

        // The batch the old session's messages arrived in, applied after the helper had gone: it wakes the waiting pictures
        // once per conversation, and brings back no name.
        news.Observe(new(RealtimeKind.Connected, Scope: "google-direct:"));
        news.Applied(new([.. arrived], false, new Dictionary<string, ChatSummary>()));
        Check(!Named("google-direct:a", "g1") && !Named("google-direct:a", "g2"), "a batch applied after its helper connected again brought back the last session's names");
        Check(heard.Names.Count == 4 && heard.Names.Single(name => name.Chat == "google-direct:a").Ids!.SequenceEqual(["g1", "g2"])
            && heard.Names.Single(name => name.Chat == "instagram:c").Ids is null, "each conversation was not woken once");

        // The window losing its server forgets nothing; a resync of the whole feed, as after a server restart, forgets all.
        news.Observe(Changed("google-direct:a", "g3"));
        news.Observe(new(RealtimeKind.Disconnected, ClientLink: true));
        Check(Named("google-direct:a", "g3"), "losing the server forgot what its helpers handed out");
        news.Observe(new(RealtimeKind.ResyncRequired));
        Check(news.Count == 0, "a resync of the whole feed kept names it may have missed the end of");
        Console.WriteLine("PASS the window counts a message as handed out from its own event, forgets an account's names as its helper's session ends or starts, and everything on a resync of the whole feed");
    }

    // The media viewer asks again for a "not yet" photo as the tile does, and logs one fixed line when it gives up.
    private static void ViewerRetries()
    {
        var unavailable = new InvalidOperationException("media_unavailable");
        foreach (var id in new[] { "instagram-media:x", "google-media:x", "messenger-media:x" })
        {
            for (var tries = 0; tries < MediaAnswers.NotYetDelays.Length; tries++)
                Check(MediaAnswers.ViewerRetryDelay(unavailable, id, tries) == MediaAnswers.NotYetDelays[tries], "waits the tile's delay " + tries + " " + id);
            Check(MediaAnswers.ViewerRetryDelay(unavailable, id, MediaAnswers.NotYetDelays.Length) is null, "then gives up " + id);
        }
        // Gone for good, failed or cancelled: shown at once.
        Check(MediaAnswers.ViewerRetryDelay(unavailable, "gvoice-media:x", 0) is null && MediaAnswers.ViewerRetryDelay(unavailable, "unknown:x", 0) is null, "a final provider never waits");
        Check(MediaAnswers.ViewerRetryDelay(new BackendException(BackendFailure.Forbidden, $"No."), "google-media:x", 0) is null
            && MediaAnswers.ViewerRetryDelay(new IOException("media_unavailable"), "google-media:x", 0) is null
            && MediaAnswers.ViewerRetryDelay(new OperationCanceledException(), "google-media:x", 0) is null, "only the not-yet answer waits");

        // The line holds the kind, the provider and the failure's kind and code word; a message of any other shape is
        // never in it.
        var line = MediaViewerFailure.Line(false, "google-media:x", unavailable, 0, null, 1234, 3);
        Check(line == "media viewer failed kind=photo provider=google error=InvalidOperationException failure=none code=media_unavailable bytes=0 size_kb=none ms=1234 tries=3", line);
        var backend = MediaViewerFailure.Line(true, "gvoice-media:x", new BackendException(BackendFailure.RateLimited, $"secret text"), 4096, 60L * 1024 * 1024, 7, 0);
        Check(backend == "media viewer failed kind=video provider=voice error=BackendException failure=RateLimited code=none bytes=4096 size_kb=61440 ms=7 tries=0", backend);
        Check(!MediaViewerFailure.Line(false, "google-media:x", new InvalidOperationException("secret detail C:\\a\\b.jpg"), 0, null, 0, 0).Contains("secret"), "no raw message");

        // The wiring: the viewer reads through the retry, and logs the line where it gives up.
        var viewer = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(AppSourceRoot(), "src", "MessageLink.App", "Views", "MediaViewer.xaml.cs")), "//[^\\r\\n]*", "");
        Check(viewer.Contains("await Retrying(() => App.Ports.MediaReader.ReadImageAsync(attachment, operation.Token))", StringComparison.Ordinal)
            && viewer.Contains("videoStream = await Retrying(async () =>", StringComparison.Ordinal)
            && viewer.Contains("MediaAnswers.ViewerRetryDelay(failure, attachment.Id, tries) is { } delay", StringComparison.Ordinal)
            && viewer.Contains("AppLog.Write(MessageLink.App.Services.MediaViewerFailure.Line(isVideo, attachment.Id, failure, received, attachment.Size,", StringComparison.Ordinal)
            && viewer.Contains("catch { try { received = output.Position; } catch (Exception) { } throw; }", StringComparison.Ordinal) && !viewer.Contains("received = (long)stream.Size", StringComparison.Ordinal)
            && viewer.IndexOf("MediaViewerFailure.Line(", StringComparison.Ordinal) < viewer.IndexOf("This media could not be opened", StringComparison.Ordinal),
            "the viewer does not retry a not-yet photo or log why it gave up");
        Console.WriteLine("PASS the media viewer waits the tile's delays for a not-yet photo and no other failure, and logs one fixed line with the provider, the failure kind and a code word, never a message");
    }

    private static void Verdicts()
    {
        // Every provider in ProviderMedia has a say here, so none falls back to "gone" by being missing.
        Check(ProviderMedia.All.All(provider => MediaAnswers.Covers(provider.Diagnostic)), "every provider covered");
        var unavailable = new InvalidOperationException("media_unavailable");
        foreach (var id in new[] { "instagram-media:x", "google-media:x", "messenger-media:x" })
        {
            Check(MediaAnswers.Judge(unavailable, id, evidence: false) == MediaAnswers.Verdict.NotYet, "not yet before handed out " + id);
            Check(MediaAnswers.Judge(unavailable, id, evidence: true) == MediaAnswers.Verdict.Gone, "gone after handed out " + id);
        }
        // Voice fetches by id whatever the session: its "unavailable" is final. Anything unknown too.
        Check(MediaAnswers.Judge(unavailable, "gvoice-media:x", false) == MediaAnswers.Verdict.Gone &&
            MediaAnswers.Judge(unavailable, "unknown:x", false) == MediaAnswers.Verdict.Gone, "final providers");
        // Connecting, renewing, and a sign-in that may only be a reconnect wait; other failures are failures.
        Check(MediaAnswers.Judge(new BackendException(BackendFailure.NotReady, $"Connecting."), "instagram-media:x", false) == MediaAnswers.Verdict.Waiting, "not ready");
        Check(MediaAnswers.Judge(new BackendException(BackendFailure.AuthenticationRequired, $"Signed out."), "instagram-media:x", false) == MediaAnswers.Verdict.Waiting &&
            MediaAnswers.WaitReason(new BackendException(BackendFailure.AuthenticationRequired, $"Signed out.")) == "signin", "sign-in");
        Check(MediaAnswers.WaitReason(new BackendException(BackendFailure.Unavailable, $"Renewing.") { Transient = true }) == "connecting", "transient");
        Check(MediaAnswers.Judge(new BackendException(BackendFailure.Forbidden, $"No."), "google-media:x", false) == MediaAnswers.Verdict.Failed &&
            MediaAnswers.Judge(new IOException("Invalid media chunk."), "google-media:x", false) == MediaAnswers.Verdict.Failed &&
            MediaAnswers.Judge(new InvalidOperationException("access_denied"), "google-media:x", true) == MediaAnswers.Verdict.Failed, "failures");
        // The gone words name the picture's own service, never Google Messages for everyone.
        Check(MediaAnswers.GoneText("instagram-media:x") == "This photo is no longer stored by Instagram." &&
            MediaAnswers.GoneText("messenger-media:x") == "This photo is no longer stored by Messenger." &&
            MediaAnswers.GoneText("google-media:x") == "This photo is no longer stored by Google Messages." &&
            MediaAnswers.GoneText("gvoice-media:x") == "This photo is no longer stored by Google Voice." &&
            MediaAnswers.GoneText(null) == "This photo is no longer available.", "gone words");
        Check(MediaAnswers.NotYetDelays.Length <= 3 && MediaAnswers.NotYetDelays.All(delay => delay >= TimeSpan.FromSeconds(3)), "few, spaced tries");
        Console.WriteLine("PASS unavailable is not yet before a picture's message is handed out and gone after, Voice's is final, reconnecting waits, and gone names its own service");
    }

    private static async Task GoogleCardsAsync()
    {
        GooglePerson Me() => new("+15550000000", "Me", true, "me");
        GooglePerson Person(string number, string? first = null) => new(number, first ?? number, false, "p-" + number, number, first);
        GoogleChat Chat(string id, bool group = false, bool hidden = false, params GooglePerson[] others) =>
            new(id, "Synthetic", [Me(), .. others], "", DateTimeOffset.UtcNow, true, group, Hidden: hidden);
        var known = Person("+15551234567", "Alex");
        var stranger = Person("+15557654321");
        Check(GoogleIncomingCards.Refusal(Chat("c", others: [known]), true, null) is null, "saved contact allowed");
        Check(GoogleIncomingCards.Refusal(Chat("c", others: [known]), false, true) == "off", "previews off");
        Check(GoogleIncomingCards.Refusal(null, true, true) == "unknown_chat", "unknown chat");
        Check(GoogleIncomingCards.Refusal(Chat("c", hidden: true, others: [known]), true, true) == "hidden", "hidden");
        Check(GoogleIncomingCards.Refusal(Chat("c", others: [Person("72975", "Bank")]), true, true) == "short_code", "short code even when written to");
        Check(GoogleIncomingCards.Refusal(Chat("c", others: [Person("GOOGLE", "Google")]), true, true) == "short_code", "named sender");
        Check(GoogleIncomingCards.Refusal(Chat("c", others: [stranger]), true, null) == "unknown_sender" &&
            GoogleIncomingCards.Refusal(Chat("c", others: [stranger]), true, false) == "unknown_sender" &&
            GoogleIncomingCards.Refusal(Chat("c", others: [stranger]), true, true) is null, "stranger only once written to");
        Check(GoogleIncomingCards.Refusal(Chat("g", group: true, others: [known, known with { Id = "+15559999999" }]), true, false) == "unknown_sender" &&
            GoogleIncomingCards.Refusal(Chat("g", group: true, others: [known, stranger]), true, true) is null, "groups need the user's own message");
        Check(GoogleIncomingCards.IsPersonNumber("+1 (555) 123-4567") && !GoogleIncomingCards.IsPersonNumber("1234567") &&
            !GoogleIncomingCards.IsPersonNumber("rbm:agent") && !GoogleIncomingCards.IsPersonNumber(""), "numbers");
        Check(GoogleIncomingCards.Written("OUTGOING_COMPLETE") && GoogleIncomingCards.Written("OUTGOING_FAILED_GENERIC") &&
            !GoogleIncomingCards.Written("OUTGOING_DRAFT") && !GoogleIncomingCards.Written("OUTGOING_SCHEDULED") && !GoogleIncomingCards.Written("INCOMING_COMPLETE"), "written");

        // Against the archive this PC keeps: the conversation must be on the list and not spam, and the user's own
        // message there is found among its newest.
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-cards-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var tokens = new Tokens();
            var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
            var archive = new GoogleArchive(new MessageArchive(Path.Combine(directory, "archive.db"), new Protector()));
            Check(await archive.LoadAsync(profile), "archive loads");
            archive.RememberChats(profile, [Chat("wrote", others: [stranger]), Chat("silent", others: [stranger]), Chat("spam", others: [known])]);
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            archive.RememberMessages(profile, [
                new("w1", "wrote", "+15550000000", "hello", at, "OUTGOING_COMPLETE"),
                new("w2", "wrote", stranger.Id, "https://example.com", at.AddMinutes(1), "INCOMING_COMPLETE"),
                new("s1", "silent", stranger.Id, "https://example.com", at, "INCOMING_COMPLETE"),
                new("s2", "silent", "+15550000000", "draft", at.AddMinutes(1), "OUTGOING_DRAFT")]);
            var spam = new Dictionary<string, bool> { ["google-direct:wrote"] = false, ["google-direct:silent"] = false, ["google-direct:spam"] = true };
            var cards = new GoogleIncomingCards(archive, tokens);
            // How the client's list shows the conversation travels with each request (IIncomingCards).
            Task<string?> Ask(string chat, bool previews) => cards.RefusalAsync(chat, previews, spam.TryGetValue(chat, out var value) ? value : null, default);
            Check(await Ask("google-direct:wrote", true) is null, "written to: asked");
            Check(await Ask("google-direct:silent", true) == "unknown_sender", "never written to: refused");
            Check(await Ask("google-direct:spam", true) == "spam", "spam refused");
            Check(await Ask("google-direct:unlisted", true) == "unknown_chat", "unlisted refused");
            Check(await Ask("messenger:wrote", true) == "unknown_chat", "other provider refused");
            Check(await Ask("google-direct:wrote", false) == "off", "off refused");
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
        Console.WriteLine("PASS a Google link's card is asked for ahead only with previews on, in a listed non-spam conversation, never from a short code, and only from a saved contact or where the user has written");
    }

    private static async Task DiskRenewalAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-renew-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cache = new MediaDiskCache(Path.Combine(directory, "media.db"), new Protector(), 1024 * 1024) { TouchDelay = TimeSpan.FromMilliseconds(200) };
            Check(!await cache.HoldsAsync("profile", "clip"), "nothing held before the file exists");
            await cache.WriteAsync("profile", "clip", [1, 2, 3], TimeSpan.FromDays(30));
            Check(await cache.HoldsAsync("profile", "clip") && !await cache.HoldsAsync("profile", "other") && !await cache.HoldsAsync("other", "clip"), "holds");
            // Two pictures about to expire: the one read with renewal outlives its first lifetime, the one read plainly
            // does not, and a short-lived marker is never renewed by a plain read.
            await cache.WriteAsync("profile", "seen", [4], TimeSpan.FromSeconds(1.5));
            await cache.WriteAsync("profile", "plain", [5], TimeSpan.FromSeconds(1.5));
            Check(await cache.ReadAsync("profile", "seen", renewFor: TimeSpan.FromDays(30)) is [4], "renewing read");
            Check(await cache.ReadAsync("profile", "plain") is [5], "plain read");
            // Past both lifetimes and the batched marks, which land after TouchDelay (2 s in the app).
            // Fixed: the entries' lifetimes and the batched marks are real time, and both have to pass before the reads.
            await Task.Delay(TimeSpan.FromSeconds(2));
            Check(await cache.ReadAsync("profile", "seen") is [4] && await cache.HoldsAsync("profile", "seen"), "renewed entry outlives its first lifetime");
            Check(await cache.ReadAsync("profile", "plain") is null && !await cache.HoldsAsync("profile", "plain"), "plain entry expires");
        }
        finally { try { Directory.Delete(directory, true); } catch { } }
        Console.WriteLine("PASS a picture read with renewal keeps its place in the disk cache past its first lifetime; a plain read and an expired entry do not; holding is asked without reading");
    }

    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-account");
    }
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
}
