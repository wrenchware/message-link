using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using static MediaTileChecks;

// Interleavings nobody wrote down: a tile driven through seeded random shows, hides, updates, confirmations, news, a
// helper connecting again, recoveries, Retry clicks, laid-out passes, every kind of answer, account changes and clock
// jumps, with the invariants held after every step. The guard against asking a service in a loop is the model of which
// steps may start a load: one start at most per step that can start one, and the tile's one wait (each connection and
// not-yet try at its own delay within its budget, or accepted news 400 ms on) may start one only once its moment has
// passed, and only once. MESSAGELINK_TILE_SEEDS runs more seeds (3 by default), from MESSAGELINK_TILE_FIRST (1).
internal static class MediaTileRandomChecks
{
    private const int Steps = 300;

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        var count = int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_TILE_SEEDS"), out var seeds) && seeds > 0 ? seeds : 3;
        var first = int.TryParse(Environment.GetEnvironmentVariable("MESSAGELINK_TILE_FIRST"), out var from) ? from : 1;
        for (var seed = first; seed < first + count; seed++)
        {
            var current = seed;
            var (loads, kind) = await ui.Run(() => RunSeedAsync(current));
            Console.WriteLine($"PASS Media tile random seed {current} ({kind}): {Steps} steps, {loads} loads, every invariant held");
        }
    }

    private enum Answer { Picture, Connecting, SignIn, Forbidden, ServerError, Unavailable, Cancelled, Other }

    private static async Task<(int Loads, string Kind)> RunSeedAsync(int seed)
    {
        var random = new Random(seed);
        var rig = new TileRig($"tilerandom-{seed}:");
        var kinds = new[] { "google", "messenger", "instagram", "voice", "link", "collage" };
        var kind = kinds[random.Next(kinds.Length)];
        var attachment = kind switch
        {
            "google" => Photo("google-media:r"),
            "messenger" => Photo("messenger-media:r"),
            "voice" => Photo("gvoice-media:r"),
            "link" => Link(rig.Unique("instagram-media:r")),
            _ => Photo("instagram-media:r"),
        };
        var tile = rig.Tile(attachment, quiet: kind == "collage");
        // Half the seeds favour one kind of answer, and half of those are steady: once shown, the tile is mostly
        // answered and left to its clock, so runs of the same failure reach the end of their budgets rather than being
        // reset by a show.
        Answer? favoured = random.Next(2) == 0 ? (Answer)random.Next(Enum.GetValues<Answer>().Length) : null;
        var steady = favoured is not null && random.Next(2) == 0;
        if (steady) favoured = new[] { Answer.Connecting, Answer.SignIn, Answer.Unavailable }[random.Next(3)];

        var step = 0;
        var action = "";
        void Fail(string what) => throw new InvalidOperationException($"Media tile random seed {seed} step {step} ({action}): {what}; state {tile.State}");

        var shown = false;
        var startsThisStep = 0;
        // The model of the tile's one wait: when it may start a load (each connection and not-yet try at its own delay,
        // or an accepted news arrival 400 ms on), and the tries each budget has left. A later wait replaces an earlier
        // one, and a load started, a hide or a confirmation ends it.
        DateTimeOffset? wait = null;
        int connectTries = 0, notYetTries = 0;
        // Whether the tile listens for news (from its first not-yet or gone answer until a picture is drawn), and
        // whether news naming its message came during the current load, which that load's "unavailable" answers by
        // asking again 400 ms on.
        bool watched = false, heard = false;
        int[] connectDelays = [3, 6, 10, 10, 10], notYetDelays = [3, 10, 30];
        bool CurrentLoad() => rig.Source.Loads.Any(load => !load.Answered && !load.Token.IsCancellationRequested);
        // Shown, nothing loading and nothing drawn: what news, a recovery and a layout pass each need before they may
        // ask.
        bool Idle() => shown && !CurrentLoad() && tile.Picture is null;
        var drew = false;
        // Noted rather than thrown: these run inside the tile, whose own failure handling would take the exception.
        string? broken = null;
        rig.Source.OnStart = _ =>
        {
            startsThisStep++;
            if (!shown) broken ??= "a load started while hidden";
        };
        tile.PictureChanged += (picture, _) =>
        {
            if (picture is not null && !shown) broken ??= "a picture drawn on a hidden tile";
            drew |= picture is not null;
        };
        var goneBefore = 0;
        var version = 0;

        for (step = 1; step <= Steps; step++)
        {
            startsThisStep = 0;
            var allowed = 0;
            drew = false;
            var resetsConnect = false;
            Action? arm = null;
            ScriptedPictureLoad? answered = null;
            var answer = Answer.Picture;
            var choice = random.Next(100);
            if (steady && shown && choice < 57 && choice is not (>= 30 and < 40) && random.Next(10) < 9) choice = 99;
            if (choice < 10)
            {
                action = "shown"; shown = true; allowed = 1; resetsConnect = true;
                tile.Shown();
            }
            else if (choice < 17)
            {
                action = "hidden"; shown = false; wait = null;
                tile.Hidden();
            }
            else if (choice < 27)
            {
                var current = tile.Attachment;
                var updated = random.Next(3) switch
                {
                    0 => current with { Availability = new[] { null, "preview", "downloading", "manual", "failed" }[random.Next(5)] },
                    1 => current with { Id = attachment.Id + "-v" + ++version },
                    _ => current with { SourceUrl = "https://example.invalid/" + ++version },
                };
                action = $"update {Describe(updated)}"; allowed = 1;
                tile.Update(updated);
            }
            else if (choice < 30)
            {
                var confirmed = tile.Attachment with { Id = attachment.Id + "-c" + ++version, Availability = null };
                action = "confirm"; allowed = 1;
                if (tile.Picture is not null) { wait = null; connectTries = 0; }
                tile.Confirm(confirmed);
            }
            else if (choice < 40)
            {
                var named = random.Next(4) switch { 0 => [rig.Message], 1 => ["someone-else"], 2 => null, _ => (string[]?)[rig.Message, "someone-else"] };
                action = $"news {(named is null ? "none" : string.Join("+", named))}";
                // Heard only by a shown tile, not loading and with nothing drawn, that is not yet or gone: a gone one
                // only for its own message, a not-yet one also for a read naming none.
                var listening = Idle() && (tile.NotYet || tile.IsGone);
                if (watched && shown && CurrentLoad() && tile.Picture is null && named is not null && named.Contains(rig.Message)) heard = true;
                if (listening && (named is null ? tile.NotYet : named.Contains(rig.Message))) wait = rig.Clock.GetUtcNow() + TimeSpan.FromMilliseconds(400);
                rig.News.Read(rig.Chat, named);
            }
            else if (choice < 43)
            {
                action = "helper connected again";
                rig.News.Forget();
            }
            // A recovery may ask again only for an idle tile that is not gone (gone needs no load); a layout pass only
            // for one that, besides, is neither not yet nor gone, has no wait running and shows nothing (a failure's
            // warning keeps it from asking per scroll).
            else if (choice < 48)
            {
                action = "provider recovered"; resetsConnect = true;
                if (Idle() && !tile.IsGone) allowed = 1;
                tile.ProviderRecovered();
            }
            // Only a Retry on screen can be clicked.
            else if (choice < 52) { action = "retry clicked"; if (shown && tile.State.RetryVisible) { allowed = 1; connectTries = 0; tile.RetryClicked(); } }
            else if (choice < 57)
            {
                action = "laid out empty";
                if (Idle() && wait is null && !tile.NotYet && !tile.IsGone && !tile.State.StatusVisible) allowed = 1;
                tile.LaidOutEmpty();
            }
            else if (choice < 80)
            {
                var open = rig.Source.Loads.Where(load => !load.Answered).ToArray();
                if (open.Length == 0) { action = "nothing to answer"; }
                else
                {
                    // Mostly the newest load; sometimes one the tile has moved on from.
                    answered = random.Next(4) == 0 ? open[random.Next(open.Length)] : open[^1];
                    answer = favoured is { } usual && random.Next(10) < 7 ? usual : (Answer)random.Next(Enum.GetValues<Answer>().Length);
                    action = $"answer {answer} for {Describe(answered.Attachment)}";
                    var current = !answered.Token.IsCancellationRequested;
                    // The cache keeps what it decoded, as the app's does.
                    if (answer == Answer.Picture) rig.Source.Put(answered.Attachment, new Pic("p" + step));
                    // What the tile waits for after this answer, the phone's own state winning over every failure.
                    var load = answered;
                    var latched = heard;
                    if (current && tile.Attachment.Availability is null)
                        arm = answer switch
                        {
                            Answer.Picture => () => { connectTries = 0; notYetTries = 0; },
                            Answer.Connecting or Answer.SignIn => () => { if (connectTries < connectDelays.Length) wait = rig.Clock.GetUtcNow() + TimeSpan.FromSeconds(connectDelays[connectTries++]); },
                            Answer.Unavailable when MediaAnswers.MayNotKnowYet(tile.Attachment.Id) && !rig.News.NamedBefore(rig.Chat, [rig.Message], load.Sequence) =>
                                () => { if (notYetTries < notYetDelays.Length) wait = rig.Clock.GetUtcNow() + TimeSpan.FromSeconds(notYetDelays[notYetTries++]); if (latched) wait = rig.Clock.GetUtcNow() + TimeSpan.FromMilliseconds(400); },
                            Answer.Unavailable when latched => () => wait = rig.Clock.GetUtcNow() + TimeSpan.FromMilliseconds(400),
                            _ => null,
                        };
                    else if (current && answer == Answer.Picture) arm = () => { connectTries = 0; notYetTries = 0; };
                    switch (answer)
                    {
                        case Answer.Picture: answered.Answer(new Pic("p" + step)); break;
                        case Answer.Connecting: answered.Fail(Connecting()); break;
                        case Answer.SignIn: answered.Fail(SignIn()); break;
                        case Answer.Forbidden: answered.Fail(new BackendException(BackendFailure.Forbidden, $"synthetic")); break;
                        case Answer.ServerError: answered.Fail(new BackendException(BackendFailure.ServerError, $"synthetic")); break;
                        case Answer.Unavailable: answered.Fail(Unavailable()); break;
                        case Answer.Cancelled: answered.Fail(new OperationCanceledException()); break;
                        default: answered.Fail(new FormatException("synthetic")); break;
                    }
                }
            }
            else if (choice < 84)
            {
                action = "account changed";
                rig.Source.Generation++;
                rig.Source.ForgetAll();
                rig.Source.Recent = random.Next(2) == 0;
            }
            else
            {
                var by = new[] { 100, 300, 400, 1000, 3000, 6000, 10_000, 30_000 }[random.Next(8)];
                action = $"clock +{by} ms";
                rig.Clock.Advance(TimeSpan.FromMilliseconds(by));
                if (wait is { } due && due <= rig.Clock.GetUtcNow()) { allowed = 1; wait = null; }
            }
            await Settle();

            var state = tile.State;
            if (broken is not null) Fail(broken);
            if (startsThisStep > allowed) Fail($"{startsThisStep} loads started where {allowed} may");
            // A load started ends the tile's wait; a picture drawn (loaded or held) ends its not-yet tries.
            if (startsThisStep > 0) { wait = null; if (resetsConnect) connectTries = 0; heard = false; }
            if (drew) { notYetTries = 0; watched = false; }
            arm?.Invoke();
            watched |= tile.NotYet || tile.IsGone;
            if (!shown && tile.Picture is not null) Fail("a hidden tile draws a picture");
            if (tile.Picture is not null && state is { StatusVisible: true, Ring: true, RingTurns: true } && state.StatusText != "Waiting for connection")
                Fail("a ring turns over a drawn picture");
            if (rig.GoneRaised > 1) Fail("Gone raised twice");
            if (rig.GoneRaised > goneBefore || answered is not null && answer == Answer.Unavailable && !answered.Token.IsCancellationRequested &&
                tile.Attachment.Availability is null && tile.Picture is null && state.Kind == MediaTileKind.Gone)
            {
                if (answered is null || answer != Answer.Unavailable) Fail("gone without an unavailable answer");
                var final = !MediaAnswers.MayNotKnowYet(tile.Attachment.Id);
                if (!final && !rig.News.NamedBefore(rig.Chat, [rig.Message], answered!.Sequence)) Fail("gone without its message handed out first");
            }
            goneBefore = rig.GoneRaised;
        }
        return (rig.Source.Starts, kind);
    }

    private static string Describe(MessageAttachment attachment) =>
        $"{attachment.Id}{(attachment.Availability is { } state ? "/" + state : "")}{(attachment.SourceUrl is null ? "" : "/source")}";
}
