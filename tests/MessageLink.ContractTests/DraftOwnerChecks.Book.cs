using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The drafts as one module (ComposerDrafts), with no composer built: a box stands in for each window's composer. What
// it does is only what a composer does with its box (hand the words it leaves to the drafts, show what they open, say
// when words were typed); everything checked here is the drafts' own.
internal static partial class DraftOwnerChecks
{
    public static async Task RunBookAsync()
    {
        await TwoWindowsHoldOneDraftAsync();
        await HeldSendReturnsToAConversationNoBoxHoldsAsync();
        await AccountSwitchDuringARestoreAsync();
        await UndoAfterTheWindowClosedAsync();
        Console.WriteLine("PASS The drafts keep one copy of a conversation for every window, take held sends into conversations no window shows, open again as an account that changed during a restore, and undo a send whose window has closed");
        await RepliesAsync();
        Console.WriteLine("PASS A draft's reply: one put back never replaces one chosen since, Send later lets go of only the one it kept, the box holding it hears each change, and a reply with no kept words shows Earlier message without saving it");
    }

    // The reply a draft answers is the drafts' own. A reply that comes back with words (an undone or refused send, an edited
    // scheduled message) never replaces one chosen since; Send later lets go of only the reply it kept; the box holding the
    // conversation hears each change and no other does; and the strip's line stands in for words that weren't kept.
    private static async Task RepliesAsync()
    {
        const string X = "google-direct:replies", Y = "google-direct:replies-unboxed";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        var box = new Box(book, f);
        await box.OpenAsync(X);
        var profile = (await f.State.ProfileAsync())!;
        var heard = box.RepliesHeard;
        BookCheck(book.ReplyOf(X) is null && book.ReplyLine(X) == "");

        book.ChooseReply(X, new("m1", "What was said"));
        BookCheck(book.ReplyLine(X) == "What was said" && box.RepliesHeard == heard + 1);
        book.PutBackReply(X, new("m2", null));
        BookCheck(book.ReplyOf(X) == new DraftReply("m1", "What was said") && box.RepliesHeard == heard + 1);
        BookCheck(book.TakeReply(X) == new DraftReply("m1", "What was said") && book.ReplyOf(X) is null && box.RepliesHeard == heard + 2);
        book.PutBackReply(X, new("m2", null));
        BookCheck(book.ReplyLine(X) == "Earlier message" && box.RepliesHeard == heard + 3);
        book.PutBackReply(X, null);
        BookCheck(book.ReplyOf(X)?.MessageId == "m2" && box.RepliesHeard == heard + 3);

        // Choosing the same reply again is heard too: it puts the caret back in the box.
        book.ChooseReply(X, new("m2", null));
        BookCheck(box.RepliesHeard == heard + 4);
        heard++;
        // A draft saved before "Earlier message" carries the older stand-in (the phone's too): shown as the new one.
        book.ChooseReply(X, new("m3", "Reply to an earlier message"));
        BookCheck(book.ReplyLine(X) == "Earlier message" && box.RepliesHeard == heard + 4);
        // Send later lets go of the reply it kept, and not of one chosen while it was being kept.
        book.LetGoOfReply(X, new("m2", null));
        BookCheck(book.ReplyOf(X)?.MessageId == "m3");
        book.LetGoOfReply(X, new("m3", "Reply to an earlier message"));
        BookCheck(book.ReplyOf(X) is null && box.RepliesHeard == heard + 5);

        // A conversation no box holds keeps its reply, and no box hears of it.
        book.PutBackReply(Y, new("m4", null));
        BookCheck(book.ReplyLine(Y) == "Earlier message" && box.RepliesHeard == heard + 5);

        // The stand-in is shown only: the draft keeps the words it was saved with, or none.
        book.PutBackReply(X, new("m5", null));
        box.Type("Words");
        BookCheck(await book.FlushAsync(X, box) && await f.State.ReadAsync<SavedDraft>(profile, "draft", X) is { Text: "Words", ReplyId: "m5", ReplyPreview: null });
        book.CancelReply(X);
        BookCheck(await book.FlushAsync(X, box) && await f.State.ReadAsync<SavedDraft>(profile, "draft", X) is { Text: "Words", ReplyId: null });
    }

