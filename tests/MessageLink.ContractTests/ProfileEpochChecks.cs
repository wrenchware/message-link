using System.Runtime.CompilerServices;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The profile epoch: the one rule for "read the profile, await, check it again" every client file keeps an operation
// under. On its own, and through the home the files reach it by, one per access-token store. Synthetic profiles only;
// nothing here reaches a service or an account.
internal static class ProfileEpochChecks
{
    public static async Task RunAsync()
    {
        await EpochAsync();
        await SharedOverTokensAsync();
        await EndedNeverCurrentAgainAsync();
        await CatalogKeepsCurrentRowsAsync();
    }

    // The profile epoch on its own: one value per change of profile, which an operation keeps and asks whether it is
    // still the one there is now. The first read is no change; the same profile read again is the same epoch; a change
    // makes a new one and the earlier is no longer current, even back on the same profile; reads go one at a time, so
    // an earlier read held at the store is never overtaken by a later one; and every read is told, as a change or not,
    // after its read is done.
    private static async Task EpochAsync()
    {
        string? stored = "synthetic-profile-a";
        TaskCompletionSource? held = null;
        var told = new List<(string? Profile, bool Changed)>();
        var epochs = new ProfileEpochs(async _ =>
        {
            var answer = stored;
            if (held is { } gate) { held = null; await gate.Task; }
            return answer;
        }, (epoch, changed) => { lock (told) told.Add((epoch.Profile, changed)); });
        var unread = epochs.Current;
        Check(unread.Profile is null);
        var a = await epochs.FollowAsync();
        Check(a != unread && a.Profile == "synthetic-profile-a" && a.IsCurrent && !unread.IsCurrent && told.Single() == ("synthetic-profile-a", false));
        Check(await epochs.FollowAsync() == a && await a.StillAsync() && a.Holds("synthetic-profile-a") && !a.Holds("synthetic-profile-b"));
        stored = "synthetic-profile-b";
        Check(!await a.StillAsync() && !a.IsCurrent && !a.Holds("synthetic-profile-a"));
        var b = epochs.Current;
        Check(b.Profile == "synthetic-profile-b" && b.IsCurrent && told[^1] == ("synthetic-profile-b", true));
        stored = "synthetic-profile-a";
        var again = await epochs.FollowAsync();
        Check(again != a && again.Profile == a.Profile && !a.IsCurrent && !b.IsCurrent && again.IsCurrent);
        // A read of C held at the store while a read of none is asked: none is read after C, so none is current at the
        // end.
        var store = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held = store;
        stored = "synthetic-profile-c";
        var slow = epochs.FollowAsync();
        stored = null;
        var fast = epochs.FollowAsync();
        Check(!fast.IsCompleted, "a later read overtook an earlier one");
        store.SetResult();
        var (c, none) = (await slow, await fast);
        Check(c.Profile == "synthetic-profile-c" && none.Profile is null && none.IsCurrent && !c.IsCurrent);
        // Each is told once its read is done, the two in either order.
        lock (told) Check(told[^2..].Order().SequenceEqual(new (string?, bool)[] { (null, true), ("synthetic-profile-c", true) }.Order()));
        // A read that ends while another changes the profile just after it (here from inside the first's own telling):
        // the earlier epoch is not still current.
        string? next = "synthetic-profile-d";
        ProfileEpochs? racing = null;
        racing = new ProfileEpochs(_ => Task.FromResult(stored), (_, _) =>
        {
            if (next is not { } changeTo) return;
            next = null;
            stored = changeTo;
            _ = racing!.FollowAsync();
        });
        stored = "synthetic-profile-c";
        next = null;
        var first = await racing.FollowAsync();
        next = "synthetic-profile-d";
        Check(!await first.StillAsync() && racing.Current.Profile == "synthetic-profile-d", "an epoch that ended was still current");
        Console.WriteLine("PASS Profile epoch: the profile epoch is one value per change, read one at a time; an earlier epoch is never current again");
    }

