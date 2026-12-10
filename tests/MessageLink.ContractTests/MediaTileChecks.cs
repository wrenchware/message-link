using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The media tile without a window (MediaTile): what a picture in a conversation, a collage, a gallery or a link card
// draws while it is asked for, waited for, not yet, gone, failed or drawn, and when it asks its service again. Run on
// the synthetic interface thread over a scripted picture source that answers each load and account check when the check
// says, and a MediaNews of each check's own. Time moves only on the shared manual clock.
internal static class MediaTileChecks
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        // Each under a second of real time: waits are advanced, never sat out.
        foreach (var check in new Func<Task>[] { LoadsAsync, RecentScopeAsync, StaleShowAsync, SlowPathAsync, HeldRecoveredAsync, ConnectingAsync,
            LaunchQuietAsync, FailuresAsync, NotYetAsync, GoneAsync, FinalGoneAsync, LinkCardsAsync, LinkThumbnailAsync, NewsDuringLoadAsync, KnownMissingDecodedAsync, NewsAsync, NewsWhileListeningAsync, RecoveryAsync,
            PendingAsync, PreviewUpgradeAndStage1SkipAsync, OwnPixelsAsync, HiddenAsync, SpinnerAfterHiddenAsync, GalleryOriginAsync, LaidOutEmptyAsync, UpdatesAsync })
        {
            var took = System.Diagnostics.Stopwatch.StartNew();
            await ui.InvokeAsync(check);
            Check(took.Elapsed < Second, $"{check.Method.Name} took {took.ElapsedMilliseconds} ms");
        }
        await ListenersWeakAsync(ui);
    }

    // Shown, asked once; nothing shows for a load under 300 ms, "Loading image" with a ring after, and the picture
    // fades in (it was not already decoded) with the status gone.
    private static async Task LoadsAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:a"));
        tile.Shown();
        var load = await rig.Source.StartAsync(1);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(299));
        await Settle();
        Check(!tile.State.StatusVisible || tile.State.StatusText is null, "no spinner before 300 ms");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.Until(tile, s => s is { StatusVisible: true, Ring: true, RingTurns: true, StatusText: "Loading image", Kind: MediaTileKind.Loading });
        load.Answer(new Pic("a"));
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false, RingTurns: false });
        Check(tile.Picture?.Name == "a" && rig.Drawn.SequenceEqual([("a", false)]) && rig.Source.Starts == 1 && rig.Log.Count == 0, "drawn once, faded");

        var quick = rig.Tile(Photo("google-media:b"));
        quick.Shown();
        (await rig.Source.StartAsync(2)).Answer(new Pic("b"));
        await rig.Until(quick, s => s.Kind == MediaTileKind.Picture);
        rig.Clock.Advance(Second);
        await Settle();
        Check(quick.State is { StatusVisible: false, RingTurns: false } && rig.Clock.Pending == 0, "a quick load shows no spinner");
        Console.WriteLine("PASS Media tile: shown asks once; a load under 300 ms shows nothing, a slower one Loading image with a ring, and the picture replaces it");
    }

    // A decoded copy held while the account was checked a moment ago is drawn at once, with no fade and no load. The
    // account is checked again after: unchanged, that is all; another account's cache takes it away and loads this
    // account's.
    private static async Task RecentScopeAsync()
    {
        var rig = new TileRig();
        var photo = Photo("google-media:held");
        rig.Source.Hold(photo, new Pic("held"));
        rig.Source.Recent = true;
        var check = rig.Source.HoldScope();
        var tile = rig.Tile(photo);
        tile.Shown();
        Check(tile.Picture?.Name == "held" && rig.Drawn.SequenceEqual([("held", true)]) && tile.State is { Kind: MediaTileKind.Picture, StatusVisible: false }, "drawn in the frame it appears");
        check.SetResult();
        await Settle();
        Check(tile.Picture?.Name == "held" && rig.Source.Starts == 0, "same account: kept, nothing read");

        var other = rig.Tile(photo);
        check = rig.Source.HoldScope();
        other.Shown();
        Check(other.Picture is not null, "drawn at once");
        rig.Source.Generation++;
        rig.Source.Forget(photo);
        check.SetResult();
        var load = await rig.Source.StartAsync(1);
        Check(other.Picture is null && rig.Drawn[^1] == (null, false), "another account's picture taken away");
        load.Answer(new Pic("mine"));
        await rig.Until(other, s => s.Kind == MediaTileKind.Picture);
        Check(other.Picture?.Name == "mine", "this account's picture");

        // WinUI raising Loaded again with no Unloaded between: the second show finds the picture drawn and starts
        // nothing, and the first show's check still takes another account's picture away.
        var again = Photo("google-media:twice");
        rig.Source.Hold(again, new Pic("theirs"));
        var twice = rig.Tile(again);
        check = rig.Source.HoldScope();
        twice.Shown();
        twice.Shown();
        Check(twice.Picture?.Name == "theirs" && rig.Source.Starts == 1, "drawn once, nothing read");
        rig.Source.Generation++;
        rig.Source.Forget(again);
        check.SetResult();
        load = await rig.Source.StartAsync(2);
        Check(twice.Picture is null && rig.Source.Starts == 2, "a repeated show leaves the first show's check to take it away");
        load.Answer(new Pic("ours"));
        await rig.Until(twice, s => s.Kind == MediaTileKind.Picture);
        Check(twice.Picture?.Name == "ours", "this account's picture after a repeated show");
        Console.WriteLine("PASS Media tile: a held copy under a recently checked account is drawn at once with no fade; a changed account takes it away and loads again, a repeated show included");
    }

    // The account not checked lately: checked first, then a held copy is drawn, or a load begins. A failed check is
    // ignored.
    private static async Task SlowPathAsync()
    {
        var rig = new TileRig();
        var photo = Photo("google-media:slow");
        rig.Source.Hold(photo, new Pic("slow"));
        var check = rig.Source.HoldScope();
        var tile = rig.Tile(photo);
        tile.Shown();
        Check(tile.Picture is null, "waits for the account");
        check.SetResult();
        await rig.Until(tile, s => s.Kind == MediaTileKind.Picture);
        Check(rig.Source.Starts == 0 && rig.Drawn.SequenceEqual([("slow", true)]), "held copy, no load");

        var failing = rig.Tile(photo);
        check = rig.Source.HoldScope();
        failing.Shown();
        check.SetException(new InvalidOperationException("scope"));
        var load = await rig.Source.StartAsync(1);
        Check(failing.Picture is null, "a failed check draws nothing it held and loads instead");
        load.Answer(new Pic("slow"));
        await rig.Until(failing, s => s.Kind == MediaTileKind.Picture);
        Console.WriteLine("PASS Media tile: with the account not checked lately it is checked first; a held copy is then drawn, and a failed check loads instead");
    }

    // The service connecting: the first try says nothing; later ones a ring with "Waiting for connection"; asked again
    // after 3, 6, 10, 10 and 10 s, then the ordinary failure with Retry, which asks at once. A sign-in renewal, and a
    // collage's tile, stay quiet throughout.
    private static async Task ConnectingAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("instagram-media:c"));
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Connecting());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Waiting);
        Check(tile.State is { StatusVisible: false, RetryVisible: false }, "first try quiet");
        Check(rig.Log.Count == 1 && rig.Log[0].StartsWith("media waiting provider=instagram reason=connecting ms=", StringComparison.Ordinal) &&
            rig.Log[0].EndsWith(" link=False", StringComparison.Ordinal), "media waiting once");
        var delays = new[] { 3, 6, 10, 10, 10 };
        for (var at = 0; at < delays.Length; at++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(delays[at]) - TimeSpan.FromMilliseconds(1));
            await Settle();
            Check(rig.Source.Starts == at + 1, $"not before {delays[at]} s");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            var load = await rig.Source.StartAsync(at + 2);
            await Settle();
            Check(tile.State is { Ring: true, RingTurns: true, StatusText: "Waiting for connection" } == (at > 0), $"ring after the first retry ({at})");
            load.Fail(Connecting());
            if (at < delays.Length - 1) await rig.Until(tile, s => s is { StatusVisible: true, StatusText: "Waiting for connection", RingTurns: true });
        }
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Failed, RetryVisible: true, StatusText: "This attachment couldn't be downloaded. Try again later.", Glyph: MediaTileGlyph.Warning, Faint: false });
        Check(rig.Log.Count == 2 && rig.Log[1].StartsWith("media failed provider=instagram reason=NotReady ms=", StringComparison.Ordinal), "one media waiting, then media failed");
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Settle();
        Check(rig.Source.Starts == 6, "no more tries by itself");
        tile.RetryClicked();
        var retried = await rig.Source.StartAsync(7);
        Check(tile.State.RetryVisible == false, "Retry hides while asking");
        retried.Fail(Connecting());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Waiting);
        Check(!tile.State.StatusVisible, "Retry starts the tries again: the first is quiet");
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        (await rig.Source.StartAsync(8)).Answer(new Pic("c"));
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false });
        Check(rig.Log[^1].StartsWith("media recovered provider=instagram was=connecting after_ms=", StringComparison.Ordinal), "recovered once");

        // Sign-in and a collage's tile: quiet on every try.
        foreach (var (quietTile, failure) in new[] { (rig.Tile(Photo("instagram-media:s")), SignIn()), (rig.Tile(Photo("instagram-media:q"), quiet: true), Connecting()) })
        {
            var first = rig.Source.Starts + 1;
            quietTile.Shown();
            for (var at = 0; at < 3; at++)
            {
                (await rig.Source.StartAsync(first + at)).Fail(failure);
                await rig.Until(quietTile, s => s.Kind == MediaTileKind.Waiting);
                Check(!quietTile.State.StatusVisible, "quiet");
                rig.Clock.Advance(TimeSpan.FromSeconds(10));
            }
            await rig.Source.StartAsync(first + 3);
        }
        Console.WriteLine("PASS Media tile: a connecting service is asked again after 3, 6, 10, 10 and 10 s, quiet on the first try and a ring after, then fails with Retry; sign-in and a collage stay quiet");
    }

    // Inside the launch's first 5 s a connecting wait stays quiet on every try.
    private static async Task LaunchQuietAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("instagram-media:l"), launched: rig.Clock.GetUtcNow());
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Connecting());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Waiting);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        (await rig.Source.StartAsync(2)).Fail(Connecting());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Waiting);
        Check(!tile.State.StatusVisible, "quiet inside the launch's 5 s");
        rig.Clock.Advance(TimeSpan.FromSeconds(6));
        (await rig.Source.StartAsync(3)).Fail(Connecting());
        await rig.Until(tile, s => s is { StatusVisible: true, StatusText: "Waiting for connection", RingTurns: true });
        Console.WriteLine("PASS Media tile: a connecting wait inside the launch's first 5 s shows no ring, and once they pass it does");
    }

    // Forbidden says it isn't available with no Retry; any other exception, or a cancellation the tile didn't make,
    // can't load with Retry (the cancellation writes no line).
    private static async Task FailuresAsync()
    {
        var rig = new TileRig();
        var forbidden = rig.Tile(Photo("messenger-media:f"));
        forbidden.Shown();
        (await rig.Source.StartAsync(1)).Fail(new BackendException(BackendFailure.Forbidden, $"synthetic"));
        await rig.Until(forbidden, s => s is { Kind: MediaTileKind.Failed, StatusText: "This attachment isn't available to download right now. Try again later.", RetryVisible: false, Glyph: MediaTileGlyph.Warning });
        Check(rig.Log.Single().StartsWith("media failed provider=messenger reason=Forbidden ms=", StringComparison.Ordinal), "forbidden line");

        var other = rig.Tile(Photo("messenger-media:o"));
        other.Shown();
        (await rig.Source.StartAsync(2)).Fail(new FormatException("synthetic"));
        await rig.Until(other, s => s is { Kind: MediaTileKind.Failed, StatusText: "This image couldn't load. Try again.", RetryVisible: true, Tooltip: "This image couldn't load. Try again." });
        Check(rig.Log[^1].StartsWith("media failed provider=messenger reason=FormatException ms=", StringComparison.Ordinal), "other line");

        var cancelled = rig.Tile(Photo("messenger-media:x"));
        cancelled.Shown();
        (await rig.Source.StartAsync(3)).Fail(new OperationCanceledException());
        await rig.Until(cancelled, s => s is { Kind: MediaTileKind.Failed, StatusText: "This image couldn't load. Try again.", RetryVisible: true });
        Check(rig.Log.Count == 2, "a cancellation writes no line");
        Console.WriteLine("PASS Media tile: Forbidden says it isn't available now with no Retry; another failure or a cancellation it didn't make offers Retry");
    }

    // Unavailable before its message was handed out: quiet, its tooltip saying it hasn't loaded, asked again after 3,
    // 10 and 30 s, then dormant (the faint gone glyph, the same words) but never gone; its message handed out brings it
    // back.
    private static async Task NotYetAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:n"));
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.NotYet);
        Check(tile.State is { StatusVisible: false, RetryVisible: false, Tooltip: MediaAnswers.NotYetText }, "quiet, tooltip only");
        Check(rig.Log.Single().StartsWith("media waiting provider=google reason=not_yet ms=", StringComparison.Ordinal), "not_yet once");
        var delays = new[] { 3, 10, 30 };
        for (var at = 0; at < delays.Length; at++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(delays[at]) - TimeSpan.FromMilliseconds(1));
            await Settle();
            Check(rig.Source.Starts == at + 1, $"not before {delays[at]} s");
            rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            var load = await rig.Source.StartAsync(at + 2);
            rig.Clock.Advance(Second);
            await Settle();
            Check(!tile.State.StatusVisible, "asks again silently: no spinner for a tile that has waited");
            load.Fail(Unavailable());
        }
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Dormant, StatusVisible: true, Glyph: MediaTileGlyph.Gone, Faint: true, StatusText: MediaAnswers.NotYetText, RetryVisible: false });
        Check(rig.Log.Count == 2 && rig.Log[1].Contains("reason=not_yet_dormant", StringComparison.Ordinal) && rig.GoneRaised == 0, "dormant, not gone");
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await Settle();
        Check(rig.Source.Starts == 4, "no more tries by itself");
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        (await rig.Source.StartAsync(5)).Answer(new Pic("n"));
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false });
        Check(rig.Log[^1].StartsWith("media recovered provider=google was=not_yet_dormant after_ms=", StringComparison.Ordinal), "recovered from dormant");

        // A dormant tile asked again writes its reasons again.
        rig.Message = "second";
        var again = rig.Tile(Photo("google-media:n2"));
        var start = rig.Source.Starts + 1;
        again.Shown();
        (await rig.Source.StartAsync(start)).Fail(Unavailable());
        foreach (var delay in delays)
        {
            await rig.Until(again, s => s.Kind == MediaTileKind.NotYet);
            rig.Clock.Advance(TimeSpan.FromSeconds(delay));
            (await rig.Source.StartAsync(++start)).Fail(Unavailable());
        }
        await rig.Until(again, s => s.Kind == MediaTileKind.Dormant);
        rig.News.Read(rig.Chat, null);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        (await rig.Source.StartAsync(++start)).Fail(Unavailable());
        await rig.Until(again, s => s.Kind == MediaTileKind.Dormant);
        var lines = rig.Log.Where(line => line.Contains("provider=google reason=not_yet", StringComparison.Ordinal)).Select(line => line.Contains("dormant", StringComparison.Ordinal)).ToArray();
        Check(lines.Skip(2).SequenceEqual([false, true, false, true]), "not_yet and not_yet_dormant again once asked again");
        Console.WriteLine("PASS Media tile: not yet waits quietly, asks again after 3, 10 and 30 s, then goes dormant without being gone, and its message handed out brings it back");
    }

    // Unavailable after its message was handed out: gone. The faint glyph and its service's words, no Retry, Gone raised once;
    // only its own message handed out again asks again.
    private static async Task GoneAsync()
    {
        var rig = new TileRig();
        rig.News.Read(rig.Chat, [rig.Message]);
        var tile = rig.Tile(Photo("messenger-media:g"));
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Gone, StatusVisible: true, Glyph: MediaTileGlyph.Gone, Faint: true, RetryVisible: false, StatusText: "This photo is no longer stored by Messenger." });
        Check(rig.GoneRaised == 1 && rig.Log.Single().StartsWith("media failed provider=messenger reason=media_unavailable ms=", StringComparison.Ordinal), "gone once, one line");
        rig.News.Read(rig.Chat, ["someone-else"]);
        rig.News.Read(rig.Chat, null);
        rig.News.Read(rig.Chat + "-other", [rig.Message]);
        await Settle();
        rig.Clock.Advance(Second);
        await Settle();
        Check(rig.Source.Starts == 1, "news naming none of its messages ignored");
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(399));
        await Settle();
        Check(rig.Source.Starts == 1, "400 ms first");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var again = await rig.Source.StartAsync(2);
        await Settle();
        Check(tile.State.StatusVisible && tile.State.Kind == MediaTileKind.Loading, "asks again silently, its words still shown");
        again.Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);
        Check(rig.GoneRaised == 1, "Gone at most once");
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        (await rig.Source.StartAsync(3)).Answer(new Pic("g"));
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false });
        Check(rig.Log[^1].StartsWith("media recovered provider=messenger was=gone after_ms=", StringComparison.Ordinal), "recovered from gone");
        Console.WriteLine("PASS Media tile: unavailable after its message was handed out is gone, with its service's words and no Retry, raised once, and asks again only for its own message");
    }

    // Google Voice's answer, and that for an id no service claims, is gone at once.
    private static async Task FinalGoneAsync()
    {
        var rig = new TileRig();
        var start = 0;
        foreach (var (id, words) in new[] { ("gvoice-media:v", "This photo is no longer stored by Google Voice."), ("elsewhere:u", "This photo is no longer available.") })
        {
            var tile = rig.Tile(Photo(id));
            tile.Shown();
            (await rig.Source.StartAsync(++start)).Fail(Unavailable());
            await rig.Until(tile, s => s is { Kind: MediaTileKind.Gone, Glyph: MediaTileGlyph.Gone, Faint: true } && s.StatusText == words);
        }
        Check(rig.GoneRaised == 2, "each raised");
        Console.WriteLine("PASS Media tile: Google Voice's unavailable, and one for an id no service claims, is gone with no evidence");
    }

    // A link card's gone picture folds it to its words and is remembered: a card built again for it is built folded,
    // asks nothing and raises nothing, until its message is handed out and the picture comes. A not-yet card keeps its
    // area open and its tooltip where it leads, and folds when dormant without being remembered.
    private static async Task LinkCardsAsync()
    {
        var rig = new TileRig();
        rig.News.Read(rig.Chat, [rig.Message]);
        var link = Link(rig.Unique("instagram-media:card"));
        var card = rig.Tile(link);
        Check(card.State is { LinkAreaOpen: true, Tooltip: "https://www.instagram.com/reel/abc/" }, "built open");
        card.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(card, s => s is { Kind: MediaTileKind.Gone, LinkAreaOpen: false, StatusVisible: false });
        Check(rig.GoneRaised == 1 && rig.Folded == 1, "gone, folded, row measured");

        var rebuilt = rig.Tile(link);
        Check(rebuilt.State is { Kind: MediaTileKind.Gone, LinkAreaOpen: false }, "built folded");
        rebuilt.Shown();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Settle();
        Check(rig.Source.Starts == 1 && rig.GoneRaised == 1, "asks nothing, raises nothing");
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await rig.Source.StartAsync(3);
        Check(rig.Source.Starts == 3, "each listening card asks again for its message");
        foreach (var load in rig.Source.Loads.Skip(1)) load.Answer(new Pic("card"));
        await rig.Until(rebuilt, s => s is { Kind: MediaTileKind.Picture, LinkAreaOpen: true });
        Check(rig.Tile(link).State.LinkAreaOpen, "forgotten once its picture came");

        // A card built folded that asks again and is still unavailable raises nothing: the card that found it gone did.
        var (startsBefore, raisedBefore) = (rig.Source.Starts, rig.GoneRaised);
        var lostLink = Link(rig.Unique("instagram-media:lost"));
        var lost = rig.Tile(lostLink);
        lost.Shown();
        (await rig.Source.StartAsync(startsBefore + 1)).Fail(Unavailable());
        await rig.Until(lost, s => s is { Kind: MediaTileKind.Gone, LinkAreaOpen: false });
        Check(rig.GoneRaised == raisedBefore + 1, "the first card raises Gone");
        var lostAgain = rig.Tile(lostLink);
        lostAgain.Shown();
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        // Both cards listen for the message, and each asks again.
        await rig.Source.StartAsync(startsBefore + 3);
        foreach (var load in rig.Source.Loads.Skip(startsBefore + 1)) load.Fail(Unavailable());
        await rig.Until(lostAgain, s => s is { Kind: MediaTileKind.Gone, LinkAreaOpen: false });
        Check(rig.GoneRaised == raisedBefore + 1 && rig.Source.Starts == startsBefore + 3, "a card built folded raises no Gone when still unavailable, nor the first again");

        // Not yet on a card.
        rig.Message = "card-unread";
        var (foldedBefore, goneBefore) = (rig.Folded, rig.GoneRaised);
        var waiting = rig.Tile(Link(rig.Unique("instagram-media:wait")));
        var start = rig.Source.Starts + 1;
        waiting.Shown();
        (await rig.Source.StartAsync(start)).Fail(Unavailable());
        await rig.Until(waiting, s => s.Kind == MediaTileKind.NotYet);
        Check(waiting.State is { LinkAreaOpen: true, StatusVisible: false, Tooltip: "https://www.instagram.com/reel/abc/" }, "area open, tooltip where it leads");
        foreach (var delay in new[] { 3, 10, 30 })
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(delay));
            (await rig.Source.StartAsync(++start)).Fail(Unavailable());
            await Settle();
        }
        await rig.Until(waiting, s => s is { Kind: MediaTileKind.Dormant, LinkAreaOpen: false, StatusVisible: false });
        Check(rig.Folded == foldedBefore + 1 && rig.GoneRaised == goneBefore && rig.Tile(waiting.Attachment).State.LinkAreaOpen, "dormant folds, not remembered");
        Console.WriteLine("PASS Media tile: a link card's gone picture folds and is remembered, a card built folded asks and raises nothing until its message comes, nor when it is still gone; a dormant card folds unremembered");
    }

    // The Links tab's square over a link preview's tile (SharedLinkPresentation.Thumbnail): empty while the picture is
    // only not there yet, the picture once drawn, and the link symbol once the tile stops asking by itself: dormant
    // after the not-yet tries at 3, 10 and 30 s, failed after five waits for a connection, or gone.
    private static async Task LinkThumbnailAsync()
    {
        static LinkThumbnail Square(MediaTile<Pic> tile) => SharedLinkPresentation.Thumbnail(tile.State.Kind);
        foreach (var kind in Enum.GetValues<MediaTileKind>())
            Check(SharedLinkPresentation.Thumbnail(kind) == kind switch
            {
                MediaTileKind.Picture => LinkThumbnail.Picture,
                MediaTileKind.Gone or MediaTileKind.Dormant or MediaTileKind.Failed => LinkThumbnail.LinkSymbol,
                _ => LinkThumbnail.Empty,
            }, $"square for {kind}");
        var rig = new TileRig();
        var start = 0;

        rig.Message = "thumbnail-unread";
        var notYet = rig.Tile(Link(rig.Unique("instagram-media:thumb-wait")));
        Check(Square(notYet) == LinkThumbnail.Empty, "empty before it is shown");
        notYet.Shown();
        await rig.Source.StartAsync(++start);
        Check(Square(notYet) == LinkThumbnail.Empty, "empty while loading");
        rig.Source.Loads[^1].Fail(Unavailable());
        await rig.Until(notYet, s => s.Kind == MediaTileKind.NotYet);
        Check(Square(notYet) == LinkThumbnail.Empty, "empty while not yet");
        foreach (var delay in new[] { 3, 10, 30 })
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(delay));
            (await rig.Source.StartAsync(++start)).Fail(Unavailable());
            await Settle();
        }
        await rig.Until(notYet, s => s.Kind == MediaTileKind.Dormant);
        Check(Square(notYet) == LinkThumbnail.LinkSymbol, "the link symbol once dormant");
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        (await rig.Source.StartAsync(++start)).Answer(new Pic("thumb"));
        await rig.Until(notYet, s => s.Kind == MediaTileKind.Picture);
        Check(Square(notYet) == LinkThumbnail.Picture && notYet.Picture?.Name == "thumb", "the picture once its message is handed out");

        var connecting = rig.Tile(Link(rig.Unique("instagram-media:thumb-connect")));
        connecting.Shown();
        (await rig.Source.StartAsync(++start)).Fail(Connecting());
        await rig.Until(connecting, s => s.Kind == MediaTileKind.Waiting);
        foreach (var delay in new[] { 3, 6, 10, 10, 10 })
        {
            Check(Square(connecting) == LinkThumbnail.Empty, "empty while waiting for a connection");
            rig.Clock.Advance(TimeSpan.FromSeconds(delay));
            (await rig.Source.StartAsync(++start)).Fail(Connecting());
            await Settle();
        }
        await rig.Until(connecting, s => s.Kind == MediaTileKind.Failed);
        Check(Square(connecting) == LinkThumbnail.LinkSymbol, "the link symbol after five waits");

        rig.Message = "thumbnail-read";
        rig.News.Read(rig.Chat, [rig.Message]);
        var gone = rig.Tile(Link(rig.Unique("instagram-media:thumb-gone")));
        gone.Shown();
        (await rig.Source.StartAsync(++start)).Fail(Unavailable());
        await rig.Until(gone, s => s.Kind == MediaTileKind.Gone);
        Check(Square(gone) == LinkThumbnail.LinkSymbol && Square(rig.Tile(gone.Attachment)) == LinkThumbnail.LinkSymbol,
            "gone, and a square built again for it starts with the link symbol");
        Console.WriteLine("PASS Media tile: a gallery's link thumbnail is empty while its picture is not there yet, the picture once drawn, and the link symbol once dormant, failed after five waits, or gone");
    }

    // News naming the picture's message while its last scheduled try is being read is kept for that read's answer: an
    // "unavailable" that began before the news asks again 400 ms later instead of leaving the tile dormant with nothing
    // to wake it, and that answer, after the message was handed out, is gone.
    private static async Task NewsDuringLoadAsync()
    {
        var rig = new TileRig();
        rig.Message = "late-message";
        var tile = rig.Tile(Photo("google-media:late"));
        tile.Shown();
        var start = 1;
        (await rig.Source.StartAsync(start)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.NotYet);
        foreach (var delay in new[] { 3, 10 })
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(delay));
            (await rig.Source.StartAsync(++start)).Fail(Unavailable());
            await Settle();
        }
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        var last = await rig.Source.StartAsync(++start);
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        Check(rig.Source.Starts == start, "news during a read asks nothing while it runs");
        last.Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Dormant);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(399));
        await Settle();
        Check(rig.Source.Starts == start, "400 ms first");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        (await rig.Source.StartAsync(++start)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);
        Check(rig.GoneRaised == 1, "gone, now that its message had been handed out");

        // A gone picture asking again (its message handed out anew) keeps news that comes during that read too; a read
        // naming none during it is not kept.
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        var refetch = await rig.Source.StartAsync(++start);
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        // Its message named during the read, the answer is no evidence either way (not yet, its tries spent: dormant)
        // until the read after it.
        refetch.Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Dormant);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        var kept = await rig.Source.StartAsync(++start);
        rig.News.Read(rig.Chat, null);
        await Settle();
        kept.Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Settle();
        Check(rig.Source.Starts == start, "a read naming none during a load asks nothing after it");
        Console.WriteLine("PASS Media tile: news for its message during a read, its last not-yet try or a gone picture's asking again, asks again after that read's answer; a read naming none does not");
    }

    // A link card built folded for a picture known gone draws the picture when the cache has decoded it since, and
    // opens.
    private static async Task KnownMissingDecodedAsync()
    {
        var rig = new TileRig();
        rig.News.Read(rig.Chat, [rig.Message]);
        var link = Link(rig.Unique("instagram-media:back"));
        var first = rig.Tile(link);
        first.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(first, s => s is { Kind: MediaTileKind.Gone, LinkAreaOpen: false });
        rig.Source.Hold(link, new Pic("back"));
        rig.Source.Recent = true;
        var rebuilt = rig.Tile(link);
        Check(rebuilt.State is { Kind: MediaTileKind.Gone, LinkAreaOpen: false }, "built folded");
        rebuilt.Shown();
        await rig.Until(rebuilt, s => s is { Kind: MediaTileKind.Picture, LinkAreaOpen: true });
        Check(rebuilt.Picture?.Name == "back" && rig.Source.Starts == 1 && rig.Tile(link).State.LinkAreaOpen, "drawn from the cache, nothing read, forgotten as missing");
        Console.WriteLine("PASS Media tile: a link card known gone draws its picture once the cache holds it, and is no longer remembered missing");
    }

    // News for a not-yet tile, naming its message or none, asks again 400 ms later and replaces the wait it had; news
    // during a load is ignored.
    private static async Task NewsAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:news"));
        tile.Shown();
        var load = await rig.Source.StartAsync(1);
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        load.Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.NotYet);
        rig.Clock.Advance(Second);
        await Settle();
        Check(rig.Source.Starts == 1, "news during a load ignored (and named after the read began: not yet)");
        rig.News.Read(rig.Chat, null);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        (await rig.Source.StartAsync(2)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);
        Check(rig.GoneRaised == 1, "named before the second read: gone");

        rig.Message = "fresh";
        var other = rig.Tile(Photo("google-media:news2"));
        other.Shown();
        (await rig.Source.StartAsync(3)).Fail(Unavailable());
        await rig.Until(other, s => s.Kind == MediaTileKind.NotYet);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        rig.News.Read(rig.Chat, ["fresh"]);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        var asked = await rig.Source.StartAsync(4);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await Settle();
        Check(rig.Source.Starts == 4, "the replaced 3 s wait does not ask as well");
        asked.Answer(new Pic("n"));
        await rig.Until(other, s => s.Kind == MediaTileKind.Picture);
        Console.WriteLine("PASS Media tile: news naming a not-yet tile's message or none asks again 400 ms later in place of its wait; news during a load is ignored");
    }

    // A provider's recovery asks again only for a shown tile that ended without a picture and isn't loading.
    private static async Task RecoveryAsync()
    {
        var rig = new TileRig();
        var failed = rig.Tile(Photo("google-media:r1"));
        failed.Shown();
        (await rig.Source.StartAsync(1)).Fail(new FormatException("synthetic"));
        await rig.Until(failed, s => s.Kind == MediaTileKind.Failed);
        var drawn = rig.Tile(Photo("google-media:r2"));
        drawn.Shown();
        (await rig.Source.StartAsync(2)).Answer(new Pic("r2"));
        await rig.Until(drawn, s => s.Kind == MediaTileKind.Picture);
        var busy = rig.Tile(Photo("google-media:r3"));
        busy.Shown();
        await rig.Source.StartAsync(3);
        var hidden = rig.Tile(Photo("google-media:r4"));
        hidden.Shown();
        (await rig.Source.StartAsync(4)).Fail(new FormatException("synthetic"));
        await rig.Until(hidden, s => s.Kind == MediaTileKind.Failed);
        hidden.Hidden();
        foreach (var tile in new[] { failed, drawn, busy, hidden }) tile.ProviderRecovered();
        await Settle();
        Check(rig.Source.Starts == 5 && rig.Source.Loads[4].Attachment.Id == "google-media:r1", "only the failed, shown tile asks");
        rig.Source.Loads[4].Answer(new Pic("r1"));
        await rig.Until(failed, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false, RetryVisible: false });
        Console.WriteLine("PASS Media tile: a provider's recovery asks again only for a shown tile needing a load, not one drawn, loading or hidden");
    }

    // The phone's own states: a ring over an empty tile while it fetches, a glyph for one somebody must act on, never a
    // ring over a drawn picture, and its state wins over every failure. Its download finishing reloads, the preview
    // giving way in place.
    private static async Task PendingAsync()
    {
        var rig = new TileRig();
        var preview = Photo("google-media:p") with { Availability = "preview" };
        var tile = rig.Tile(preview);
        tile.Shown();
        var load = await rig.Source.StartAsync(1);
        Check(tile.State is { StatusVisible: true, Ring: true, RingTurns: true, StatusText: "Getting the full-size photo from your phone", Kind: MediaTileKind.Pending }, "ring over an empty tile");
        rig.Clock.Advance(Second);
        await Settle();
        Check(tile.State.StatusText == "Getting the full-size photo from your phone", "no Loading image over the phone's state");
        load.Answer(new Pic("preview"));
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false, RingTurns: false, Tooltip: "Getting the full-size photo from your phone" });
        tile.Update(preview with { Availability = "downloading" });
        await Settle();
        Check(tile.State is { StatusVisible: false, RingTurns: false, Tooltip: "Your phone is still downloading this photo" } && rig.Source.Starts == 1, "no ring over a drawn picture");
        tile.Update(preview with { Id = "google-media:p-full", Availability = null });
        var full = await rig.Source.StartAsync(2);
        Check(rig.Log.Single() == "media upgraded in place provider=google", "upgraded in place, before the load");
        full.Answer(new Pic("full"));
        await rig.Until(tile, s => s.Tooltip is null && tile.Picture?.Name == "full");
        Check(rig.Drawn[^1] == ("full", false), "the full photo over the preview");

        var manual = rig.Tile(Photo("google-media:m") with { Availability = "manual" });
        manual.Shown();
        (await rig.Source.StartAsync(3)).Fail(new BackendException(BackendFailure.Forbidden, $"synthetic"));
        await rig.Until(manual, s => s is { Kind: MediaTileKind.Pending, Glyph: MediaTileGlyph.Download, Ring: false, RetryVisible: false, StatusText: "Auto-download is off on your phone. Download this photo in Google Messages on the phone." });
        var failed = rig.Tile(Photo("google-media:pf") with { Availability = "failed" });
        failed.Shown();
        (await rig.Source.StartAsync(4)).Fail(Unavailable());
        await rig.Until(failed, s => s is { Kind: MediaTileKind.Pending, Glyph: MediaTileGlyph.Warning, StatusText: "Your phone couldn't download this photo." });
        Check(rig.GoneRaised == 0 && rig.Log.Count == 1, "the phone's state wins over Forbidden and unavailable, with no line");
        Console.WriteLine("PASS Media tile: the phone's states ring over an empty tile or show their glyph, never ring over a drawn picture, win over failures, and its download reloads in place");
    }

    // Stage 1 ("downloading" without a preview URL) skips the futile read and shows the phone's pending ring; a
    // "downloading" photo that already carries a preview URL still loads. Stage 1 -> Stage 2A (same identity) starts
    // loading, Stage 2A -> Stage 2B (preview-to-preview under a new identity) reloads in place without dropping the
    // drawn preview or turning a ring over it, and Stage 2B -> Stage 3 upgrades to full size.
    private static async Task PreviewUpgradeAndStage1SkipAsync()
    {
        var rig = new TileRig();
        var stage1 = Photo("google-media:stage1") with { Availability = "downloading", SourceUrl = null };
        var tile = rig.Tile(stage1);
        tile.Shown();
        await Settle();
        Check(rig.Source.Starts == 0 && tile.State is { Kind: MediaTileKind.Pending, StatusVisible: true, Ring: true, RingTurns: true, StatusText: "Your phone is still downloading this photo" },
            "stage 1 without SourceUrl skips source.LoadAsync and shows pending state");
        tile.LaidOutEmpty();
        tile.ProviderRecovered();
        await Settle();
        Check(rig.Source.Starts == 0, "stage 1 stays idle on layout and provider recovery");

        // Stage 1 -> Stage 2A: inline preview hashes to the same identity (no ThumbnailMediaID yet).
        var stage2A = stage1 with { Availability = "preview", Width = 1200, Height = 900 };
        tile.Update(stage2A);
        var load2A = await rig.Source.StartAsync(1);
        load2A.Answer(new Pic("stage2a"));
        await rig.Until(tile, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false, RingTurns: false, Tooltip: "Getting the full-size photo from your phone" });
        Check(tile.Picture?.Name == "stage2a", "stage 2A drawn");

        // Stage 2A -> Stage 2B: crisp thumbnail under a new identity while still "preview".
        var stage2B = stage2A with { Id = "google-media:stage2b", SourceUrl = "google-preview:stage2b", Availability = "preview" };
        tile.Update(stage2B);
        var load2B = await rig.Source.StartAsync(2);
        Check(tile.Picture?.Name == "stage2a" && !tile.State.RingTurns && !tile.State.StatusVisible, "stage 2A stays drawn with no ring while stage 2B loads");
        Check(rig.Log.Contains("media preview upgraded in place provider=google"), "preview upgrade logged");
        load2B.Answer(new Pic("stage2b"));
        await Settle();
        Check(tile.Picture?.Name == "stage2b" && rig.Drawn[^1] == ("stage2b", false) && !tile.State.StatusVisible, "stage 2B drawn over stage 2A");

        // Stage 2B -> Stage 3: full-size arrival.
        var stage3 = stage2B with { Id = "google-media:stage3", Availability = null };
        tile.Update(stage3);
        var load3 = await rig.Source.StartAsync(3);
        Check(rig.Log.Contains("media upgraded in place provider=google"), "full-size upgrade logged");
        load3.Answer(new Pic("stage3"));
        await rig.Until(tile, s => s.Tooltip is null && tile.Picture?.Name == "stage3");

        // A "downloading" attachment that DOES carry a preview SourceUrl still loads normally.
        var downloadingWithPreview = rig.Tile(Photo("google-media:dl-preview") with { Availability = "downloading", SourceUrl = "google-preview:dl-preview" });
        downloadingWithPreview.Shown();
        (await rig.Source.StartAsync(4)).Answer(new Pic("dl-preview"));
        await rig.Until(downloadingWithPreview, s => s.Kind == MediaTileKind.Picture);

        // Own pixels still never reload on a preview-to-preview identity change.
        var own = rig.Tile(Photo("local:own-preview"));
        own.Shown();
        (await rig.Source.StartAsync(5)).Answer(new Pic("mine"));
        await rig.Until(own, s => s.Kind == MediaTileKind.Picture);
        own.Confirm(Photo("google-media:own-2a") with { Availability = "preview" });
        own.Update(Photo("google-media:own-2b") with { Availability = "preview", SourceUrl = "google-preview:own-2b" });
        await Settle();
        Check(rig.Source.Starts == 5 && own.Picture?.Name == "mine", "own pixels ignore preview-to-preview upgrade");
        Console.WriteLine("PASS Media tile: stage 1 without preview skips futile loads, stage 2A->2B preview upgrades in place over the drawn picture, and stage 2B->3 upgrades to full size");
    }

    // This PC's own send: its decoded pixels are kept through Confirm and every Update, put under each new identity,
    // with no load.
    private static async Task OwnPixelsAsync()
    {
        var rig = new TileRig();
        var sent = Photo("local:sent");
        var tile = rig.Tile(sent);
        tile.Shown();
        (await rig.Source.StartAsync(1)).Answer(new Pic("mine"));
        await rig.Until(tile, s => s.Kind == MediaTileKind.Picture);
        Check(!tile.OwnsPixels, "not ours until confirmed");
        var confirmed = Photo("google-media:sent") with { Availability = "preview" };
        tile.Confirm(confirmed);
        Check(tile.OwnsPixels && rig.Source.Held(confirmed)?.Name == "mine" && tile.State is { StatusVisible: false }, "confirmed: kept and put");
        var full = Photo("google-media:sent-full");
        tile.Update(full);
        tile.Update(full with { Width = 400, Height = 300 });
        await Settle();
        Check(rig.Source.Held(full)?.Name == "mine" && rig.Source.Held(full with { Width = 400, Height = 300 })?.Name == "mine" &&
            rig.Source.Starts == 1 && tile.Picture?.Name == "mine" && rig.Log.Count == 0 && !tile.State.StatusVisible, "every update put, nothing read");

        var empty = rig.Tile(Photo("local:empty"));
        empty.Shown();
        await rig.Source.StartAsync(2);
        empty.Confirm(Photo("google-media:empty"));
        await rig.Source.StartAsync(3);
        Check(!empty.OwnsPixels, "with nothing drawn, Confirm is an update (a changed identity asks again)");
        Console.WriteLine("PASS Media tile: our own send keeps its decoded pixels through Confirm and every Update, put under each identity, asking nothing");
    }

    // Hidden cancels the tile's load and every wait, takes the picture away and stops the ring; a load finishing
    // afterwards applies nothing. What it says stays.
    private static async Task HiddenAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:h"));
        tile.Shown();
        var load = await rig.Source.StartAsync(1);
        rig.Clock.Advance(Second);
        await rig.Until(tile, s => s.RingTurns);
        tile.Hidden();
        Check(load.Token.IsCancellationRequested && tile.State is { StatusVisible: true, RingTurns: false, StatusText: "Loading image" }, "load cancelled, ring stopped, words kept");

        rig.Source.ObserveCancellation = false;
        var late = rig.Tile(Photo("google-media:h2"));
        late.Shown();
        var shared = await rig.Source.StartAsync(2);
        late.Hidden();
        shared.Answer(new Pic("late"));
        await Settle();
        Check(late.Picture is null && rig.Drawn.Count == 0, "a shared decode's result is never drawn on a hidden tile");
        rig.Source.ObserveCancellation = true;

        var waiting = rig.Tile(Photo("google-media:h3"));
        waiting.Shown();
        (await rig.Source.StartAsync(3)).Fail(Unavailable());
        await rig.Until(waiting, s => s.Kind == MediaTileKind.NotYet);
        waiting.Hidden();
        rig.News.Read(rig.Chat, [rig.Message]);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Settle();
        Check(rig.Source.Starts == 3 && rig.Clock.Pending == 0, "no wait survives, news ignored while hidden");

        var drawn = rig.Tile(Photo("google-media:h4"));
        drawn.Shown();
        (await rig.Source.StartAsync(4)).Answer(new Pic("h4"));
        await rig.Until(drawn, s => s.Kind == MediaTileKind.Picture);
        drawn.Hidden();
        Check(drawn.Picture is null && rig.Drawn[^1] == (null, false), "picture taken away");
        Console.WriteLine("PASS Media tile: Hidden cancels its load and every wait, takes the picture away and stops the ring; a load finishing after it draws nothing");
    }

    // A gallery's tile is told its message after it is made; the evidence is read from it at the failure.
    private static async Task GalleryOriginAsync()
    {
        var rig = new TileRig();
        var origin = ((string Chat, IReadOnlyList<string> Messages)?)null;
        var tile = new MediaTile<Pic>(Photo("google-media:gal"), () => origin, rig.News, false, rig.Source, rig.Clock, rig.Clock.GetUtcNow().AddMinutes(-1), rig.Log.Add);
        tile.Gone += (_, _) => rig.GoneRaised++;
        rig.News.Read(rig.Chat, ["gallery-message"]);
        origin = (rig.Chat, ["gallery-message"]);
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);
        Check(rig.GoneRaised == 1, "gone by the origin set later");
        Console.WriteLine("PASS Media tile: a gallery's tile reads the origin set after it was made");
    }

    // Laid out empty: asks again only for a shown tile with nothing drawn, loading, waiting or said, and not not-yet or
    // gone.
    private static async Task LaidOutEmptyAsync()
    {
        // A fresh tile's status starts present (drawing nothing), so laid out while its first account check runs it
        // asks nothing.
        {
            var fresh = new TileRig();
            var first = fresh.Tile(Photo("google-media:e0"));
            var hold = fresh.Source.HoldScope();
            first.Shown();
            first.LaidOutEmpty();
            await Settle();
            Check(fresh.Source.Starts == 0, "the initial status holds a laid-out ask back");
            hold.SetResult();
            await fresh.Source.StartAsync(1);
        }
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:e"));
        tile.LaidOutEmpty();
        tile.Shown();
        var load = await rig.Source.StartAsync(1);
        tile.LaidOutEmpty();
        load.Answer(new Pic("e"));
        await rig.Until(tile, s => s.Kind == MediaTileKind.Picture);
        tile.Hidden();
        tile.LaidOutEmpty();
        await Settle();
        Check(rig.Source.Starts == 1, "hidden, or loading, or never said anything: no ask");
        rig.Source.Recent = false;
        var check = rig.Source.HoldScope();
        tile.Shown();
        Check(tile.Picture is null, "waiting for its account check");
        tile.LaidOutEmpty();
        await rig.Source.StartAsync(2);
        // The account check then ends and its own load takes over.
        check.SetResult();
        (await rig.Source.StartAsync(3)).Answer(new Pic("e"));
        await rig.Until(tile, s => s.Kind == MediaTileKind.Picture);

        var notYet = rig.Tile(Photo("google-media:e2"));
        notYet.Shown();
        (await rig.Source.StartAsync(4)).Fail(Unavailable());
        await rig.Until(notYet, s => s.Kind == MediaTileKind.NotYet);
        notYet.LaidOutEmpty();
        await Settle();
        Check(rig.Source.Starts == 4, "a not-yet tile isn't asked on every scroll");
        Console.WriteLine("PASS Media tile: laid out empty asks again only for a shown, quiet tile with nothing drawn, loading or waiting, never a not-yet one");
    }

    // An update while a load runs asks again only for a changed identity; one while nothing runs shows the phone's
    // state, and the phone finishing its download asks again.
    private static async Task UpdatesAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:u"));
        tile.Update(Photo("google-media:u0"));
        await Settle();
        Check(rig.Source.Starts == 0, "not shown: nothing asked");
        tile.Shown();
        var first = await rig.Source.StartAsync(1);
        tile.Update(Photo("google-media:u0") with { SourceUrl = "https://example.invalid/u" });
        await Settle();
        Check(rig.Source.Starts == 1, "same identity, a load running: no second ask");
        tile.Update(Photo("google-media:u1"));
        await rig.Source.StartAsync(2);
        Check(first.Token.IsCancellationRequested, "a changed identity asks again and cancels the old");

        // With nothing running, the phone's state shows; its download finishing asks again under the same source, and
        // with nothing drawn says nothing of an upgrade.
        var failed = rig.Tile(Photo("google-media:uf"));
        failed.Shown();
        (await rig.Source.StartAsync(3)).Fail(new FormatException("synthetic"));
        await rig.Until(failed, s => s.Kind == MediaTileKind.Failed);
        failed.Update(failed.Attachment with { Availability = "downloading" });
        Check(failed.State is { Kind: MediaTileKind.Pending, StatusVisible: true, Ring: true, RingTurns: true, StatusText: "Your phone is still downloading this photo" } && rig.Source.Starts == 3, "the phone's state, no ask");
        failed.Update(failed.Attachment with { Availability = null });
        (await rig.Source.StartAsync(4)).Answer(new Pic("uf"));
        await rig.Until(failed, s => s is { Kind: MediaTileKind.Picture, StatusVisible: false });
        failed.Update(failed.Attachment with { Availability = "preview" });
        Check(failed.State is { StatusVisible: false, Tooltip: "Getting the full-size photo from your phone" }, "over a picture, its words in the tooltip");
        failed.Update(failed.Attachment with { Availability = null });
        await rig.Source.StartAsync(5);
        Check(!rig.Log.Any(line => line.StartsWith("media upgraded", StringComparison.Ordinal)), "the same source is no upgrade");
        Console.WriteLine("PASS Media tile: an update asks again for a changed source with nothing drawn, for a changed identity even while loading, and when the phone finishes; with nothing running it shows the phone's state");
    }

    // A show still waiting on its account check when the tile was hidden and shown again leaves the newer show to
    // decide: it neither takes the newer picture away nor asks again. A hidden tile's check ending does nothing at all.
    private static async Task StaleShowAsync()
    {
        var rig = new TileRig();
        var photo = Photo("google-media:stale");
        rig.Source.Hold(photo, new Pic("old"));
        rig.Source.Recent = true;
        var first = rig.Source.HoldScope();
        var tile = rig.Tile(photo);
        tile.Shown();
        tile.Hidden();
        rig.Source.Generation++;
        rig.Source.Hold(photo, new Pic("new"));
        var second = rig.Source.HoldScope();
        tile.Shown();
        var third = rig.Source.HoldScope();
        first.SetResult();
        await Settle();
        Check(tile.Picture?.Name == "new" && rig.Source.Starts == 0 && rig.Drawn.SequenceEqual([("old", true), (null, false), ("new", true)]), "the older show yields");
        second.SetResult();
        await Settle();
        Check(tile.Picture?.Name == "new" && rig.Drawn.Count == 3, "the newer show's own check keeps it");
        third.SetResult();

        var hidden = rig.Tile(Photo("google-media:stale2"));
        rig.Source.Hold(hidden.Attachment, new Pic("h"));
        var check = rig.Source.HoldScope();
        hidden.Shown();
        hidden.Hidden();
        rig.Source.Generation++;
        check.SetResult();
        await Settle();
        Check(hidden.Picture is null && rig.Source.Starts == 0, "a hidden tile's account check ends with nothing done");
        Console.WriteLine("PASS Media tile: a show overtaken by a newer one, or by Hidden, does nothing when its account check ends");
    }

    // A held copy drawn for a tile that had waited ends its episode: media recovered, once.
    private static async Task HeldRecoveredAsync()
    {
        var rig = new TileRig();
        var photo = Photo("google-media:held-again");
        var tile = rig.Tile(photo);
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.NotYet);
        tile.Hidden();
        rig.Source.Hold(photo, new Pic("held"));
        rig.Source.Recent = true;
        tile.Shown();
        Check(tile.Picture?.Name == "held" && tile.State is { Kind: MediaTileKind.Picture, StatusVisible: false } && rig.Source.Starts == 1, "drawn from the cache");
        Check(rig.Log.Count == 2 && rig.Log[1].StartsWith("media recovered provider=google was=not_yet after_ms=", StringComparison.Ordinal), "recovered once");
        Console.WriteLine("PASS Media tile: a held copy drawn for a tile that had waited writes media recovered");
    }

    // News for a tile already listening: while it asks again, kept for that read's answer, which then asks again 400 ms
    // later in place of its 10 s wait (now handed out, still unavailable is gone); and a read naming none, once
    // accepted, replaces a not-yet tile's wait, which leaves nothing on the clock.
    private static async Task NewsWhileListeningAsync()
    {
        var rig = new TileRig();
        var tile = rig.Tile(Photo("google-media:listening"));
        tile.Shown();
        (await rig.Source.StartAsync(1)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.NotYet);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        var again = await rig.Source.StartAsync(2);
        rig.News.Read(rig.Chat, [rig.Message]);
        await Settle();
        Check(rig.Source.Starts == 2, "nothing asked during its load");
        again.Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.NotYet);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(399));
        await Settle();
        Check(rig.Source.Starts == 2, "400 ms first");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        (await rig.Source.StartAsync(3)).Fail(Unavailable());
        await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);

        rig.Message = "listening-unread";
        var unread = rig.Tile(Photo("google-media:listening-unread"));
        unread.Shown();
        (await rig.Source.StartAsync(4)).Fail(Unavailable());
        await rig.Until(unread, s => s.Kind == MediaTileKind.NotYet);
        rig.News.Read(rig.Chat, null);
        await Settle();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(400));
        var asked = await rig.Source.StartAsync(5);
        Check(rig.Clock.Pending == 0, "the superseded wait is gone");
        asked.Answer(new Pic("l"));
        await rig.Until(unread, s => s.Kind == MediaTileKind.Picture);
        Console.WriteLine("PASS Media tile: news for a listening tile during its read asks again after the read's answer, and accepted news replaces its wait outright");
    }

    // The slow-load delay ending just before Hidden cancels the load (a shared decode still running) turns no ring on.
    private static async Task SpinnerAfterHiddenAsync()
    {
        var rig = new TileRig();
        rig.Source.ObserveCancellation = false;
        var tile = rig.Tile(Photo("google-media:spin"));
        tile.Shown();
        var load = await rig.Source.StartAsync(1);
        // Fired off the interface thread, its continuation is queued behind this one, as a real timer's is.
        Task.Run(() => rig.Clock.Advance(Second)).Wait();
        tile.Hidden();
        await Settle();
        Check(tile.State is { RingTurns: false, StatusText: null }, "no Loading image on a hidden tile");
        load.Answer(new Pic("late"));
        await Settle();
        Check(tile.Picture is null, "nothing drawn");
        Console.WriteLine("PASS Media tile: a slow-load delay overtaken by Hidden turns no ring on");
    }

    // A tile listening for its message, never drawn again, is not kept alive by having listened.
    private static async Task ListenersWeakAsync(UiThread ui)
    {
        var rig = new TileRig();
        var held = await ui.Run(async () =>
        {
            var tile = rig.Tile(Photo("gvoice-media:weak"));
            tile.Shown();
            (await rig.Source.StartAsync(1)).Fail(Unavailable());
            await rig.Until(tile, s => s.Kind == MediaTileKind.Gone);
            // Its slow-load wait ends, so nothing on the clock refers to it.
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            return new WeakReference(tile);
        });
        Check(rig.News.Listeners == 1, "listening while gone");
        await ui.Drain();
        rig.Source.Loads.Clear();
        for (var at = 0; at < 5 && held.IsAlive; at++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Check(!held.IsAlive && rig.News.Listeners == 0, "collected, and no longer listening");
        Console.WriteLine("PASS Media tile: a gone tile listening for its message is collected once nothing draws it");
    }

    internal static MessageAttachment Photo(string id) => new("photo.jpg", "img", "image/jpeg", 10, false, false, false, Id: id);
    internal static MessageAttachment Link(string id) =>
        new("Shared link", "link", null, null, false, false, false, Id: id, Link: "https://www.instagram.com/reel/abc/");
    internal static Exception Connecting() => new BackendException(BackendFailure.NotReady, $"synthetic");
    internal static Exception SignIn() => new BackendException(BackendFailure.AuthenticationRequired, $"synthetic");
    internal static Exception Unavailable() => new InvalidOperationException("media_unavailable");

    // What has been queued runs, up to its next wait: for a check that nothing happens.
    internal static async Task Settle() { for (var at = 0; at < 20; at++) await Task.Yield(); }

    internal static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException("Media tile assertion failed: " + what); }
}

