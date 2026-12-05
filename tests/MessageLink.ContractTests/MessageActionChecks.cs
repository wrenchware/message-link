using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class MessageActionChecks
{
    public static async Task RunAsync()
    {
        var passed = 0;
        var fake = new Fake();
        using (var outbox = new Outbox(fake))
        using (var composer = new ComposerViewModel(fake, outbox, fake))
        {
            await composer.SelectAsync("c");
            // The keyboard hint is the same sentence in every conversation. It is set through a conditional, so
            // classifying only literal strings would show it in the notice bar on all of them.
            Check(composer.Status.StartsWith("Enter to send", StringComparison.Ordinal) && composer.StatusIsAdvisory);
            Console.WriteLine("PASS The keyboard hint never reaches the notice bar"); passed++;
            composer.IsLive = true; composer.Text = "reply draft";
            Check(composer.SelectReply("c", "m", "original"));
            await composer.SelectAsync("other"); Check(!composer.HasReply);
            await composer.SelectAsync("c"); Check(composer.HasReply && composer.Text == "reply draft");
            await composer.SendCommand.ExecuteAsync(null);
            Check(outbox.ForChat("c").Single().ReplyToId == "m");
            composer.RestoreRejectedCommand.Execute(null);
            Check(composer.HasReply && composer.Text == "reply draft");
            // A reply chosen after the send was refused stays: Restore brings back the refused one only when none is chosen.
            composer.Text = "second draft"; Check(composer.SelectReply("c", "m", "original"));
            await composer.SendCommand.ExecuteAsync(null);
            Check(!composer.HasReply && composer.SelectReply("c", "m2", "chosen since"));
            composer.RestoreRejectedCommand.Execute(null);
            Check(composer.ReplyId == "m2" && composer.Text == "second draft");
            Console.WriteLine("PASS Reply drafts remain chat-scoped and restore rejected reply context"); passed++;
            var actions = new MessageActionsViewModel(fake, new Tokens(), composer);
            actions.SetLive(true);
            var message = new MessageLink.Core.Messaging.ChatMessage("m", "c", "other", "Sender", DateTimeOffset.UtcNow, "1", "original", "text",
                false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
            var menu = await actions.GetMenuAsync(message);
            var reads = fake.MenuReads;
            await actions.GetMenuAsync(message, reuseRecent: true);
            await actions.ReplyAsync(message, menu.Epoch);
            Check(fake.MenuReads == reads && composer.HasReply);
            await actions.GetMenuAsync(message with { Text = "edited" }, reuseRecent: true);
            Check(fake.MenuReads == reads + 1);
            var releaseMenu=new TaskCompletionSource<MessageActionOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Menu=releaseMenu.Task;
            var hovering=actions.GetMenuAsync(message);
            var lookupCount=fake.MenuReads;
            var clicking=actions.GetMenuAsync(message,reuseRecent:true);
            Check(fake.MenuReads==lookupCount);
            Check(!actions.IsBusy);
            await actions.ReactAsync(message, "👍", false, menu.Epoch);
            releaseMenu.SetResult(new(true,["👍"],[]));
            await hovering; await clicking; fake.Menu=null;
            // The same change again is not sent and says why; the option stays on the menu, and a different change is
            // not blocked.
            Check(await actions.ReactAsync(message, "👍", false, menu.Epoch) == MessageMutationOutcome.Unknown && actions.Status == MessageActionsViewModel.UnknownChangeStatus);
            Check(fake.Reactions == 1 && (await actions.GetMenuAsync(message)).Options.AddReactions.Contains("👍"));
            await actions.ReactAsync(message, "❤️", false, menu.Epoch);
            Check(fake.Reactions == 2);
            Console.WriteLine("PASS Uncertain reactions suppress repeated submissions without fabricated confirmation"); passed++;
            using (var other = new ComposerViewModel(fake, outbox, fake))
            {
                var routed = new MessageActionsViewModel(fake, new Tokens(), composer);
                routed.SetLive(true);
                await other.SelectAsync("d");
                routed.AddComposer(other);
                var elsewhere = message with { Id = "m2", ChatId = "d" };
                await routed.ReplyAsync(elsewhere, (await routed.GetMenuAsync(elsewhere)).Epoch);
                Check(other.HasReply && routed.Status == "Reply selected.");
                routed.RemoveComposer(other); other.CancelReplyCommand.Execute(null);
                await routed.ReplyAsync(elsewhere, (await routed.GetMenuAsync(elsewhere)).Epoch);
                Check(!other.HasReply && routed.Status == "Open that conversation to reply.");
            }
            Console.WriteLine("PASS Replies go to the window that has the conversation open"); passed++;
        }
        await EndedEpochMenuAsync(); passed++;
        AnyReaction(); passed++;
        Console.WriteLine($"{passed} message-action checks passed.");
    }

    // Any emoji, as Google Messages' smile+ offers it: one emoji, never words, which would reach the other person as a
    // text.
    private static void AnyReaction()
    {
        foreach (var emoji in new[] { "👍", "❤️", "❤", "🖕", "🖕🏽", "👩‍👩‍👧‍👦", "🏳️‍🌈", "🇺🇸", "1️⃣", "#️⃣", "©️", "🫠" })
            Check(ReactionKey.IsEmoji(emoji));
        foreach (var text in new[] { "", " ", "a", "ok", "1", "#", "👍👍", "👍 ", "lol 😂", "\n", "\u200B", "😀x" })
            Check(!ReactionKey.IsEmoji(text));
        Check(!ReactionKey.IsEmoji(null) && !ReactionKey.IsEmoji(new string('\u2764', ReactionKey.MaxLength + 1)));
        var any = new MessageActionOptions(true, ["👍", "❤️"], ["😂"], AnyReaction: true);
        Check(any.CanAdd("👍") && any.CanAdd("🖕") && !any.CanAdd("😂") && !any.CanAdd("hello"));
        var fixedRow = new MessageActionOptions(true, ["👍", "❤️"], []);
        Check(fixedRow.CanAdd("❤️") && !fixedRow.CanAdd("🖕"));
        // A heart the service wrote without its variation selector is still this account's own: picking ❤️ takes it
        // away rather than adding another.
        var bareHeart = new MessageActionOptions(true, [], ["\u2764"], AnyReaction: true);
        Check(bareHeart.Own("\u2764\uFE0F") == "\u2764" && !bareHeart.CanAdd("\u2764\uFE0F") && bareHeart.Own("🖕") is null);
        // Google Messages takes any emoji where it takes reactions at all; nowhere else.
        var chat = new MessageLink.App.Services.GoogleMessages.GoogleChat("42", "Test", [new("self", "Me", true, "native-self")], "", DateTimeOffset.UtcNow, false, false, false, false, "RCS", "sim");
        var message = new MessageLink.App.Services.GoogleMessages.GoogleMessage("7", "42", "other", "Hello", DateTimeOffset.UtcNow, "INCOMING_COMPLETE");
        Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(chat, message).AnyReaction);
        Check(MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(chat with { Transport = "SMS" }, message).AnyReaction);
        Check(!MessageLink.App.Services.GoogleMessages.GoogleModels.Actions(chat with { ReadOnly = true }, message).AnyReaction);
        Console.WriteLine("PASS Any single emoji is a reaction where the service takes any, and words never are");
    }
    private static void Check(bool condition) { if (!condition) throw new Exception("Message action assertion failed"); }
    // A menu read under an account that changed and came back: the same profile again, but the epoch it was read under
    // ended. Its reaction is refused and nothing is sent, and a new menu asks the service again rather than reusing the
    // answer read under the ended epoch.
    private static async Task EndedEpochMenuAsync()
    {
        var fake = new Fake();
        var tokens = new SwitchTokens { Key = "synthetic-actions-a" };
        using var outbox = new Outbox(fake);
        using var composer = new ComposerViewModel(fake, outbox, fake);
        var actions = new MessageActionsViewModel(fake, tokens, composer);
        actions.SetLive(true);
        var message = new MessageLink.Core.Messaging.ChatMessage("m", "c", "other", "Sender", DateTimeOffset.UtcNow, "1", "original", "text",
            false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        var menu = await actions.GetMenuAsync(message);
        // A reaction whose outcome is unknown (the fake answers every one so) before the account changes.
        Check(await actions.ReactAsync(message, "👍", false, menu.Epoch) == MessageMutationOutcome.Unknown && fake.Reactions == 1);
        tokens.Key = "synthetic-actions-b";
        await ProfileEpochs.ReadAsync(tokens);
        tokens.Key = "synthetic-actions-a";
        Check(await actions.ReactAsync(message, "❤️", false, menu.Epoch) == MessageMutationOutcome.Rejected && fake.Reactions == 1);
        var reads = fake.MenuReads;
        var again = await actions.GetMenuAsync(message, reuseRecent: true);
        Check(fake.MenuReads == reads + 1 && again.Epoch != menu.Epoch && again.Epoch?.Profile == menu.Epoch?.Profile);
        // The same account back: its unknown change is still its own, and is not made twice from the new menu.
        Check(await actions.ReactAsync(message, "👍", false, again.Epoch) == MessageMutationOutcome.Unknown && fake.Reactions == 1
            && actions.Status == MessageActionsViewModel.UnknownChangeStatus);
        Console.WriteLine("PASS A message menu read under an account that changed and came back is refused and not reused, and that account's unknown change still is not made twice");
    }
    private sealed class SwitchTokens : IAccessTokenStore
    {
        public string? Key { get; set; }
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Key);
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("test-token");
    }
    private sealed class Fake : IMessageSender, IMessageActions
    {
        public int Reactions;
        public int MenuReads;
        public Task<MessageActionOptions>? Menu;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageLink.Core.Messaging.ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { MenuReads++; return Menu ?? Task.FromResult(new MessageActionOptions(true, ["👍"], [])); }
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) => throw new SendException(false, $"rejected");
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default)
        { Reactions++; throw new SendException(true, $"Unknown"); }
    }
}