    // Every holder of the same access tokens reaches the same epochs, directly or through a PrivateState over them: a
    // change one of them reads ends the epoch another keeps. Another store's tokens, and a PrivateState over a profile
    // source of its own, have their own.
    private static async Task SharedOverTokensAsync()
    {
        var tokens = new Tokens("synthetic-epoch-key-a");
        var state = new PrivateState(new TestKit.Rows(), tokens);
        Check(ProfileEpochs.Of(tokens) == ProfileEpochs.Of(tokens) && ProfileEpochs.Of(tokens) != ProfileEpochs.Of(new Tokens("synthetic-epoch-key-a")));
        var kept = await ProfileEpochs.ReadAsync(tokens);
        Check(kept.Profile == NotificationIdentity.ProfileOf("synthetic-epoch-key-a") && await state.EpochAsync() == kept, "a PrivateState over the tokens read another epoch");
        tokens.Key = "synthetic-epoch-key-b";
        var now = await state.EpochAsync();
        Check(now != kept && !kept.IsCurrent && now.Profile == NotificationIdentity.ProfileOf("synthetic-epoch-key-b"), "a change read through the PrivateState left the tokens' epoch current");
        string? own = "synthetic-epoch-own";
        var apart = new PrivateState(new TestKit.Rows(), () => Task.FromResult<string?>(own));
        var ownEpoch = await apart.EpochAsync();
        tokens.Key = "synthetic-epoch-key-c";
        Check(await apart.EpochAsync() == ownEpoch && ownEpoch.Profile == own && !await now.StillAsync());
        Console.WriteLine("PASS Profile epoch: every holder of the same access tokens shares one epoch, directly or through a PrivateState over them; other sources keep their own");
    }

    // An operation that kept A's epoch while the profile went to B and back to A is not under the epoch there is now:
    // the profile is A's again, but the epoch it read is not, so what it would draw or send for that A is not. Checked
    // through the home every file reaches it by.
    private static async Task EndedNeverCurrentAgainAsync()
    {
        var tokens = new Tokens("synthetic-epoch-key-a");
        var kept = await ProfileEpochs.ReadAsync(tokens);
        tokens.Key = "synthetic-epoch-key-b";
        await ProfileEpochs.ReadAsync(tokens);
        tokens.Key = "synthetic-epoch-key-a";
        var back = await ProfileEpochs.ReadAsync(tokens);
        Check(back.Profile == kept.Profile && back != kept, "the same profile read again after a change was the ended epoch");
        Check(!kept.IsCurrent && !await kept.StillAsync() && !kept.Holds(kept.Profile), "an ended epoch was current again once its profile came back");
        Check(back.IsCurrent && await back.StillAsync());
        Console.WriteLine("PASS Profile epoch: an epoch that ended is never current again, even once its profile is back");
    }

    // The search catalog keeps the rows of the epoch there is now when a read that waited before reaching it brings an
    // epoch that ended, even one of the same profile: the late read is not indexed, and the rows indexed under the
    // profile there is now stay.
    private static async Task CatalogKeepsCurrentRowsAsync()
    {
        var tokens = new Tokens("synthetic-epoch-key-a");
        var catalog = new LocalSearchCatalog();
        var late = await ProfileEpochs.ReadAsync(tokens);
        tokens.Key = "synthetic-epoch-key-b";
        await ProfileEpochs.ReadAsync(tokens);
        tokens.Key = "synthetic-epoch-key-a";
        var now = await ProfileEpochs.ReadAsync(tokens);
        var generation = catalog.SetProfile(now);
        catalog.Observe([new MessageLink.Core.Messaging.ChatSummary("messenger:epoch-row", "a", "synthetic", "Messenger", "single", null, 0, false, false, false, false,
            null, null, [], null, null, MessageLink.Core.Messaging.ChatCapabilities.Unknown, [], 0)], generation);
        Check(catalog.Chat("messenger:epoch-row") is not null);
        Check(catalog.SetProfile(late) == LocalSearchCatalog.EndedGeneration, "an ended epoch was taken as the catalog's");
        Check(catalog.Chat("messenger:epoch-row") is not null && catalog.SetProfile(now) == generation, "an ended epoch cleared the rows of the one there is now");
        Console.WriteLine("PASS Profile epoch: the search catalog never takes an ended epoch, and keeps the rows of the one there is now");
    }

    private sealed class Tokens(string? key) : IAccessTokenStore
    {
        public string? Key { get; set; } = key;
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Key);
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProfileEpochChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