internal sealed record Pic(string Name);

// One check's tiles, source, clock, log and media news, under a conversation prefix of its own (link pictures known missing
// are remembered across tiles by id: MissingLinkPictures).
internal sealed class TileRig
{
    private static int made;
    public readonly ManualClock Clock = new();
    public readonly MediaNews News = new();
    public readonly ScriptedPictures Source;
    public readonly List<string> Log = [];
    public readonly List<(string? Name, bool Decoded)> Drawn = [];
    public readonly string Prefix;
    public string Chat => Prefix + "chat";
    public string Message = "photo-message";
    public int GoneRaised, Folded;

    public TileRig(string? prefix = null)
    {
        Prefix = prefix ?? $"tilecheck-{Interlocked.Increment(ref made)}:";
        Source = new(News);
    }

    public string Unique(string id) => id + "-" + Prefix.TrimEnd(':');

    public MediaTile<Pic> Tile(MessageAttachment attachment, bool quiet = false, DateTimeOffset? launched = null)
    {
        var message = Message;
        var tile = new MediaTile<Pic>(attachment, () => (Chat, [message]), News, quiet, Source, Clock, launched ?? Clock.GetUtcNow().AddMinutes(-1), Log.Add);
        tile.PictureChanged += (picture, decoded) => Drawn.Add((picture?.Name, decoded));
        tile.Gone += (_, _) => GoneRaised++;
        tile.LinkFolded += (_, _) => Folded++;
        return tile;
    }

