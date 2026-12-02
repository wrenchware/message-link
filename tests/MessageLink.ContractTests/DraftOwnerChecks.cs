using System.Text.RegularExpressions;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Unsent work is the account's own. A Messenger conversation id is the thread id alone, so a group two Facebook
// accounts are both in has the same id under each: the text, the reply and the staged photos written as one account
// must never reach, or be sent as, the other, and must be there again when the first is back. Drafts in the older
// shape, filed under nothing but the profile, go to the account signed in at the first look, only when exactly one
// was, and otherwise stay hidden.
internal static partial class DraftOwnerChecks
{
    private const string Group = "messenger:group-both-accounts-are-in";
    private const string A = "messenger:account-a", B = "messenger:account-b";

    public static async Task RunAsync()
    {
        Partitioning();
        await AccountsDoNotShareDraftsAsync();
        await SwitchWhileOpenAsync();
        await ListLinesFollowTheAccountAsync();
        await MigrationAttributesToTheOnlyAccountAsync();
        await MigrationHidesWhenAmbiguousAsync();
        await MigrationRetriesOnLaterRunsAsync();
        await TypedWhileUnknownSurvivesAsync();
        StagedAttachments();
        SentPhotosDoNotComeBack();
        await UnfiledWordsSurviveAQuitAsync(nextRun: false);
        await UnfiledWordsSurviveAQuitAsync(nextRun: true);
        await FilingAgainDoesNotRepeatWordsAsync();
        await ListLineIsNotStaleAfterAnAccountChangeAsync();
        await TypingDuringAReselectIsKeptAsync();
        await MarkerIsReadOncePerRunAsync();
        await FailedSaveOnAnAccountChangeKeepsTheWordsAsync();
        await UnreadableDraftIsNotReplacedByFiledWordsAsync();
        await ClearedUnfiledWordsStayClearedAsync();
        await SentWordsDoNotComeBackFromTheUnfiledRowAsync();
        await AWaitingSendStaysWithItsAccountAsync();
    }

