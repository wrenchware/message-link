using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// Deleting a Google Voice conversation. The helper asks Google once and names its answer (delete.go, with
// its own Go tests); this is what the app makes of each answer, what it forgets on success, and that the router
// reaches it.
internal static class VoiceDeleteChecks
{
    // What a delete says when the helper answers with the code, as the transport hands that answer over.
    private static SendException Deleting(string code) =>
        GoogleVoiceModels.DeleteFailed(MessageLink.App.Services.Helpers.HelperConnection.Answered("ui.deleteChat", MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(code)));

    public static Task RunAsync()
    {
        // Only answers given before anything reached Google, or Google's own refusal, are certain.
        foreach (var certain in new[] { "delete_rejected", "auth_required", "invalid_input", "login_required", "not_connected", "request_cancelled", "unknown_method" })
            Check(!Deleting(certain).OutcomeUnknown);
        // Any other answer, one the helper does not list as a refusal included, may have reached Google.
        foreach (var unknown in new[] { "delete_failed", "voice_unavailable", "Helper request failed.", "send_failed", "upstream prose" })
            Check(Deleting(unknown) is { OutcomeUnknown: true } said && said.Message == GoogleVoiceModels.ExplainDelete(""));
        Check(GoogleVoiceModels.DeleteFailed(new IOException("synthetic")).OutcomeUnknown);
        Check(GoogleVoiceModels.ExplainDelete("delete_rejected") == "Google Voice didn't delete this conversation.");
        Check(GoogleVoiceModels.ExplainDelete("auth_required").Text.EndsWith("The conversation wasn't deleted.", StringComparison.Ordinal));
        Check(GoogleVoiceModels.ExplainDelete("delete_failed") == "Google Voice didn't confirm the delete. Check Google Voice before trying again.");
        Check(GoogleVoiceModels.ExplainDelete("anything else") == GoogleVoiceModels.ExplainDelete("delete_failed"));
        // Each certain answer says nothing was deleted; the unknown one never says it was or was not.
        foreach (var certain in new[] { "auth_required", "login_required", "not_connected", "request_cancelled", "unknown_method" })
            Check(Deleting(certain).Message.Contains("deleted", StringComparison.Ordinal));
        Console.WriteLine("PASS Google Voice delete: only a refusal or a request that never left is certain; anything else is unknown");

        // A folder change libgv may have repeated is unknown; an expired sign-in keeps saying what to do.
        static SendException Updating(string code) => GoogleVoiceModels.UpdateFailed(
            MessageLink.App.Services.Helpers.HelperConnection.Answered("ui.updateChat", MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(code)),
            Sentence.Of("refused"), Sentence.Of("unknown"));
        Check(Updating("auth_required") is { OutcomeUnknown: true } signIn && signIn.Message == "Google Voice needs you to sign in again in Settings.");
        Check(Updating("update_failed") is { OutcomeUnknown: true, Message: "unknown" });
        Check(Updating("invalid_input") is { OutcomeUnknown: false, Message: "refused" } && Updating("login_required") is { OutcomeUnknown: false, Message: "refused" });
        Console.WriteLine("PASS Google Voice archive and Not spam: an expired sign-in is unknown and still says to sign in again");

        // On success the summary and messages go before the deletion is announced, and a read that began earlier cannot
        // put the summary back.
        var key = "0123456789abcdef";
        var id = GoogleVoiceModels.Qualify(key, "t.+15550100001");
        var other = GoogleVoiceModels.Qualify(key, "t.+15550100002");
        var chats = new System.Collections.Concurrent.ConcurrentDictionary<string, ChatSummary>(StringComparer.Ordinal);
        chats[id] = Chat(id);
        chats[other] = Chat(other);
        var reads = new GoogleVoiceChatReads(chats);
        var messages = new MessageLink.Presentation.Services.MessageLookupCache();
        messages.Put(Message(id, GoogleVoiceModels.Qualify(key, "m1")));
        messages.Put(Message(other, GoogleVoiceModels.Qualify(key, "m2")));
        var feed = System.Threading.Channels.Channel.CreateUnbounded<RealtimeEvent>();
        var earlier = reads.Begin();
        var at = new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
        GoogleVoiceChanges.Deleted(key, id, reads, messages, feed.Writer, at);
        Check(!chats.ContainsKey(id) && chats.ContainsKey(other));
        Check(!messages.TryGetValue(GoogleVoiceModels.Qualify(key, "m1"), out _) && messages.TryGetValue(GoogleVoiceModels.Qualify(key, "m2"), out _));
        Check(feed.Reader.TryRead(out var announced) && announced is { Kind: RealtimeKind.ChatDeleted, ReceivedAt: { } when_ } && announced.ChatId == id && when_ == at);
        Check(!feed.Reader.TryRead(out _));
        Check(reads.Remember([Chat(id)], earlier) == 1 && !chats.ContainsKey(id));
        Console.WriteLine("PASS Google Voice delete: the conversation leaves memory first and an earlier read cannot restore it");

        // The router reaches the Voice backend, and the helper call is ui.deleteChat (ConversationActionsChecks holds
        // what the menu offers and asks).
        var owners = new MessageLink.App.Services.ConversationOwners(null!, null!, null!, null!, null!);
        Check(owners.ServiceOf("gvoice:0123456789abcdef:t.1").Tag == MessageLink.Core.Services.ServiceTags.GoogleVoice);
        var answers = typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend).GetInterfaceMap(typeof(MessageLink.App.Services.IConversationService));
        Check(answers.TargetMethods.Single(method => method.Name == "DeleteChatAsync").DeclaringType == typeof(MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend));
        var backend = Source("src/MessageLink.Backends/Services/GoogleVoice/GoogleVoiceBackend.cs");
        Check(backend.Contains("account.CallAsync(\"ui.deleteChat\", new { chatId = native }, cancellationToken)", StringComparison.Ordinal));
        // Asked once: nothing in the backend loops around the call.
        var call = backend.IndexOf("ui.deleteChat", StringComparison.Ordinal);
        var method = backend.LastIndexOf("public async Task DeleteChatAsync", call, StringComparison.Ordinal);
        Check(method > 0 && !backend[method..call].Contains("for (", StringComparison.Ordinal) && !backend[method..call].Contains("while", StringComparison.Ordinal));
        Check(GoogleVoiceLog.Fields(System.Text.Json.JsonDocument.Parse("""{"delete":"delete_failed","status":503}""").RootElement) == "delete=delete_failed status=503");
        Console.WriteLine("PASS Google Voice delete: routed to the Voice helper once");
        return Task.CompletedTask;
    }

    private static ChatSummary Chat(string id) => new(id, GoogleVoiceModels.Account("0123456789abcdef"), "Voice", GoogleVoiceModels.Network, "single", null, 0,
        false, false, false, false, null, null, [], null, null, GoogleVoiceModels.Capabilities, [], 1);

    private static ChatMessage Message(string chatId, string id) => new(id, chatId, "s", null, DateTimeOffset.UnixEpoch, "0", "", "text", false, false, false,
        null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Google Voice delete assertion failed at line {line}");
    }
}