    // A conversation moves from the main window to a window of its own: the second box opens it from the one copy held
    // (no read of the store), what it writes is what is saved, and the first box writes nothing over it after.
    private static async Task TwoWindowsHoldOneDraftAsync()
    {
        const string X = "google-direct:two-windows";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        var main = new Box(book, f); var window = new Box(book, f);
        var profile = (await f.State.ProfileAsync())!;
        Task<Draft?> Row() => f.State.ReadAsync<Draft>(profile, "draft", X);

        await main.OpenAsync(X);
        main.Type("Written in the main window");
        await main.ReleaseAsync(X);
        BookCheck((await Row())?.Text == "Written in the main window" && main.Open is null);

        var reads = f.Store.Reads.Count;
        await window.OpenAsync(X);
        BookCheck(window.Text == "Written in the main window" && f.Store.Reads.Count == reads);
        window.Type("Changed in its own window");
        BookCheck(await book.FlushAsync(X, window) && (await Row())?.Text == "Changed in its own window");
        // Quitting from the main window saves every draft: none of them is the words it held before.
        BookCheck(await book.FlushAllAsync(main) && (await Row())?.Text == "Changed in its own window");
        // Words a send in the main window gave back go to the box that holds the conversation now.
        book.Restore(main, X, "Came back");
        BookCheck(window.Text == "Changed in its own window" + Environment.NewLine + "Came back" && main.Text == "");
        // The window closes: what its box held is the conversation's draft, which the main window opens again.
        window.Close();
        await main.OpenAsync(X);
        BookCheck(main.Text == window.Text);
        main.Close();
    }

    // Undo send at quit, for a conversation no window shows: the saved draft is read first and the words follow it. A
    // Messenger conversation with no account known keeps them for none, and they are the account's once it is known.
    private static async Task HeldSendReturnsToAConversationNoBoxHoldsAsync()
    {
        const string X = "google-direct:held-while-away", Y = "google-direct:shown-instead";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        var box = new Box(book, f);
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", X, new Draft("Saved before quitting", null, null));
        await box.OpenAsync(Y);
        box.Type("Typed in another conversation");

        BookCheck(await book.ReturnHeldAsync(box, Held(X, "Held at quit")));
        BookCheck((await f.State.ReadAsync<Draft>(profile, "draft", X))?.Text == "Saved before quitting" + Environment.NewLine + "Held at quit");
        BookCheck(box.Text == "Typed in another conversation" && box.Open == Y);

        // Signed out of Messenger: kept for no account, and under none.
        BookCheck(await book.ReturnHeldAsync(box, Held(Group, "Held while signed out")));
        BookCheck(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is null);
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await WaitAsync(() => f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group).Result?.Text == "Held while signed out");
        box.Close();