    // The tile's state through its Changed, with the harness's patience: what the check waits on when it has answered
    // something.
    public async Task Until(MediaTile<Pic> tile, Func<MediaTileState, bool> wanted, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (wanted(tile.State)) return;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look(object? sender, EventArgs e) { if (wanted(tile.State)) reached.TrySetResult(); }
        tile.Changed += Look;
        try
        {
            await Within(reached.Task);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException($"Media tile state not reached (line {line}): {tile.State}");
        }
        finally { tile.Changed -= Look; }
    }
}

// The decoded-picture cache as a check scripts it: held copies by identity, every load counted and answered when the
// check says, and the account check completed at once or when the check says.
internal sealed class ScriptedPictures(MediaNews news) : IPictureSource<Pic>
{
    private readonly record struct Key(string? Id, string? Source, string? Availability, double? Width, double? Height);
    private static Key Identity(MessageAttachment a) => new(a.Id, a.SourceUrl, a.Availability, a.Width, a.Height);
    private readonly Dictionary<Key, Pic> held = [];
    private readonly List<TaskCompletionSource<ScriptedPictureLoad>> started = [];
    private TaskCompletionSource? scope;

    public readonly List<ScriptedPictureLoad> Loads = [];
    public int Starts { get; private set; }
    public bool Recent { get; set; }
    public int Generation { get; set; }
    public bool ScopeRecentlyChecked => Recent;
    // A load the tile cancels throws at once, as the app's cache does; off, its answer still arrives (a shared decode).
    public bool ObserveCancellation { get; set; } = true;
    public Action<ScriptedPictureLoad>? OnStart { get; set; }