    // The account is replaced in Undo send's wait. The words are in the first account's row
    // (ComposerDrafts.CaptureDraft), and stay its own: out of that row when they go, never into the box of the account
    // that came after, however they end.
    private static async Task AWaitingSendStaysWithItsAccountAsync()
    {
        static async Task<(Rig F, ComposerViewModel Composer, Func<string, Task<Draft?>> Row)> SentAsA(TimeSpan hold, string words)
        {
            var f = Fixture(); f.Sender.Succeed = true;
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            var composer = f.Composer();
            await composer.SelectAsync(Group);
            f.Outbox.Hold = hold;
            composer.Text = words;
            _ = composer.SendCommand.ExecuteAsync(null);
            Task<Draft?> Row(string account) => f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, account), "draft", Group);
            await WaitAsync(() => Row(A).Result?.Text == words);
            return (f, composer, Row);
        }
        async Task BecomeB(Rig f, ComposerViewModel composer)
        {
            f.Identity.Messenger = B; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady);
        }

        // It goes: out of A's row, with what A had typed beside it left there, and B's box as it was.
        {
            var (f, composer, row) = await SentAsA(TimeSpan.FromSeconds(1), "Sent as A");
            using var _ = composer;
            composer.Text = "Kept by A";
            await BecomeB(f, composer);
            Check(composer.Text == "");
            composer.Text = "B is typing";
            await WaitAsync(() => f.Sender.Sends == 1);
            Check((await row(A))?.Text == "Kept by A");
            Check(composer.Text == "B is typing");
            Check(await composer.FlushDraftAsync(Group) && (await row(B))?.Text == "B is typing");
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.Text == "Kept by A");
        }
        // Undo: back in A's draft, where it already is, and nowhere in B's.
        {
            var (f, composer, row) = await SentAsA(TimeSpan.FromHours(1), "Undone as A");
            using var _ = composer;
            await BecomeB(f, composer);
            Check(f.Outbox.TryUndo(f.Outbox.ForChat(Group).Single().LocalId));
            Check(composer.Text == "" && await composer.FlushDraftAsync(Group));
            Check(await row(B) is null && (await row(A))?.Text == "Undone as A" && f.Sender.Sends == 0);
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.Text == "Undone as A");
        }
        // Quitting in the wait does the same.
        {
            var (f, composer, row) = await SentAsA(TimeSpan.FromHours(1), "Quit as A");
            using var _ = composer;
            await BecomeB(f, composer);
            composer.Text = "B is typing";
            var outcome = await HeldSends.ReturnToDraftsAsync(f.Outbox, [composer]);
            Check(outcome.Returned == 1 && outcome.Saved == 1 && composer.Text == "B is typing");
            Check((await row(A))?.Text == "Quit as A" && f.Sender.Sends == 0);
        }
        // A's row can't be written: the send doesn't go, so the words left there are still true.
        {
            var (f, composer, row) = await SentAsA(TimeSpan.FromSeconds(1), "Refused as A");
            using var _ = composer;
            var filedA = PrivateState.KeyOf(DraftOwners.FileUnder((await f.State.ProfileAsync())!, Group, A), "draft", Group);
            await BecomeB(f, composer);
            f.Store.FailWrite = key => key == filedA;
            await WaitAsync(() => f.Outbox.ForChat(Group).Single().State == OutgoingState.Rejected);
            f.Store.FailWrite = null;
            Check(f.Sender.Sends == 0 && composer.Text == "" && (await row(A))?.Text == "Refused as A" && await row(B) is null);
        }
        // Couldn't be saved when the account changed, so they are held for it in memory: the copy held goes without
        // them, and the row follows when storage is back.
        {
            var (f, composer, row) = await SentAsA(TimeSpan.FromSeconds(1), "Parked as A");
            using var _ = composer;
            var filedA = PrivateState.KeyOf(DraftOwners.FileUnder((await f.State.ProfileAsync())!, Group, A), "draft", Group);
            f.Store.FailWrite = key => key == filedA;
            await BecomeB(f, composer);
            await WaitAsync(() => f.Sender.Sends == 1);
            f.Store.FailWrite = null;
            Check(await composer.FlushDraftAsync(Group) && await row(A) is null);
        }
        Console.WriteLine("PASS Words in Undo send's wait stay with the account that wrote them when another signs in: out of its draft when they go, in it when they don't, and never in the other's box");
    }

    private static int Unfiled(Rig f) => f.Store.Values.Keys.Count(key => key.StartsWith("draft-unfiled:", StringComparison.Ordinal));

    // Only Messenger's ids name no account: Google Messages is one paired phone whose identity is in the profile, and a
    // Voice or Instagram id carries its account. The literal the presentation layer matches on is the backend's own.
    private static void Partitioning()
    {
        Check(DraftOwners.MessengerAccount == MessengerModels.Account);
        Check(DraftOwners.Partitioned(MessengerModels.Qualify("123")));
        Check(!DraftOwners.Partitioned("google-direct:123"));
        Check(!DraftOwners.Partitioned(GoogleVoiceIds.Qualify("0123456789abcdef", "t.+15555550100")));
        Check(!DraftOwners.Partitioned("instagram:0123456789abcdef:chat:abc"));
        Check(DraftOwners.FileUnder("p", "google-direct:1", A) == "p");
        Check(DraftOwners.FileUnder("p", Group, A) != DraftOwners.FileUnder("p", Group, B) && DraftOwners.FileUnder("p", Group, A) != "p");
        Console.WriteLine("PASS Draft owners: only Messenger ids are filed by account; Google, Voice and Instagram ids already name theirs");
    }

    // A draft written as account A is not in account B's composer for the same group, and comes back for A.
    private static async Task AccountsDoNotShareDraftsAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using (var asA = f.Composer())
        {
            await asA.SelectAsync(Group);
            asA.Text = "Words written as A";
            Check(asA.SelectReply(Group, "m1", "A's reply target"));
            await asA.SelectAsync("google-direct:elsewhere");
        }
        // The row is not under the profile alone, where B's lookup would have found it.
        Check(await f.State.ReadAsync<Draft>(profile, "draft", Group) is null);

        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        using (var asB = f.Composer())
        {
            await asB.SelectAsync(Group);
            Check(asB.Text == "" && !asB.HasReply && asB.ReplyPreview == "");
            asB.Text = "Words written as B";
            await asB.SelectAsync("google-direct:elsewhere");
        }
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using (var backAsA = f.Composer())
        {
            await backAsA.SelectAsync(Group);
            Check(backAsA.Text == "Words written as A" && backAsA.HasReply && backAsA.ReplyPreview == "A's reply target");
            // Nothing A's was sent or sent as B on the way: the sender saw no message at all.
            Check(f.Sender.Sends == 0);
        }
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        using (var backAsB = f.Composer())
        {
            await backAsB.SelectAsync(Group);
            Check(backAsB.Text == "Words written as B" && !backAsB.HasReply);
        }
        // A conversation that names its own account is not filed by it: the same draft shows under either Messenger
        // sign-in.
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using (var google = f.Composer())
        {
            await google.SelectAsync("google-direct:shared");
            google.Text = "Google words";
            await google.SelectAsync(null);
        }
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        using (var again = f.Composer())
        {
            await again.SelectAsync("google-direct:shared");
            Check(again.Text == "Google words");
        }
        Console.WriteLine("PASS A draft and reply written as Messenger account A are not in B's composer for the same thread, and are there when A is back");
    }

    // The account changes under an open composer (signed out, signed in as another): what is in the box was A's, so it
    // is saved under A and the box becomes B's own, before anything can be sent from it.
    private static async Task SwitchWhileOpenAsync()
    {
        var f = Fixture();
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using var composer = f.Composer();
        var changes = 0;
        composer.AccountChanged += (_, _) => changes++;
        await composer.SelectAsync(Group);
        composer.Text = "A is typing";
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady);
        Check(changes == 1 && composer.Text == "" && composer.ChatId == Group);
        // Written now, it is B's; sending it is allowed, and A's words were not what went.
        composer.Text = "B is typing";
        Check(composer.SendCommand.CanExecute(null));
        // Signing out leaves nothing to show: B's words are saved as B's and the box is empty.
        f.Identity.Messenger = null; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady);
        Check(composer.Text == "");
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady && composer.Text == "A is typing");
        Check(composer.Text == "A is typing");
        // B's words are B's: the account that comes after finds them.
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.Text == "B is typing");
        Check(composer.Text == "B is typing" && f.Sender.Sends == 0);
        Console.WriteLine("PASS Changing the Messenger account under an open composer saves the box as the account that wrote it and shows the new account's own");
    }

    // The list's Draft line follows the account too, and a save reported for an account that is no longer the signed-in
    // one is not shown.
    private static async Task ListLinesFollowTheAccountAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        var index = new ComposerDrafts(f.Owners);
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using (var composer = f.Composer(index))
        {
            await composer.SelectAsync(Group);
            composer.Text = "Line for A";
            await composer.SelectAsync(null);
        }
        await index.LoadAsync(f.State, profile);
        Check(index.For(Group) == "Line for A");
        var raised = 0;
        index.Changed += (_, _) => raised++;
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        Check(index.For(Group) is null && raised >= 1);
        index.Saved(Group, "A's late save", A);
        Check(index.For(Group) is null);
        index.Saved(Group, "B's save", B);
        Check(index.For(Group) == "B's save");
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        // The rows are read again for the account, so the line is the stored one a moment later.
        await WaitAsync(() => index.For(Group) == "Line for A");
        Check(index.For(Group) == "Line for A");
        Console.WriteLine("PASS The list's Draft line for a Messenger thread is the signed-in account's, and a late save for another account is not shown");
    }

    // Exactly one Messenger account was signed in at the first look: the drafts of the conversations in its list are
    // its own.
    private static async Task MigrationAttributesToTheOnlyAccountAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string listed = "messenger:legacy-listed", later = "messenger:legacy-below-the-page", emptied = "messenger:legacy-empty";
        await f.State.WriteAsync(profile, "draft", listed, new Draft("Old listed draft", null, null));
        await f.State.WriteAsync(profile, "draft", later, new Draft("Old draft further down", "r1", "Old reply"));
        await f.State.WriteAsync(profile, "draft", emptied, new Draft("", null, null));
        await f.State.WriteAsync(profile, "draft", "google-direct:untouched", new Draft("Google draft", null, null));
        f.Identity.Messenger = A;
        var index = new ComposerDrafts(f.Owners);
        Check(await index.ClaimUnownedAsync(f.State, profile, [listed, emptied, "google-direct:untouched"]));
        Check(f.Log.Count == 1 && f.Log[0] == "drafts migrated owner=1 hidden=0");
        // The originals are never deleted.
        Check(await f.State.ReadAsync<Draft>(profile, "draft", listed) is { Text: "Old listed draft" });
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, listed, A), "draft", listed) is { Text: "Old listed draft" });
        Check(await f.State.ReadAsync<Draft>(profile, "draft", "google-direct:untouched") is not null);
        Check(index.For(listed) == "Old listed draft");
        // Asked again, it does nothing and says nothing.
        Check(!await index.ClaimUnownedAsync(f.State, profile, [listed, later]) && f.Log.Count == 1);

        // Another account opening a conversation the first look did not list sees nothing of it...
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        using (var asB = f.Composer())
        {
            await asB.SelectAsync(later);
            Check(asB.Text == "" && !asB.HasReply);
            await asB.SelectAsync(listed);
            Check(asB.Text == "");
        }
        // ...and the account the drafts were attributed to finds it, with its reply, the first time it opens it.
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using (var asA = f.Composer())
        {
            await asA.SelectAsync(later);
            Check(asA.Text == "Old draft further down" && asA.HasReply && asA.ReplyPreview == "Old reply");
            await asA.SelectAsync(listed);
            Check(asA.Text == "Old listed draft");
            // Sent or cleared, it does not come back from the original, which is still stored.
            asA.Text = "";
            await asA.SelectAsync(later);
            asA.Text = ""; asA.CancelReplyCommand.Execute(null);
            await asA.SelectAsync(listed);
            Check(asA.Text == "");
        }
        using (var again = f.Composer())
        {
            await again.SelectAsync(later);
            Check(again.Text == "" && !again.HasReply);
        }
        Check(await f.State.ReadAsync<Draft>(profile, "draft", later) is { Text: "Old draft further down" });
        Console.WriteLine("PASS Drafts saved before accounts owned them go to the one Messenger account signed in at the first look, as 'drafts migrated owner=<n> hidden=<n>'");
    }

    // More than one account, or none the server can name: nobody is given them. They stay stored, read by nobody.
    private static async Task MigrationHidesWhenAmbiguousAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string one = "messenger:legacy-one", two = "messenger:legacy-two";
        await f.State.WriteAsync(profile, "draft", one, new Draft("Whose?", null, null));
        await f.State.WriteAsync(profile, "draft", two, new Draft("Whose too?", null, null));
        f.Identity.Messenger = null;
        var index = new ComposerDrafts(f.Owners);
        Check(!await index.ClaimUnownedAsync(f.State, profile, [one, two]));
        Check(f.Log.Count == 1 && f.Log[0] == "drafts migrated owner=0 hidden=2");
        Check(await f.State.ReadAsync<Draft>(profile, "draft", one) is not null && await f.State.ReadAsync<Draft>(profile, "draft", two) is not null);
        // Asked again while it is still ambiguous, it waits and says nothing more; nobody sees them meanwhile.
        Check(!await index.ClaimUnownedAsync(f.State, profile, [one, two]) && f.Log.Count == 1);
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        // The first time exactly one account is signed in and its conversations are listed, they are its own.
        Check(await index.ClaimUnownedAsync(f.State, profile, [one, two]));
        Check(f.Log.Count == 2 && f.Log[1] == "drafts migrated owner=2 hidden=0");
        Check(await f.State.ReadAsync<Draft>(profile, "draft", one) is { Text: "Whose?" });
        using (var composer = f.Composer())
        {
            await composer.SelectAsync(one);
            Check(composer.Text == "Whose?");
        }
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        using (var other = f.Composer())
        {
            await other.SelectAsync(two);
            Check(other.Text == "");
        }
        foreach (var line in f.Log) Check(Regex.IsMatch(line, @"^drafts migrated owner=\d+ hidden=\d+$"));
        Console.WriteLine("PASS Saved drafts wait, hidden and stored, while no single Messenger account can be told, and go to the one that is, once");
    }

    // A first run with Messenger offline, signed out or not listed yet attributes nothing and decides nothing; a later
    // run with one account signed in, and its conversations listed, does. The originals are still there to be taken.
    private static async Task MigrationRetriesOnLaterRunsAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string chat = "messenger:legacy-late";
        await f.State.WriteAsync(profile, "draft", chat, new Draft("Written long ago", "r9", "Old reply"));
        f.Identity.Messenger = null;
        // First run: Messenger is not listed, then listed while it cannot be told apart. Nothing is attributed.
        var firstRun = new DraftOwners(f.Identity, null, f.State, f.Log.Add);
        var index = new ComposerDrafts(firstRun);
        Check(!await index.ClaimUnownedAsync(f.State, profile, ["google-direct:only-google"]) && f.Log.Count == 0);
        Check(!await index.ClaimUnownedAsync(f.State, profile, [chat]) && f.Log.Count == 1 && f.Log[0] == "drafts migrated owner=0 hidden=1");
        // The second run signs in as one account and lists Messenger's conversations: it migrates.
        f.Identity.Messenger = A;
        var secondRun = new DraftOwners(f.Identity, null, f.State, f.Log.Add);
        var secondIndex = new ComposerDrafts(secondRun);
        Check(await secondIndex.ClaimUnownedAsync(f.State, profile, [chat]));
        Check(f.Log.Count == 2 && f.Log[1] == "drafts migrated owner=1 hidden=0");
        Check(await f.State.ReadAsync<Draft>(profile, "draft", chat) is { Text: "Written long ago" });
        using (var asA = new ComposerViewModel(f.Sender, f.Outbox, f.Sender, f.State, null, null, null, secondRun) { IsLive = true })
        {
            await asA.SelectAsync(chat);
            Check(asA.Text == "Written long ago" && asA.ReplyPreview == "Old reply");
        }
        // Once attributed, a third run and another account change nothing.
        f.Identity.Messenger = B;
        var thirdRun = new DraftOwners(f.Identity, null, f.State, f.Log.Add);
        Check(!await new ComposerDrafts(thirdRun).ClaimUnownedAsync(f.State, profile, [chat]) && f.Log.Count == 2);
        using (var asB = new ComposerViewModel(f.Sender, f.Outbox, f.Sender, f.State, null, null, null, thirdRun) { IsLive = true })
        {
            await asB.SelectAsync(chat);
            Check(asB.Text == "");
        }
        foreach (var line in f.Log) Check(Regex.IsMatch(line, @"^drafts migrated owner=\d+ hidden=\d+$"));
        Console.WriteLine("PASS A first run with Messenger not listed or not told apart attributes nothing; a later run with one account migrates, once");
    }

    // Words typed while the account is not known (a conversation reopened before Messenger's chats load) are the user's
    // own: they stay in the box, are joined to what the account has saved once it is known, and are saved as that
    // account's. Nothing typed is dropped, here or in another conversation, and nothing is saved before an account can
    // own it.
    private static async Task TypedWhileUnknownSurvivesAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string saved = "messenger:has-a-saved-draft", other = "messenger:typed-elsewhere";
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, saved, A), "draft", saved, new Draft("Saved for A", null, null));
        f.Identity.Messenger = null; await f.Owners.RefreshAsync();
        using var composer = f.Composer();
        await composer.SelectAsync(saved);
        composer.Text = "Typed while unknown";
        // Kept in a row of its own for no account, which is no failure to save and no reason to say so.
        Check(await composer.FlushDraftAsync(saved) && composer.DraftStorageStatus == "Text drafts saved." && Unfiled(f) == 1);
        // A second conversation typed in meanwhile, then left, and one with nothing but the start of a word.
        await composer.SelectAsync(other);
        composer.Text = "Typed elsewhere";
        await composer.SelectAsync(saved);
        Check(composer.Text == "Typed while unknown");
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady && composer.Text.Contains("Saved for A"));
        Check(composer.Text == "Saved for A" + Environment.NewLine + "Typed while unknown");
        Check(await composer.FlushDraftAsync(saved));
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, saved, A), "draft", saved) is { } filed
            && filed.Text == "Saved for A" + Environment.NewLine + "Typed while unknown");
        // The words typed in the other conversation were filed under the account the moment it was known.
        await WaitAsync(() => f.Store.Values.Count >= 2);
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, other, A), "draft", other) is { Text: "Typed elsewhere" });
        // Nothing was ever filed under the profile alone, where any account's lookup could have found it.
        Check(await f.State.ReadAsync<Draft>(profile, "draft", saved) is null && await f.State.ReadAsync<Draft>(profile, "draft", other) is null);
        // And the rows kept for no account are gone once the account has them.
        await WaitAsync(() => Unfiled(f) == 0);
        Check(Unfiled(f) == 0 && f.Sender.Sends == 0);
        Console.WriteLine("PASS Words typed while the Messenger account is not known stay in the box and in other conversations, and are saved as the account's once it is known");
    }

    // Staged photos are the same thread under another account: another entry, and nothing at all while the account is
    // unknown.
    private static void StagedAttachments()
    {
        var identity = new Identity { Messenger = A };
        var owners = new DraftOwners(identity);
        owners.RefreshAsync().GetAwaiter().GetResult();
        var staged = new StagedByConversation<List<string>>(owners);
        staged[Group] = ["photo staged as A"];
        staged["google-direct:g"] = ["google photo"];
        Check(staged.TryGetValue(Group, out var mine) && mine[0] == "photo staged as A");

        identity.Messenger = B; owners.RefreshAsync().GetAwaiter().GetResult();
        Check(!staged.TryGetValue(Group, out _) && !staged.ContainsKey(Group) && !staged.Remove(Group) && staged.CanHold(Group));
        staged[Group] = ["photo staged as B"];
        Check(staged.TryGetValue(Group, out var theirs) && theirs[0] == "photo staged as B");
        Check(staged.TryGetValue("google-direct:g", out var google) && google[0] == "google photo");

        identity.Messenger = A; owners.RefreshAsync().GetAwaiter().GetResult();
        Check(staged.TryGetValue(Group, out var back) && back[0] == "photo staged as A");

        identity.Messenger = null; owners.RefreshAsync().GetAwaiter().GetResult();
        Check(!staged.CanHold(Group) && !staged.TryGetValue(Group, out _) && !staged.ContainsKey(Group));
        var refused = false;
        try { staged[Group] = ["photo staged for nobody"]; } catch (InvalidOperationException) { refused = true; }
        Check(refused && staged.CanHold("google-direct:g") && staged.Count == 3);
        // Moved between windows, it moves as the signed-in account's.
        identity.Messenger = A; owners.RefreshAsync().GetAwaiter().GetResult();
        Check(staged.Remove(Group, out var moved) && moved[0] == "photo staged as A" && !staged.ContainsKey(Group));
        Console.WriteLine("PASS Staged photos for a Messenger thread belong to the account that staged them, and cannot be staged or found while it is unknown");
    }

    // A send takes its photos out of the list it took them from, whichever account the lookup reads while the upload
    // runs: the account reads unknown or another one (every change of the chats asks again), and looking the list up by
    // account would then find nothing to take them out of, so they would be staged again and sent a second time.
    private static void SentPhotosDoNotComeBack()
    {
        var identity = new Identity { Messenger = A };
        var owners = new DraftOwners(identity);
        void Refresh() => owners.RefreshAsync().GetAwaiter().GetResult();
        Refresh();
        var staged = new StagedByConversation<List<string>>(owners);
        staged[Group] = ["photo one", "photo two"];
        Check(staged.TryGetValue(Group, out var set));
        var batch = set!.ToArray();
        // During the upload the account reads unknown...
        identity.Messenger = null; Refresh();
        Check(!staged.Remove(Group) && staged.Count == 1);
        set.RemoveAll(photo => batch.Contains(photo));
        Check(set.Count == 0 && staged.RemoveInstance(set) && staged.Count == 0);
        // ...and then as another account, then back as the one that staged them: nothing is there to send again.
        identity.Messenger = B; Refresh();
        Check(!staged.TryGetValue(Group, out _) && staged.CanHold(Group));
        identity.Messenger = A; Refresh();
        Check(!staged.TryGetValue(Group, out _) && !staged.ContainsKey(Group) && staged.Count == 0);
        // Photos staged since, in another conversation or after the send, are not let go with it.
        staged["google-direct:g"] = ["google photo"];
        staged[Group] = ["staged after"];
        staged.TryGetValue(Group, out var later);
        Check(!staged.RemoveInstance(set) && staged.Count == 2 && staged.RemoveInstance(later!) && staged.Count == 1);
        Console.WriteLine("PASS Photos a send took out of the strip stay out whatever the Messenger account reads meanwhile, so they cannot be sent twice");
    }

    // Quitting while the account is not known keeps the words: typed in a conversation, or a message that was in its
    // Undo send wait. They are kept for no account, say nothing misleading, and are filed to the account the next time
    // it is known, in this run or the next, joined to what the account had saved and without a copy left behind.
    private static async Task FilingAgainDoesNotRepeatWordsAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string chat = "messenger:filed-twice";
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, chat, A), "draft", chat, new Draft("Saved for A", null, null));
        f.Identity.Messenger = null; await f.Owners.RefreshAsync();
        using (var composer = f.Composer())
        {
            await composer.SelectAsync(chat);
            composer.Text = "Typed before the account was known";
            Check(await composer.FlushDraftsAsync() && Unfiled(f) == 1);
        }
        // The words are filed, but the row they came from cannot be let go: the next look files the same row again.
        var failures = 1;
        f.Store.FailWrite = key => key.StartsWith("draft-unfiled:", StringComparison.Ordinal) && failures-- > 0;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        Check(Unfiled(f) == 1);
        await f.Owners.RefreshAsync();
        Check(Unfiled(f) == 0);
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, chat, A), "draft", chat) is { } filed &&
            filed.Text == "Saved for A" + Environment.NewLine + "Typed before the account was known");
        Console.WriteLine("PASS Words filed to the account a second time, after the row they came from could not be let go, are not repeated in its draft");

        // The draft is sent, or edited, between the filing whose remove failed and the next look: the row's words do
        // not come back.
        foreach (var (sentChat, after) in new[] { ("messenger:filed-then-sent", (string?)null), ("messenger:filed-then-edited", "Edited after filing") })
        {
            f.Identity.Messenger = null; await f.Owners.RefreshAsync();
            using (var composer = f.Composer())
            {
                await composer.SelectAsync(sentChat);
                composer.Text = "Typed before the account was known";
                Check(await composer.FlushDraftsAsync() && Unfiled(f) == 1);
            }
            failures = 1;
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            Check(Unfiled(f) == 1);
            var under = DraftOwners.FileUnder(profile, sentChat, A);
            if (after is null) await f.State.RemoveAsync(under, "draft", sentChat);
            else await f.State.WriteAsync(under, "draft", sentChat, new Draft(after, null, null));
            await f.Owners.RefreshAsync();
            Check(Unfiled(f) == 0);
            var now = await f.State.ReadAsync<Draft>(under, "draft", sentChat);
            Check(after is null ? now is null : now?.Text == after);
        }
        Console.WriteLine("PASS A row filed once is not filed again after the draft it went into was sent or edited");

        // Filing fails partway, then the draft is sent (removed) before the next look. Twice rather than none: when the
        // note that the row was filed cannot be written, the words were in the draft it was sent with and come back
        // once; when the draft itself cannot be written, nothing was noted and the next look files them. Either way the
        // words are never lost.
        foreach (var failing in new[] { "draft-filed:", "draft:" })
        {
            var noteChat = "messenger:note-fails-" + failing.TrimEnd(':');
            f.Identity.Messenger = null; await f.Owners.RefreshAsync();
            using (var composer = f.Composer())
            {
                await composer.SelectAsync(noteChat);
                composer.Text = "Typed before the account was known";
                Check(await composer.FlushDraftsAsync() && Unfiled(f) == 1);
            }
            var under = DraftOwners.FileUnder(profile, noteChat, A);
            var draftKey = PrivateState.KeyOf(under, "draft", noteChat);
            var once = 1;
            f.Store.FailWrite = key => (failing == "draft:" ? key == draftKey : key.StartsWith(failing, StringComparison.Ordinal)) && once-- > 0;
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            // The failing write was reached and the row kept.
            Check(once == 0 && Unfiled(f) == 1);
            var sentWith = (await f.State.ReadAsync<Draft>(under, "draft", noteChat))?.Text;
            await f.State.RemoveAsync(under, "draft", noteChat);
            await f.Owners.RefreshAsync();
            Check(Unfiled(f) == 0);
            // The draft was written before its note, so it held the words only when the note was what failed;
            // afterwards they are there once.
            var now = (await f.State.ReadAsync<Draft>(under, "draft", noteChat))?.Text;
            Check(sentWith == (failing == "draft:" ? null : "Typed before the account was known") && now == "Typed before the account was known");
        }
        f.Store.FailWrite = null;
        Console.WriteLine("PASS A row whose filing could not be noted or written is filed again at a later look: its words may come back once, and are never lost");
    }

    private static async Task UnfiledWordsSurviveAQuitAsync(bool nextRun)
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string typed = "messenger:typed-at-quit", returned = "messenger:held-at-quit";
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, typed, A), "draft", typed, new Draft("Saved for A", null, null));
        f.Identity.Messenger = null; await f.Owners.RefreshAsync();
        using (var composer = f.Composer())
        {
            await composer.SelectAsync(typed);
            composer.Text = "Typed before the account was known";
            Check(composer.SelectReply(typed, "m7", "Reply target"));
            await composer.SelectAsync("google-direct:elsewhere");
            // The message that was held when quit came: out of the outbox already, back as a draft with its reply.
            Check(await composer.ReturnHeldAsync(new OutgoingMessage("l1", returned, "Held at quit", DateTimeOffset.UtcNow, OutgoingState.Held, ReplyToId: "m9")));
            // The quit-time save is a success, and says so.
            Check(await composer.FlushDraftsAsync() && composer.DraftsSaved && composer.DraftStorageStatus == "Text drafts saved.");
            Check(Unfiled(f) == 2);
        }
        // Nowhere an account's lookup, or the profile's, could have found them.
        Check(await f.State.ReadAsync<Draft>(profile, "draft", returned) is null && await f.State.ReadAsync<Draft>(profile, "draft", typed) is null);
        foreach (var account in new[] { A, B })
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, returned, account), "draft", returned) is null);
        Check(f.Sender.Sends == 0);

        var owners = f.Owners;
        if (nextRun) owners = new DraftOwners(f.Identity, null, f.State, f.Log.Add);
        f.Identity.Messenger = A;
        Check(await owners.RefreshAsync() == A);
        Check(Unfiled(f) == 0 && f.Log.Contains("drafts unfiled filed=2"));
        var filed = await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, typed, A), "draft", typed);
        Check(filed is not null && filed.Text == "Saved for A" + Environment.NewLine + "Typed before the account was known" && filed.ReplyId == "m7");
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, returned, A), "draft", returned) is { Text: "Held at quit", ReplyId: "m9" });
        Check(await f.State.ReadAsync<Draft>(profile, "draft", returned) is null);
        // Another account does not get them, and filing again adds nothing.
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, returned, B), "draft", returned) is null);
        f.Identity.Messenger = B; Check(await owners.RefreshAsync() == B);
        f.Identity.Messenger = A; Check(await owners.RefreshAsync() == A);
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, typed, A), "draft", typed) is { } again && again.Text == filed!.Text);
        using (var open = new ComposerViewModel(f.Sender, f.Outbox, f.Sender, f.State, null, null, null, owners) { IsLive = true })
        {
            await open.SelectAsync(returned);
            Check(open.Text == "Held at quit" && open.HasReply);
        }
        Console.WriteLine($"PASS Words typed, or a held message returned, while the Messenger account is unknown are kept for no account and filed to it once known ({(nextRun ? "next run" : "same run, composer gone")})");
    }

    // The list's rows are read at launch. A draft sent or cleared this session must not come back from them when the
    // account changes and comes back.
    private static async Task ListLineIsNotStaleAfterAnAccountChangeAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, Group, A), "draft", Group, new Draft("Written last week", null, null));
        var index = new ComposerDrafts(f.Owners);
        await index.LoadAsync(f.State, profile);
        Check(index.For(Group) == "Written last week");
        var changes = 0;
        index.Changed += (_, _) => changes++;
        using (var composer = f.Composer(index))
        {
            await composer.SelectAsync(Group);
            Check(composer.Text == "Written last week");
            composer.Text = "";
            await composer.SelectAsync("google-direct:elsewhere");
        }
        Check(index.For(Group) is null && await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is null);
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        await WaitAsync(() => changes >= 4);
        // Counted from before the change: the account changing is announced inside RefreshAsync, and the reread can be
        // done by the time it returns, so a count taken after it would wait for a third change that never comes.
        var before = changes;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await WaitAsync(() => changes >= before + 2);
        await Task.Delay(50);
        Check(index.For(Group) is null);
        Console.WriteLine("PASS A draft cleared this session does not come back to the list when the Messenger account changes and returns");
    }

    // The conversation is opened again for an account change: what is typed while that runs is kept, joined to the new
    // account's own draft, instead of being replaced by it.
    private static async Task TypingDuringAReselectIsKeptAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, Group, B), "draft", Group, new Draft("Saved for B", null, null));
        using var composer = f.Composer();
        await composer.SelectAsync(Group);
        composer.Text = "A's words";
        // A keystroke arrives while B's draft is being read.
        void TypeWhenRead(string account, string words)
        {
            var row = PrivateState.KeyOf(DraftOwners.FileUnder(profile, Group, account), "draft", Group);
            f.Store.OnRead = key => { if (key != row) return; f.Store.OnRead = null; composer.Text = words; };
        }
        TypeWhenRead(B, "typed meanwhile");
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady);
        Check(composer.Text == "Saved for B" + Environment.NewLine + "typed meanwhile");
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is { Text: "A's words" });
        // Back to the first account, with another keystroke on the way: both are there, and the typed words are saved
        // as its.
        TypeWhenRead(A, "and more");
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady && composer.Text.Contains("A's words"));
        Check(composer.Text == "A's words" + Environment.NewLine + "and more" && f.Sender.Sends == 0);
        Check(await composer.FlushDraftAsync(Group));
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is { } mine && mine.Text == composer.Text);
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group) is { } theirs && theirs.Text == "Saved for B" + Environment.NewLine + "typed meanwhile");
        Console.WriteLine("PASS Words typed while a conversation is opened again for an account change are kept beside the account's own draft");
    }

    // Whether a profile's draft owners were attributed is looked up once a run, not at every load of the list; again
    // only when the Messenger account is not the one it was looked up under.
    private static async Task MarkerIsReadOncePerRunAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = null;
        var index = new ComposerDrafts(f.Owners);
        int Reads() => f.Store.Reads.Count(key => key.StartsWith("draft-owner:", StringComparison.Ordinal));
        // No Messenger conversation listed: nothing to attribute, nothing read.
        for (var i = 0; i < 4; i++) Check(!await index.ClaimUnownedAsync(f.State, profile, ["google-direct:only"]));
        Check(Reads() == 0);
        // Listed, with no account to give them to: looked for once, however often the list loads.
        for (var i = 0; i < 5; i++) Check(!await index.ClaimUnownedAsync(f.State, profile, ["messenger:listed"]));
        Check(Reads() == 1);
        // An account signed in is a different look, and then the marker is written and read no more.
        f.Identity.Messenger = A;
        Check(!await index.ClaimUnownedAsync(f.State, profile, ["messenger:listed"]));
        var after = Reads();
        for (var i = 0; i < 5; i++) await index.ClaimUnownedAsync(f.State, profile, ["messenger:listed"]);
        Check(after <= 3 && Reads() == after);
        Console.WriteLine("PASS Whether the drafts were attributed is read once a run for a profile, not at every load of the list");
    }

    private static string RowKey(string profile, string account, string chat) => PrivateState.KeyOf(DraftOwners.FileUnder(profile, chat, account), "draft", chat);

    // The text of a conversation's row of words kept for no account, read as stored (the checks mirror its shape, not
    // its type).
    private static string? UnfiledText(Rig f, string chat)
    {
        foreach (var (key, value) in f.Store.Values)
        {
            if (!key.StartsWith("draft-unfiled:", StringComparison.Ordinal)) continue;
            var row = System.Text.Json.JsonDocument.Parse(value).RootElement;
            if (row.GetProperty("ChatId").GetString() == chat) return row.GetProperty("Text").GetString();
        }
        return null;
    }

    // Storage failing while the Messenger account signs out or changes must not cost the words written as the account
    // that left: they stay held (not shown to the account now shown), come back when their account does, and are saved
    // as soon as storage allows, by the next save of anything or by the save at quit.
    private static async Task FailedSaveOnAnAccountChangeKeepsTheWordsAsync()
    {
        // Another account signs in while storage is unavailable; storage recovers, and the next save writes the words
        // as the first's.
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            using var composer = f.Composer();
            await composer.SelectAsync(Group);
            composer.Text = "Words written as A";
            Check(composer.SelectReply(Group, "m1", "A's reply target"));
            f.Store.FailWrite = _ => true;
            f.Identity.Messenger = B; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.Text == "" && !composer.HasReply);
            Check(composer.Text == "" && !composer.HasReply && composer.ChatId == Group);
            Check(composer.HasDrafts && !await composer.FlushDraftsAsync() && !composer.DraftsSaved);
            Check(!f.Store.Values.ContainsKey(RowKey(profile, A, Group)));
            f.Store.FailWrite = null;
            composer.Text = "Words written as B";
            Check(await composer.FlushDraftAsync(Group) && composer.DraftsSaved);
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is { Text: "Words written as A", ReplyId: "m1" });
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group) is { Text: "Words written as B" });
            Check(f.Sender.Sends == 0);
        }
        // The first account is back before storage is: its words are there as they were, with the reply, and still not
        // B's.
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            using var composer = f.Composer();
            await composer.SelectAsync(Group);
            composer.Text = "Words written as A";
            Check(composer.SelectReply(Group, "m1", "A's reply target"));
            f.Store.FailWrite = _ => true;
            f.Identity.Messenger = B; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.Text == "");
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.Text.Length > 0);
            Check(composer.Text == "Words written as A" && composer.HasReply && composer.ReplyPreview == "A's reply target");
            f.Store.FailWrite = null;
            Check(await composer.FlushDraftAsync(Group));
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is { Text: "Words written as A", ReplyId: "m1" });
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group) is null && f.Sender.Sends == 0);
        }
        // Signed out meanwhile, and then quitting once storage is back: the quit's save writes them.
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            using var composer = f.Composer();
            await composer.SelectAsync(Group);
            composer.Text = "Written before signing out";
            f.Store.FailWrite = _ => true;
            f.Identity.Messenger = null; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.Text.Length == 0);
            Check(composer.HasDrafts && !await composer.FlushDraftsAsync() && !composer.DraftsSaved);
            f.Store.FailWrite = null;
            Check(await composer.FlushDraftsAsync() && composer.DraftsSaved);
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is { Text: "Written before signing out" });
        }
        Console.WriteLine("PASS Words whose save failed when the Messenger account changed are held for their account and saved when storage allows");
    }

    // Words typed while the account was unknown are joined to the account's saved draft only once that draft has been
    // read. When it cannot be read they stay unfiled (in memory and in the unfiled row), the saved draft is not
    // replaced by them, and they are joined the next time it can be.
    private static async Task UnreadableDraftIsNotReplacedByFiledWordsAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        const string open = "messenger:filed-while-open", elsewhere = "messenger:filed-while-away";
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, open, A), "draft", open, new Draft("Older saved", null, null));
        await f.State.WriteAsync(DraftOwners.FileUnder(profile, elsewhere, A), "draft", elsewhere, new Draft("Older elsewhere", null, null));
        var saved = f.Store.Values[RowKey(profile, A, open)].ToArray();
        var savedElsewhere = f.Store.Values[RowKey(profile, A, elsewhere)].ToArray();
        f.Identity.Messenger = null; await f.Owners.RefreshAsync();
        using var composer = f.Composer();
        await composer.SelectAsync(elsewhere);
        composer.Text = "Typed elsewhere";
        await composer.SelectAsync(open);
        composer.Text = "Carried words";
        Check(await composer.FlushDraftAsync(open) && UnfiledText(f, open) == "Carried words");
        f.Store.FailRead = key => key == RowKey(profile, A, open) || key == RowKey(profile, A, elsewhere);
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await WaitAsync(() => composer.IsReady && composer.DraftStorageStatus.StartsWith("Couldn't bring back the saved draft", StringComparison.Ordinal));
        // In the box, still sendable as the account's, and saved nowhere under it.
        Check(composer.Text == "Carried words" && composer.IsReady);
        Check(await composer.FlushDraftAsync(open) && await composer.FlushDraftsAsync());
        await Task.Delay(500);
        Check(f.Store.Values[RowKey(profile, A, open)].SequenceEqual(saved) && f.Store.Values[RowKey(profile, A, elsewhere)].SequenceEqual(savedElsewhere));
        Check(Unfiled(f) == 2 && UnfiledText(f, open) == "Carried words" && UnfiledText(f, elsewhere) == "Typed elsewhere");
        Check(!f.Log.Any(line => line.StartsWith("drafts unfiled", StringComparison.Ordinal)));
        // The draft can be read again: opening the conversation joins the words to it, and then they are the account's.
        f.Store.FailRead = null;
        await composer.SelectAsync(elsewhere);
        Check(composer.Text == "Older elsewhere" + Environment.NewLine + "Typed elsewhere");
        await composer.SelectAsync(open);
        Check(composer.Text == "Older saved" + Environment.NewLine + "Carried words");
        Check(await composer.FlushDraftsAsync());
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, open, A), "draft", open) is { } joined && joined.Text == "Older saved" + Environment.NewLine + "Carried words");
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, elsewhere, A), "draft", elsewhere) is { } away && away.Text == "Older elsewhere" + Environment.NewLine + "Typed elsewhere");
        Check(Unfiled(f) == 0 && f.Sender.Sends == 0);
        Console.WriteLine("PASS Words typed while the Messenger account was unknown stay unfiled, and never replace its saved draft, until that draft has been read");
    }

    // Clearing drafts clears the words kept for no account too: they would otherwise be filed back to the account at
    // the next run.
    private static async Task ClearedUnfiledWordsStayClearedAsync()
    {
        const string typed = "messenger:typed-then-cleared", reset = "messenger:typed-then-reset";
        // Settings > Clear saved drafts, in the run after the words were kept.
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = null; await f.Owners.RefreshAsync();
            using (var before = f.Composer())
            {
                await before.SelectAsync(typed);
                before.Text = "Words kept for nobody";
                Check(await before.FlushDraftAsync(typed) && Unfiled(f) == 1);
            }
            var nextRun = new DraftOwners(f.Identity, null, f.State, f.Log.Add);
            using (var after = new ComposerViewModel(f.Sender, f.Outbox, f.Sender, f.State, null, null, null, nextRun) { IsLive = true })
            {
                Check(await after.ClearSavedDraftsAsync());
                Check(Unfiled(f) == 0);
            }
            f.Identity.Messenger = A;
            Check(await nextRun.RefreshAsync() == A);
            Check(Unfiled(f) == 0 && !f.Log.Any(line => line.StartsWith("drafts unfiled", StringComparison.Ordinal)));
            Check(f.Store.Values.Keys.All(key => !key.StartsWith("draft:", StringComparison.Ordinal)));
        }
        // The same composer: its quit-time save does not write them again.
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = null; await f.Owners.RefreshAsync();
            using var composer = f.Composer();
            await composer.SelectAsync(typed);
            composer.Text = "Words kept for nobody";
            Check(await composer.FlushDraftAsync(typed) && Unfiled(f) == 1);
            await composer.SelectAsync("google-direct:elsewhere");
            Check(await composer.ClearSavedDraftsAsync() && Unfiled(f) == 0);
            Check(await composer.FlushDraftsAsync() && Unfiled(f) == 0);
        }
        // A reset of the conversations that match (the Google reset) lets go of theirs and no others'.
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            f.Identity.Messenger = null; await f.Owners.RefreshAsync();
            using var composer = f.Composer();
            await composer.SelectAsync(reset);
            composer.Text = "Words in the conversation reset";
            Check(await composer.FlushDraftAsync(reset) && Unfiled(f) == 1);
            await composer.SelectAsync(typed);
            composer.Text = "Words in another conversation";
            Check(await composer.FlushDraftAsync(typed) && Unfiled(f) == 2);
            await composer.SelectAsync("google-direct:elsewhere");
            await composer.ForgetDraftsAsync(profile, [reset], id => id == reset);
            Check(Unfiled(f) == 1 && UnfiledText(f, typed) == "Words in another conversation" && UnfiledText(f, reset) is null);
            Check(await composer.FlushDraftsAsync() && Unfiled(f) == 1);
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            await WaitAsync(() => Unfiled(f) == 0);
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, reset, A), "draft", reset) is null);
            Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, typed, A), "draft", typed) is { Text: "Words in another conversation" });
        }
        Console.WriteLine("PASS Cleared drafts take the words kept for no account with them, so none comes back at the next run");
    }

    // Words sent are gone from the unfiled row as well, even when the account's draft row cannot be written, so they do
    // not come back.
    private static async Task SentWordsDoNotComeBackFromTheUnfiledRowAsync()
    {
        var f = Fixture();
        f.Sender.Succeed = true;
        var profile = (await f.State.ProfileAsync())!;
        const string chat = "messenger:sent-from-unfiled";
        f.Identity.Messenger = null; await f.Owners.RefreshAsync();
        using (var composer = f.Composer())
        {
            await composer.SelectAsync(chat);
            composer.Text = "Words that are sent";
            Check(await composer.FlushDraftAsync(chat) && Unfiled(f) == 1);
            // The account's rows cannot be written (those kept for no account can), so nothing ever replaces the
            // unfiled row.
            f.Store.FailWrite = key => key.StartsWith("draft:", StringComparison.Ordinal);
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            await WaitAsync(() => composer.IsReady && composer.SendCommand.CanExecute(null));
            Check(composer.Text == "Words that are sent" && composer.SendCommand.CanExecute(null));
            await composer.SendCommand.ExecuteAsync(null);
            Check(f.Sender.Sends == 1);
            Check(Unfiled(f) == 0);
            f.Store.FailWrite = null;
        }
        // Nothing is left to be filed at the next run.
        var nextRun = new DraftOwners(f.Identity, null, f.State, f.Log.Add);
        Check(await nextRun.RefreshAsync() == A);
        Check(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, chat, A), "draft", chat) is null && Unfiled(f) == 0);
        Console.WriteLine("PASS A send takes the words out of the row kept for no account, whether or not the draft could be saved");
    }

    // Until done, or a failure naming the line: the waits are what the checks after them stand on. As 400 delays of 5
    // ms (each about 15 ms on Windows), one that never came true cost six seconds and let its check pass without it.
    private static async Task WaitAsync(Func<bool> done, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(4)) throw new Exception($"Draft owner wait at DraftOwnerChecks.cs:{line} never came true");
            await Task.Delay(5);
        }
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Draft owner assertion failed at DraftOwnerChecks.cs:{line}"); }

    private static Rig Fixture() => new();

    // Mirrors the stored shape of the drafts' own (internal) record, SavedDraft.
    private sealed record Draft(string Text, string? ReplyId, string? ReplyPreview);

    private sealed class Rig
    {
        public readonly Store Store = new();
        public readonly PrivateState State;
        public readonly Identity Identity = new();
        public readonly List<string> Log = [];
        public readonly DraftOwners Owners;
        public readonly Backend Sender = new();
        public readonly Outbox Outbox;
        public Rig()
        {
            State = new PrivateState(Store, new ProfileTokens());
            Owners = new DraftOwners(Identity, null, State, Log.Add);
            Outbox = new Outbox(Sender, [], Quick.Lookup);
        }
        // A fresh composer, as a window opened after a sign-in has: nothing carried over but what is stored.
        public ComposerViewModel Composer(ComposerDrafts? index = null) =>
            new(Sender, Outbox, Sender, State, null, index, null, Owners) { IsLive = true };
    }

    private sealed class Identity : IServerIdentity
    {
        public string? Messenger;
        public bool GooglePaired => true;
        public event EventHandler? Changed { add { } remove { } }
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerIdentity(true, "synthetic-profile", Messenger is null ? [] : [new(MessengerModels.Account, Messenger)]));
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ProfileTokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-profile");
    }

    // Accepts the permission check and the reply target; every send is counted, and none is expected.
    private sealed class Backend : IMessageSender, IMessageActions
    {
        public int Sends;
        // A send the service accepts, for the checks that send; every other check expects no send at all.
        public bool Succeed;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, ""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Sends++;
            return Succeed ? Task.FromResult(new SendReceipt(chatId, "pending-" + Sends)) : throw new NotSupportedException();
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MessageActionOptions(true, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
    }

    private sealed class Store : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public int Writes;
        public readonly List<string> Reads = [];
        // Called with the key of each read, before it is answered: a keystroke that arrives while a row is read.
        public Action<string>? OnRead;
        // Storage that fails: the rows (by key) that cannot be written or removed, and those that cannot be read.
        public Func<string, bool>? FailWrite, FailRead;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            Reads.Add(key); OnRead?.Invoke(key);
            if (FailRead?.Invoke(key) == true) return Task.FromException<byte[]?>(new IOException("Synthetic storage failure."));
            return Task.FromResult(Values.GetValueOrDefault(key));
        }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            if (FailWrite?.Invoke(key) == true) return Task.FromException(new IOException("Synthetic storage failure."));
            Values[key] = value; Writes++; return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            if (FailWrite?.Invoke(key) == true) return Task.FromException(new IOException("Synthetic storage failure."));
            Values.Remove(key); return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }
}
