using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class IncomingPhotoChecks
{
    private static MessageAttachment Photo(string id) => new("Synthetic", "img", "image/png", 100, false, false, false, id, Width: 600, Height: 286);
    private static ChatMessage Message(string id, params MessageAttachment[] photos) => new(id, "synthetic-chat", "peer", "Synthetic peer",
        DateTimeOffset.UtcNow, id, "", "text", false, false, false, null, null, photos, [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private static AppliedBatch Batch(params RealtimeEvent[] events) => new(events, false, new Dictionary<string, ChatSummary>());
    private static RealtimeEvent Changed(string id, bool receipt = false) => new(RealtimeKind.MessageChanged, "synthetic-chat", [id], true, DateTimeOffset.UtcNow, ReceiptOnly: receipt);
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Incoming photo assertion failed."); }

    public static async Task RunAsync()
    {
        var peek = new Peek();
        peek.Rows["photo"] = Message("photo", Photo("ready"), Photo("preview") with { Availability = "preview" });
        peek.Rows["outgoing"] = Message("outgoing", Photo("outgoing")) with { IsOutgoing = true };
        peek.Rows["local:pending"] = Message("local:pending", Photo("local")) with { IsOutgoing = true };
        peek.Rows["hidden"] = Message("hidden", Photo("hidden")) with { IsHidden = true };
        peek.Rows["deleted"] = Message("deleted", Photo("deleted")) with { IsDeleted = true };
        peek.Rows["old"] = Message("old", Photo("old")) with { Timestamp = DateTimeOffset.UtcNow.AddDays(-1) };
        peek.Rows["other"] = Message("other", Photo("other")) with { ChatId = "different-chat" };
        peek.Rows["unsupported"] = Message("unsupported", Photo("manual") with { Availability = "manual" }, Photo("failed") with { Availability = "failed" },
            Photo("gif") with { IsGif = true }, Photo("sticker") with { IsSticker = true }, Photo("share") with { Link = "https://example.com" },
            Photo("play") with { Play = true }, Photo("audio") with { Type = "audio", MimeType = "audio/ogg" });
        var warmed = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var photos = new IncomingPhotos(peek, (photo, _) => { warmed.Add(photo.Id!); if (photo.Id == "last") done.TrySetResult(); return Task.CompletedTask; });
        photos.Offer(Batch(Changed("photo"), Changed("outgoing"), Changed("local:pending"), Changed("hidden"), Changed("deleted"), Changed("old"), Changed("other"), Changed("unsupported"), Changed("receipt", true),
            new(RealtimeKind.MessageChanged, "synthetic-chat", ["stale-event"], true, DateTimeOffset.UtcNow.AddDays(-1)), new(RealtimeKind.ResyncRequired)));
        peek.Rows["last"] = Message("last", Photo("last")); photos.Offer(Batch(Changed("last")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = photos.RunAsync(lifetime.Token); await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(warmed.SequenceEqual(["ready", "preview", "outgoing", "sticker", "share", "last"]) && !peek.Calls.Contains("receipt") && !peek.Calls.Contains("stale-event"));
        Console.WriteLine("PASS incoming and canonical outgoing photos, stickers and link cards warm before thread selection; local/hidden/deleted/old records, read receipts, GIFs and manual media cause no downloads");

        await StillsAndClipsAsync();
        await CardsPerProviderAsync();
        await PhoneLinkAsync();

        // A reel shared while the app was closed: old, and on Instagram as likely the user's own from the phone. Named
        // by a catch-up it is prepared anyway; its own later event, and one only remembered, are too. A reel card's
        // still is a picture even though it plays; a clip that is not a link is not.
        var caught = new Peek();
        caught.Rows["reel"] = Message("reel", Photo("reel") with { Link = "https://www.instagram.com/reel/synthetic/", Play = true }) with { Timestamp = DateTimeOffset.UtcNow.AddHours(-3) };
        caught.Rows["mine"] = Message("mine", Photo("mine")) with { IsOutgoing = true, Timestamp = DateTimeOffset.UtcNow.AddHours(-2) };
        caught.Rows["announced"] = Message("announced", Photo("announced")) with { Timestamp = DateTimeOffset.UtcNow.AddHours(-1) };
        caught.Rows["clip"] = Message("clip", Photo("clip") with { Play = true }) with { Timestamp = DateTimeOffset.UtcNow.AddHours(-1) };
        caught.Rows["plain-old"] = Message("plain-old", Photo("plain-old")) with { Timestamp = DateTimeOffset.UtcNow.AddHours(-1) };
        caught.Rows["after"] = Message("after", Photo("after"));
        var prepared = new List<string>();
        var caughtDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catching = new IncomingPhotos(caught, (photo, _) => { prepared.Add(photo.Id!); if (photo.Id == "after") caughtDone.TrySetResult(); return Task.CompletedTask; });
        catching.OfferCaughtUp("synthetic-chat", ["reel", "mine", "clip"]);
        catching.OfferCaughtUp("synthetic-chat", ["announced"], announced: true);
        Check(caught.Calls.Count == 0);
        catching.Offer(Batch(Changed("announced"), Changed("plain-old"), Changed("after")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = catching.RunAsync(lifetime.Token); await caughtDone.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(prepared.SequenceEqual(["reel", "mine", "announced", "after"]) && caught.Calls.Count(id => id == "announced") == 1);
        Console.WriteLine("PASS messages a catch-up names are prepared whatever their age or sender, reel cards included, and an announced one only once");

        // An encrypted Messenger share is only its words until the provider is asked for its card: asked once per
        // message, and only for Facebook or Instagram addresses, never for any other link someone sends.
        var words = new Peek();
        words.Rows["facebook"] = Message("facebook") with { Text = "look https://www.facebook.com/share/r/synthetic/." };
        words.Rows["instagram"] = Message("instagram") with { Text = "https://www.instagram.com/reel/synthetic/" };
        words.Rows["elsewhere"] = Message("elsewhere") with { Text = "https://example.com/reel/synthetic" };
        words.Rows["carded"] = Message("carded", Photo("carded") with { Link = "https://www.facebook.com/share/r/synthetic/" }) with { Text = "https://www.facebook.com/share/r/synthetic/" };
        // A card of words alone, as Messenger maps a share Facebook sent with no picture: no id, no source, a link.
        words.Rows["worded"] = Message("worded", Photo("worded") with { Id = null, MimeType = null, Link = "https://www.facebook.com/share/r/synthetic/" }) with { Text = "https://www.facebook.com/share/r/synthetic/" };
        words.Rows["end"] = Message("end", Photo("end"));
        var asked = new List<string>();
        var wordsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var carding = new IncomingPhotos(words, (photo, _) => { if (photo.Id == "end") wordsDone.TrySetResult(); return Task.CompletedTask; },
            requestCard: (chat, id, _) => { asked.Add(chat + "/" + id); return Task.CompletedTask; });
        carding.Offer(Batch(Changed("facebook"), Changed("instagram"), Changed("elsewhere"), Changed("carded"), Changed("worded"), Changed("facebook"), Changed("end")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = carding.RunAsync(lifetime.Token); await wordsDone.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(asked.SequenceEqual(["synthetic-chat/facebook", "synthetic-chat/instagram", "synthetic-chat/worded"]));
        Console.WriteLine("PASS a Facebook or Instagram address with no card, or a card of words alone, is asked for its card once; other links and pictured cards are not");

        var retried = new Peek { MissingFirst = 2 }; retried.Rows["late"] = Message("late", Photo("late"));
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new IncomingPhotos(retried, (_, _) => { arrived.TrySetResult(); return Task.CompletedTask; }, Quick.Timers);
        delayed.Offer(Batch(Changed("late")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = delayed.RunAsync(lifetime.Token); await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(retried.Calls.Count == 3);
        Console.WriteLine("PASS incoming photo lookup retries a late local record without history reads or provider lookups");

        var upgrades = new Peek(); upgrades.Rows["upgrade"] = Message("upgrade", Photo("upgrade") with { Availability = "preview" });
        var versions = new List<string?>();
        var upgraded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IncomingPhotos? updating = null;
        updating = new IncomingPhotos(upgrades, (photo, _) =>
        {
            versions.Add(photo.Availability);
            if (photo.Availability == "preview")
            {
                upgrades.Rows["upgrade"] = Message("upgrade", Photo("upgrade"));
                updating!.Offer(Batch(Changed("upgrade") with { IsNewMessage = false }));
            }
            else upgraded.TrySetResult();
            return Task.CompletedTask;
        });
        updating.Offer(Batch(Changed("upgrade")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = updating.RunAsync(lifetime.Token); await upgraded.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(versions.SequenceEqual(new string?[] { "preview", null }));
        Console.WriteLine("PASS incoming preview-to-full photo updates warm the final image even when the event is not a new message");

        var boundedPeek = new Peek(); foreach (var id in new[] { "dropped", "bad", "good" }) boundedPeek.Rows[id] = Message(id, Photo(id));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bounded = new IncomingPhotos(boundedPeek, (photo, _) => photo.Id == "bad" ? Task.FromException(new IOException("Synthetic failure")) : Finish(), capacity: 2);
        Task Finish() { completed.TrySetResult(); return Task.CompletedTask; }
        bounded.Offer(Batch(Changed("dropped"), Changed("bad"), Changed("good")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = bounded.RunAsync(lifetime.Token); await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(boundedPeek.Calls.SequenceEqual(["bad", "good"]));
        Console.WriteLine("PASS incoming photo backlog stays bounded and a failed download does not block the next arrival");

        var stopping = new Peek(); stopping.Rows["stop"] = Message("stop", Photo("stop"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        var cancellable = new IncomingPhotos(stopping, async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { cancelled = true; throw; }
        });
        cancellable.Offer(Batch(Changed("stop")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = cancellable.RunAsync(lifetime.Token); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Check(cancelled); Console.WriteLine("PASS shutting down cancels background photo work without opening a thread or sending a read marker");
    }

    // A video's still is a picture where its provider names one; a GIF clip prepares the still drawn under it (exactly
    // the record the conversation asks for) and keeps its bytes on disk through prepareClip; a plain video is never
    // fetched.
    private static async Task StillsAndClipsAsync()
    {
        var video = new MessageAttachment("Clip", "video", "video/mp4", 100, false, false, false, "video", "still:video", 640, 360);
        var bare = video with { Id = "bare", SourceUrl = "other:bare" };
        var gif = new MessageAttachment("GIF", "video", "video/mp4", 100, false, true, false, "gif-clip", "still:gif", 320, 240);
        var stillless = gif with { Id = "gif-no-still", SourceUrl = null };
        Func<MessageAttachment, bool> hasStill = a => a.SourceUrl?.StartsWith("still:", StringComparison.Ordinal) == true;
        Check(IncomingPhotos.Eligible(video, hasStill) && !IncomingPhotos.Eligible(video) && !IncomingPhotos.Eligible(bare, hasStill) &&
            !IncomingPhotos.Eligible(gif, hasStill) && IncomingPhotos.IsClip(gif) && !IncomingPhotos.IsClip(video));
        Check(IncomingPhotos.ClipStill(gif) == gif with { Id = "still:gif", Type = "img" } && IncomingPhotos.ClipStill(stillless) is null);
        Check(IncomingPhotos.KindOf(video) == "still" && IncomingPhotos.KindOf(IncomingPhotos.ClipStill(gif)!) == "still" &&
            IncomingPhotos.KindOf(Photo("p")) == "photo" && IncomingPhotos.KindOf(Photo("s") with { IsSticker = true }) == "sticker" &&
            IncomingPhotos.KindOf(Photo("c") with { Link = "https://example.com" }) == "card");

        var peek = new Peek();
        peek.Rows["media"] = Message("media", video, bare, gif, stillless);
        peek.Rows["end"] = Message("end", Photo("end"));
        var warmed = new List<string>();
        var clips = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var photos = new IncomingPhotos(peek, (photo, _) => { warmed.Add(photo.Id!); if (photo.Id == "end") done.TrySetResult(); return Task.CompletedTask; },
            hasStill: hasStill, prepareClip: (clip, _) => { clips.Add(clip.Id!); return Task.CompletedTask; });
        photos.Offer(Batch(Changed("media"), Changed("end")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = photos.RunAsync(lifetime.Token); await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(warmed.SequenceEqual(["video", "still:gif", "end"]) && clips.SequenceEqual(["gif-clip", "gif-no-still"]));

        // Without a clip preparer a GIF's still is still prepared, and nothing asks for the clip.
        var plain = new List<string>();
        var plainDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillsOnly = new IncomingPhotos(peek, (photo, _) => { plain.Add(photo.Id!); if (photo.Id == "end") plainDone.TrySetResult(); return Task.CompletedTask; });
        stillsOnly.Offer(Batch(Changed("media"), Changed("end")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = stillsOnly.RunAsync(lifetime.Token); await plainDone.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(plain.SequenceEqual(["still:gif", "end"]));
        Console.WriteLine("PASS incoming video stills are prepared where the provider names one; a GIF clip prepares the very still drawn under it and keeps its bytes ahead; plain videos are never fetched");
    }

    // Which messages a card is asked for is the caller's decision per provider: by default only a Facebook or Instagram
    // share (Messenger's encrypted conversations); with WantsAnyCard any web address with no card yet. Still
    // once per message, never for a message that already has a card or carries a photo.
    private static async Task CardsPerProviderAsync()
    {
        var any = Message("any") with { Text = "see https://example.com/page." };
        var none = Message("none") with { Text = "no address here, example.com" };
        var carded = Message("carded", Photo("card") with { Link = "https://example.com/page" }) with { Text = "https://example.com/page" };
        var pictured = Message("pictured", Photo("pictured")) with { Text = "https://example.com/photo" };
        Check(IncomingPhotos.WantsAnyCard(any) && !IncomingPhotos.WantsAnyCard(none) && !IncomingPhotos.WantsAnyCard(carded) && !IncomingPhotos.WantsCard(any));
        var peek = new Peek();
        foreach (var message in new[] { any, none, carded, pictured }) peek.Rows[message.Id] = message;
        peek.Rows["end"] = Message("end", Photo("end"));
        var asked = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var photos = new IncomingPhotos(peek, (photo, _) => { if (photo.Id == "end") done.TrySetResult(); return Task.CompletedTask; },
            requestCard: (_, id, _) => { asked.Add(id); return Task.CompletedTask; }, wantsCard: IncomingPhotos.WantsAnyCard);
        photos.Offer(Batch(Changed("any"), Changed("none"), Changed("carded"), Changed("pictured"), Changed("any"), Changed("end")));
        using (var lifetime = new CancellationTokenSource())
        {
            var running = photos.RunAsync(lifetime.Token); await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); lifetime.Cancel(); await running;
        }
        Check(asked.SequenceEqual(["any"]));
        Console.WriteLine("PASS a provider may ask cards for any link with no card yet, once per message, never for carded or pictured messages; the default stays Facebook and Instagram shares");
    }

    private static async Task PhoneLinkAsync()
    {
        var peek = new Peek();
        var phone = Message("phone-link") with { IsOutgoing = true, Text = "https://example.com/page" };
        peek.Rows[phone.Id] = phone;
        peek.Rows["local:link"] = phone with { Id = "local:link" };
        peek.Rows["old-link"] = phone with { Id = "old-link", Timestamp = DateTimeOffset.UtcNow.AddHours(-1) };
        var asked = new List<string>();
        var warmed = new List<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IncomingPhotos? photos = null;
        photos = new IncomingPhotos(peek, (photo, _) =>
        {
            warmed.Add(photo.Id!); ready.TrySetResult(); return Task.CompletedTask;
        }, requestCard: (_, id, _) =>
        {
            asked.Add(id);
            peek.Rows[id] = phone with { Attachments = [Photo("phone-card") with { Link = "https://example.com/page" }] };
            photos!.Offer(Batch(Changed(id) with { IsNewMessage = false }));
            return Task.CompletedTask;
        }, wantsCard: IncomingPhotos.WantsAnyCard);
        photos.Offer(Batch(Changed("local:link"), Changed("old-link"), Changed(phone.Id), Changed(phone.Id)));
        using var lifetime = new CancellationTokenSource();
        var running = photos.RunAsync(lifetime.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lifetime.Cancel(); await running;
        Check(asked.SequenceEqual([phone.Id]) && warmed.Count > 0 && warmed.All(id => id == "phone-card"));
        Console.WriteLine("PASS a link sent from the phone requests its card once and prepares the arriving picture without opening the thread; optimistic and old outgoing links are skipped");
    }

    private sealed class Peek : IMessagePeek
    {
        public readonly Dictionary<string, ChatMessage> Rows = [];
        public readonly List<string> Calls = [];
        public int MissingFirst;
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Calls.Add(messageId);
            return ValueTask.FromResult(Calls.Count <= MissingFirst ? null : Rows.GetValueOrDefault(messageId));
        }
    }
}
