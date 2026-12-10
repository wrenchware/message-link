using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Changing a merged conversation's membership through MergeMembership, as the window's Merge, Add, Remove and Unmerge do, over
// InboxState and the open conversation with no window: what each refuses before changing anything, and everything each does
// once it changes: the merges, the inbox, labels following, the held copy, a publish, and the open conversation.
internal static class MergeMembershipChecks
{
    private static readonly DateTimeOffset At = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await MergeAsync();
        await AddAsync();
        await RemoveAsync();
        await UnmergeAsync();
        await RefusalsAsync();
    }

    private static async Task MergeAsync()
    {
        using var f = await Fixture.MakeAsync();
        var (a, b, _) = f.Three("mm");
        var work = f.Labels.Create("Work", "red");
        f.Labels.Set(a.Id, work.Id, true);
        f.Inbox.Include(a);
        var published = f.Publishes;
        // b was chosen from the directory: never in the inbox before.
        var edit = await f.Membership.MergeAsync("Synthetic", [a, b]);
        var id = edit.Open!;
        Check(edit.Refused is null && f.Merges.Find(id) is { Title: "Synthetic", Members.Length: 2 } && edit.MembersAfter == 2);
        Check(f.Inbox.AllLoadedChats.Any(c => c.Id == b.Id), "a directory choice is kept in the inbox");
        Check(f.Labels.For(id).SequenceEqual([work]) && f.Labels.For(a.Id).Count == 0 && f.Followed.SequenceEqual(["merge"]));
        Check(f.Publishes > published && f.Inbox.AllShownChats.Count > 0);
        Console.WriteLine("PASS Membership: a merge keeps a directory choice in the inbox, moves its members' labels onto it, publishes and is opened next");
    }

    private static async Task AddAsync()
    {
        using var f = await Fixture.MakeAsync();
        var (a, b, c) = f.Three("ma");
        var family = f.Labels.Create("Family", "blue");
        f.Labels.Set(c.Id, family.Id, true);
        var id = (await f.Membership.MergeAsync("Synthetic", [a, b])).Open!;
        // Open: it reloads its membership in place, and nothing else opens.
        await f.Open.OpenAsync(f.Merges.Summary(id));
        Check(f.Open.Subtitle == "2 linked conversations");
        f.Followed.Clear();
        var edit = await f.Membership.AddAsync(id, [c]);
        Check(edit.Refused is null && edit.WasOpen && edit.Open is null && edit.MembersBefore == 2 && edit.MembersAfter == 3);
        Check(f.Open.Subtitle == "3 linked conversations" && f.Open.ActiveChatId == id);
        Check(f.Labels.For(id).SequenceEqual([family]) && f.Labels.For(c.Id).Count == 0 && f.Followed.SequenceEqual(["merge"]));
        Console.WriteLine("PASS Membership: adding to the open merged conversation moves the added one's labels and reloads it in place");

        // Not open: its held copy goes, so it is read again; opened next only when asked (a join from Merge) or when an
        // addition was the conversation open.
        using var g = await Fixture.MakeAsync();
        var (d, e, h) = g.Three("mb");
        var k = Chat("google-direct:mbk", "Google Messages");
        var merged = (await g.Membership.MergeAsync("Synthetic", [d, e])).Open!;
        var held = new HistorySnapshot(g.Merges.Summary(merged), [], null, false, new HashSet<string>());
        g.Copies.Put(held);
        Check((await g.Membership.AddAsync(merged, [h])).Open is null && g.Copies.Peek(merged) is null);
        await g.Open.OpenAsync(k);
        Check((await g.Membership.AddAsync(merged, [k])).Open == merged);
        await g.Membership.RemoveAsync(merged, k.Id);
        g.Open.Deselect();
        Check((await g.Membership.AddAsync(merged, [k], openAfter: true)).Open == merged);
        Console.WriteLine("PASS Membership: adding drops the merged conversation's held copy, and it is opened next only for a join or when an addition was open");
    }

    private static async Task RemoveAsync()
    {
        using var f = await Fixture.MakeAsync();
        var (a, b, c) = f.Three("mr");
        var id = (await f.Membership.MergeAsync("Synthetic", [a, b, c])).Open!;
        var work = f.Labels.Create("Work", "red");
        f.Labels.Set(id, work.Id, true);
        await f.Merges.PinSendingRouteAsync(id, c.Id);
        await f.Open.OpenAsync(f.Merges.Summary(id));
        Check(f.Open.Subtitle == "3 linked conversations" && f.Open.SendChatId == c.Id);
        f.Followed.Clear();
        var published = f.Publishes;
        var edit = await f.Membership.RemoveAsync(id, c.Id);
        Check(edit.Refused is null && edit.Left!.SequenceEqual([c.Id]) && edit.MembersBefore == 3 && edit.MembersAfter == 2 && edit.RouteCleared && edit.WasOpen);
        // What left wears the merged row's labels, which the merged row keeps.
        Check(edit.LabelsMoved && f.Labels.For(c.Id).SequenceEqual([work]) && f.Labels.For(id).SequenceEqual([work]) && f.Followed.SequenceEqual(["merge-remove"]));
        Check(f.Publishes > published && f.Open.Subtitle == "2 linked conversations" && f.Open.SendChatId != c.Id && !f.Open.Members.Any(m => m.Id == c.Id));
        // The pin on what left ends with it, and the open conversation says so.
        await Until(() => f.Merges.Find(id)!.PinEnded is null);
        Check(f.Merges.PinnedRoute(id) is null && f.Open.RouteNotice == MergedConversations.PinEndedText(new("Instagram", EndedPin.Left)));
        Console.WriteLine("PASS Membership: removing from the open merged conversation copies its labels to what left, ends a pin on it and says so, and redraws without it");
    }

    private static async Task UnmergeAsync()
    {
        using var f = await Fixture.MakeAsync();
        var (a, b, c) = f.Three("mu");
        foreach (var chat in new[] { a, b }) f.Inbox.Include(chat);
        var id = (await f.Membership.MergeAsync("Synthetic", [a, b, c])).Open!;
        var work = f.Labels.Create("Work", "red");
        f.Labels.Set(id, work.Id, true);
        await f.Open.OpenAsync(f.Merges.Summary(id));
        await f.Merges.RememberSendingRouteAsync(id, b.Id);
        f.Open.RefreshAutomaticSendRoute();
        Check(f.Open.SendChatId == b.Id);
        f.Followed.Clear();
        var edit = await f.Membership.UnmergeAsync(id);
        // Left, and read next on the row being sent to.
        Check(edit.Refused is null && edit.WasOpen && edit.Open == b.Id && f.Open.ActiveChatId is null && f.Merges.Find(id) is null);
        Check(new[] { a, b, c }.All(chat => f.Labels.For(chat.Id).SequenceEqual([work]) && f.Inbox.AllLoadedChats.Any(row => row.Id == chat.Id)));
        Check(f.Labels.For(id).Count == 0 && f.Followed.SequenceEqual(["unmerge"]));
        Console.WriteLine("PASS Membership: unmerging the open merged conversation leaves it, hands its labels to each conversation and names the row to read next");

        using var g = await Fixture.MakeAsync();
        var (d, e, _) = g.Three("mv");
        var closed = (await g.Membership.MergeAsync("Synthetic", [d, e])).Open!;
        var quiet = await g.Membership.UnmergeAsync(closed);
        Check(quiet.Open is null && !quiet.WasOpen && g.Merges.Find(closed) is null && g.Followed.SequenceEqual([]));
        Console.WriteLine("PASS Membership: unmerging one that is not open opens nothing and moves no labels it never wore");
    }

    // Each refusal comes before anything changes: no merge written, no label moved, nothing published.
    private static async Task RefusalsAsync()
    {
        using var f = await Fixture.MakeAsync();
        var (a, b, c) = f.Three("mx");
        var id = (await f.Membership.MergeAsync("Synthetic", [a, b])).Open!;
        var work = f.Labels.Create("Work", "red");
        f.Labels.Set(id, work.Id, true);
        f.Labels.Set(c.Id, work.Id, true);
        f.Followed.Clear();
        // Label changes are written behind them; counted once they have landed.
        await f.Labels.Settled;
        var writes = f.Store.Writes; var published = f.Publishes; var version = f.Merges.Find(id);
        void Unchanged(MembershipEdit edit, MembershipRefusal why, string what)
        {
            Check(edit.Refused == why && f.Store.Writes == writes && f.Publishes == published && ReferenceEquals(f.Merges.Find(id), version) &&
                f.Labels.For(c.Id).SequenceEqual([work]) && f.Followed.Count == 0, what);
        }
        f.OwnWindows.Add(c.Id);
        Unchanged(await f.Membership.MergeAsync("Other", [c, Chat("google-direct:mxo", "Google Messages")]), MembershipRefusal.ChosenInOwnWindow, "merge, chosen in a window");
        Unchanged(await f.Membership.AddAsync(id, [c]), MembershipRefusal.ChosenInOwnWindow, "add, chosen in a window");
        f.OwnWindows.Clear(); f.OwnWindows.Add(id);
        Unchanged(await f.Membership.AddAsync(id, [c]), MembershipRefusal.MergedInOwnWindow, "add, merged in a window");
        Unchanged(await f.Membership.UnmergeAsync(id), MembershipRefusal.MergedInOwnWindow, "unmerge, merged in a window");
        Unchanged(await f.Membership.RemoveAsync(id, a.Id), MembershipRefusal.MergedInOwnWindow, "remove, merged in a window");
        f.OwnWindows.Clear();
        // A draft that cannot be saved.
        await f.Drafts.SelectAsync(a.Id);
        f.Drafts.Text = "Synthetic words";
        f.DraftStore.FailAll = true;
        Unchanged(await f.Membership.AddAsync(id, [c]), MembershipRefusal.DraftNotSaved, "add, a draft not saved");
        Unchanged(await f.Membership.UnmergeAsync(id), MembershipRefusal.DraftNotSaved, "unmerge, a draft not saved");
        f.DraftStore.FailAll = false;
        Check((await f.Membership.UnmergeAsync(id)).Refused is null && f.Merges.Find(id) is null);
        Console.WriteLine("PASS Membership: a conversation in its own window or a draft not saved refuses merge, add, remove and unmerge before anything changes");
    }

    private static ChatSummary Chat(string id, string network) => new(id, network, "Synthetic person", network, "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Check(condition(), "waited for");
    }

    private sealed class Fixture : IDisposable
    {
        public readonly MemoryState Store = new();
        public readonly FailingStore DraftStore = new();
        public readonly PrivateState State;
        public readonly MergedConversations Merges;
        public readonly LabelStore Labels;
        public readonly ListedChats Source = new();
        public readonly InboxState Inbox;
        public readonly ConversationCache Copies;
        public readonly ConversationViewModel Open;
        public readonly Outbox Outbox = new(new NoSender());
        public readonly ComposerViewModel Drafts;
        public readonly HashSet<string> OwnWindows = new(StringComparer.Ordinal);
        public readonly List<string?> Followed = [];
        public readonly MergeMembership Membership;
        public int Publishes;

        private Fixture()
        {
            State = new(Store, new FakeTokens("synthetic-profile"));
            Merges = new(State);
            Labels = new(State);
            var reader = new MergedChatReader(Source, Merges);
            Inbox = new(reader, State, Merges, Labels);
            Inbox.Published += (_, _) => Publishes++;
            Copies = new(Merges);
            Open = new(reader, Copies, merges: Merges);
            Drafts = new(new NoSender(), Outbox, null, new PrivateState(DraftStore, new FakeTokens("synthetic-profile")));
            Membership = new(Merges, Labels, Inbox, Copies, Open, Drafts, id => OwnWindows.Contains(Merges.DisplayId(id)), Followed.Add);
        }

        public static async Task<Fixture> MakeAsync()
        {
            var f = new Fixture();
            await f.Labels.EnsureLoadedAsync();
            return f;
        }

        // One conversation on each of three services, each listed by the service.
        public (ChatSummary, ChatSummary, ChatSummary) Three(string key)
        {
            var three = (Chat($"google-direct:{key}a", "Google Messages"), Chat($"messenger:{key}b", "Messenger"), Chat($"instagram:{key}c", "Instagram"));
            Source.Chats = [.. Source.Chats, three.Item1, three.Item2, three.Item3];
            return three;
        }

        public void Dispose() { Open.Dispose(); Drafts.Dispose(); Outbox.Dispose(); Inbox.Dispose(); }
    }

    // Saves drafts until told to fail every write, as a full disk does.
    private sealed class FailingStore : IPrivateStateStore
    {
        private readonly MemoryState inner = new();
        public bool FailAll;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => inner.ReadAsync(key, cancellationToken);
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) =>
            FailAll ? throw new IOException("synthetic") : inner.WriteAsync(key, value, cancellationToken);
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            FailAll ? throw new IOException("synthetic") : inner.DeleteAsync(key, cancellationToken);
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.KeysAsync(prefix, cancellationToken);
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MergeMembershipChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