        static OutgoingMessage Held(string chat, string words) => new("local:" + Guid.NewGuid().ToString("N"), chat, words, DateTimeOffset.UtcNow, OutgoingState.Rejected);
    }

    // The account changes while a conversation's saved draft is read: what the read brings back was written as the
    // account before, so it is not the new one's to send, and opening again as the new one shows that one's (none), A's
    // row untouched.
    private static async Task AccountSwitchDuringARestoreAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        var rowA = DraftOwners.FileUnder(profile, Group, A);
        await f.State.WriteAsync(rowA, "draft", Group, new Draft("Written as A", null, null));
        var keyA = PrivateState.KeyOf(rowA, "draft", Group);
        f.Store.OnRead = key => { if (key == keyA && f.Identity.Messenger == A) { f.Identity.Messenger = B; _ = f.Owners.RefreshAsync(); } };

        // The drafts alone: the box shows A's words, and the drafts say they are not B's.
        {
            var book = new ComposerDrafts(f.Owners);
            var box = new Box(book, f);
            await box.OpenAsync(Group);
            BookCheck(box.Text == "Written as A" && !book.HeldAsSignedInAccount(Group));
            await box.OpenAsync(Group);
            BookCheck(box.Text == "" && book.HeldAsSignedInAccount(Group));
            BookCheck((await f.State.ReadAsync<Draft>(rowA, "draft", Group))?.Text == "Written as A");
            box.Close();
        }
        // A composer opens it again itself.
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        {
            using var composer = f.Composer();
            await composer.SelectAsync(Group);
            await WaitAsync(() => composer.IsReady && composer.ChatId == Group);
            BookCheck(composer.Text == "" && (await f.State.ReadAsync<Draft>(rowA, "draft", Group))?.Text == "Written as A");
            composer.Text = "B is typing";
            BookCheck(await composer.FlushDraftAsync(Group) && (await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group))?.Text == "B is typing");
        }
        f.Store.OnRead = null;
    }

    // A send from a window of its own waits for Undo, and the window closes: Undo still puts the words back, in the box
    // that holds the conversation now.
    private static async Task UndoAfterTheWindowClosedAsync()
    {
        const string X = "google-direct:undone-after-closing";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        using var main = f.Composer(book);
        var window = f.Composer(book);
        f.Outbox.Hold = TimeSpan.FromHours(1);
        await window.SelectAsync(X);
        window.Text = "Sent from its own window";
        _ = window.SendCommand.ExecuteAsync(null);
        await WaitAsync(() => f.Outbox.ForChat(X).Count == 1 && window.Text == "");
        window.Dispose();
        await main.SelectAsync(X);
        BookCheck(main.Text == "");
        BookCheck(f.Outbox.TryUndo(f.Outbox.ForChat(X).Single().LocalId));
        BookCheck(main.Text == "Sent from its own window" && f.Sender.Sends == 0);
        BookCheck(await main.FlushDraftAsync(X) && (await f.State.ReadAsync<Draft>((await f.State.ProfileAsync())!, "draft", X))?.Text == "Sent from its own window");
    }

    private static void BookCheck(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Draft book assertion failed at DraftOwnerChecks.Book.cs:{line}"); }

    // A window's composer as the drafts see it, doing with its box only what a composer does.
    private sealed class Box : IDraftBox
    {
        private readonly ComposerDrafts book;
        public Box(ComposerDrafts book, Rig f) { this.book = book; book.Attach(this, f.State, f.Owners); }
        public string? Open { get; private set; }
        public string Text = "";
        public bool Guarded { get; set; }
        string? IDraftBox.Open => Open;
        string IDraftBox.Words => Text;
        string IDraftBox.Box => Text;
        public void Show(string text) => Text = text;
        public void TakeRemote(string text) => Text = text;
        public int RepliesHeard;
        public void RepliesChanged() => RepliesHeard++;
        public void ReportStorage(string? status) { }
        public void RestoreSubmitted(string chatId, string submitted) => Text = ComposerDrafts.Follow(Text, submitted);
        public void ShowNotice(string notice) { }
        public Task<bool> ReturnHeldAsync(OutgoingMessage message) { Text = ComposerDrafts.Follow(Text, message.Text); return book.FlushAsync(message.ChatId, this); }
        public Task AccountChangedAsync(bool reopen) => reopen && Open is { } id ? OpenAsync(id) : Task.CompletedTask;

        // The words left go to the drafts, the drafts open the next conversation, and the box holds it once they have.
        public async Task OpenAsync(string? id)
        {
            var previous = Open;
            if (previous is not null) Leave(previous);
            Text = id is not null && book.HeldAsSignedInAccount(id) && book.Texts.TryGetValue(id, out var known) ? known : "";
            var shown = Text;
            if (previous is not null) await book.FlushAsync(previous, this);
            await book.OpenAsync(this, id, shown, () => true);
            Open = id;
        }
        public void Type(string text) { Text = text; book.Typed(this, Open!); }
        public async Task ReleaseAsync(string id)
        {
            Leave(id);
            await book.FlushAsync(id, this);
            Text = "";
            await book.ReleasedAsync(id, alone: false);
        }
        public void Close()
        {
            if (Open is { } id) { book.Texts[id] = Text; Open = null; }
            book.Detach(this, last: false);
        }
        private void Leave(string id) { if (Text.Length == 0) book.Texts.Remove(id); else book.Texts[id] = Text; Open = null; }
    }
}