    public void Hold(MessageAttachment attachment, Pic picture) => held[Identity(attachment)] = picture;
    public void Forget(MessageAttachment attachment) => held.Remove(Identity(attachment));
    public Pic? Held(MessageAttachment attachment) => held.GetValueOrDefault(Identity(attachment));
    public void ForgetAll() => held.Clear();

    // The next account check waits for the check to complete it.
    public TaskCompletionSource HoldScope() => scope = new();

    public bool TryGet(MessageAttachment attachment, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out Pic picture) =>
        held.TryGetValue(Identity(attachment), out picture);
    public void Put(MessageAttachment attachment, Pic picture) => held[Identity(attachment)] = picture;

    public Task CheckScopeAsync(CancellationToken token)
    {
        var waiting = scope;
        scope = null;
        return waiting?.Task ?? Task.CompletedTask;
    }

    public Task<Pic> LoadAsync(MessageAttachment attachment, CancellationToken token)
    {
        var load = new ScriptedPictureLoad(attachment, token, news.Sequence);
        Loads.Add(load);
        Starts++;
        OnStart?.Invoke(load);
        Signal(Starts).TrySetResult(load);
        if (ObserveCancellation) return load.Task.WaitAsync(token);
        return load.Task;
    }

    // The tile's nth load, once it has started.
    public async Task<ScriptedPictureLoad> StartAsync(int number, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var signal = Signal(number);
        try { return await Within(signal.Task); }
        catch (TimeoutException) { throw new InvalidOperationException($"Media tile load {number} did not start (line {line}); {Starts} started"); }
    }

    private TaskCompletionSource<ScriptedPictureLoad> Signal(int number)
    {
        while (started.Count < number) started.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
        return started[number - 1];
    }
}

internal sealed class ScriptedPictureLoad(MessageAttachment attachment, CancellationToken token, long sequence)
{
    // Answered on the interface thread, the tile goes on at once: what it does next is decided before the answer
    // returns.
    private readonly TaskCompletionSource<Pic> answer = new();
    public MessageAttachment Attachment { get; } = attachment;
    public CancellationToken Token { get; } = token;
    // The media news' Sequence when it began, which the tile took too.
    public long Sequence { get; } = sequence;
    public Task<Pic> Task => answer.Task;
    public bool Answered => answer.Task.IsCompleted;
    public void Answer(Pic picture) => answer.TrySetResult(picture);
    public void Fail(Exception failure) => answer.TrySetException(failure);
}
