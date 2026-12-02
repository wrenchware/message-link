using System.Text;
using System.Text.Json;
using MessageLink.GoogleMessages.Spike;

namespace MessageLink.Messenger.Spike;

// The one part of this project that deliberately sends. Everything else here is read-only, and the reason this exists
// is that editing and taking back a message cannot be proven any other way: there is nothing to edit until something
// has been sent, and no UI automation to drive the app itself.
//
// It will only ever touch the conversation named on the command line and pinned by its tag (TestTarget below), so it
// cannot wander into a real one. The user designates the test conversation; see the project's notes. Nothing but a
// timestamped marker is ever sent, and it is taken back at the end.
internal static class Mutations
{
    public static async Task<int> RunAsync(HelperConnection helper, string wanted, string? tag, CancellationToken token)
    {
        var list = await helper.CallAsync("ui.chats", new { count = 200 }, token);
        if (TestTarget.Pick(list, wanted, tag) is not { } chat) return 2;
        var chatId = chat.GetProperty("id").GetString()!;

        var marker = $"Automated test {DateTimeOffset.Now:HH:mm:ss} — please ignore";
        var sent = await helper.CallAsync("ui.sendText", new { chatId, text = marker }, token);
        var id = sent.TryGetProperty("id", out var sentId) ? sentId.GetString() : null;
        if (string.IsNullOrEmpty(id))
        {
            Console.WriteLine("Refusing to continue: the message was sent but Messenger named no id, so nothing can be edited or taken back.");
            return 1;
        }
        Console.WriteLine($"  sent message={Tag(id)}");
        await Task.Delay(TimeSpan.FromSeconds(3), token);

        var edited = false;
        try
        {
            await helper.CallAsync("ui.editMessage", new { chatId, messageId = id, text = marker + " (edited)" }, token);
            edited = true;
            Console.WriteLine("  edit accepted");
        }
        catch (InvalidOperationException failure) { Console.WriteLine($"  edit refused: {failure.Message}"); }
        await Task.Delay(TimeSpan.FromSeconds(2), token);

        // Whether the edit actually took, read back the way the app reads it.
        var page = await helper.CallAsync("ui.messages", new { chatId, count = 10, before = "" }, token);
        var found = page.EnumerateArray().FirstOrDefault(m => m.TryGetProperty("id", out var each) && each.GetString() == id);
        if (found.ValueKind == JsonValueKind.Object)
        {
            var text = found.TryGetProperty("text", out var body) ? body.GetString() ?? "" : "";
            var stamp = found.TryGetProperty("editedAt", out var when) ? when.GetInt64() : 0;
            Console.WriteLine($"  reads back edited={text.EndsWith("(edited)", StringComparison.Ordinal)} editedAt={stamp > 0}");
        }
        else Console.WriteLine("  the message is no longer in the page");

        try
        {
            await helper.CallAsync("ui.deleteMessage", new { chatId, messageId = id, everyone = true }, token);
            Console.WriteLine("  taken back");
        }
        catch (InvalidOperationException failure) { Console.WriteLine($"  taking it back refused: {failure.Message}"); }
        await Task.Delay(TimeSpan.FromSeconds(2), token);

        page = await helper.CallAsync("ui.messages", new { chatId, count = 10, before = "" }, token);
        var gone = !page.EnumerateArray().Any(m => m.TryGetProperty("id", out var each) && each.GetString() == id);
        Console.WriteLine($"  gone from the conversation={gone}");
        Console.WriteLine(edited && gone ? "Edit and unsend both worked." : "Something did not work; see above.");
        return edited && gone ? 0 : 1;
    }

    internal static string Tag(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes("messenger-helper:" + id)).AsSpan(0, 3)).ToLowerInvariant();
}

// Which conversation a sending or deleting mode may touch. A name that is merely contained in a title is not the test
// conversation: with the test thread out of the 200 listed, or already deleted, it once could have been a real
// contact's. The title has to equal the name exactly and the conversation's tag has to be the one given. Run without a
// tag, the single exact match's tag is printed and nothing is done, so the tag is read off a dry run first.
internal static class TestTarget
{
    public static JsonElement? Pick(JsonElement list, string wanted, string? tag)
    {
        var matches = list.EnumerateArray()
            .Where(chat => string.Equals(chat.TryGetProperty("title", out var title) ? title.GetString() : null, wanted, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1)
        {
            // The name is not printed back: an ambiguous match is reported as a count, not as a list of people.
            Console.WriteLine($"Refusing: {matches.Length} conversations are titled exactly that name. Exactly one must be.");
            return null;
        }
        var chat = matches[0];
        var found = Mutations.Tag(chat.GetProperty("id").GetString()!);
        var encrypted = chat.TryGetProperty("encrypted", out var secure) && secure.GetBoolean();
        var group = chat.TryGetProperty("group", out var many) && many.GetBoolean();
        Console.WriteLine($"Test conversation {found}: encrypted={encrypted} group={group}.");
        if (tag is null)
        {
            Console.WriteLine("Refusing: no tag given. If this is the designated test conversation, rerun with its tag.");
            return null;
        }
        if (!string.Equals(found, tag, StringComparison.Ordinal))
        {
            Console.WriteLine("Refusing: the conversation with that title is not the one the tag names.");
            return null;
        }
        return chat;
    }
}

// Deleting a whole conversation, for the one the user has designated as disposable. Same guard as the rest: the exact
// title and its tag, and nothing is printed that names anyone.
internal static class ChatDeletion
{
    public static async Task<int> RunAsync(HelperConnection helper, string wanted, string? tag, CancellationToken token)
    {
        if (TestTarget.Pick(await helper.CallAsync("ui.chats", new { count = 200 }, token), wanted, tag) is not { } chat) return 2;
        var chatId = chat.GetProperty("id").GetString()!;
        var page = await helper.CallAsync("ui.messages", new { chatId, count = 50, before = "" }, token);
        Console.WriteLine($"Conversation found; {page.GetArrayLength()} messages loaded before deleting.");
        try { await helper.CallAsync("ui.deleteChat", new { chatId }, token); Console.WriteLine("  delete accepted"); }
        catch (InvalidOperationException failure) { Console.WriteLine($"  delete refused: {failure.Message}"); return 1; }
        await Task.Delay(TimeSpan.FromSeconds(10), token);
        // Asked of the conversation itself: missing from the first 200 of the list proved nothing, since one that only
        // moved down it read as deleted. unknown_chat is the helper saying it holds no such conversation; any other
        // failure is a lookup that did not answer, and is not counted as a deletion.
        try
        {
            await helper.CallAsync("ui.chat", new { chatId }, token);
            Console.WriteLine("  still there after 10s");
            return 1;
        }
        catch (InvalidOperationException failure) when (failure.Message == "unknown_chat")
        {
            Console.WriteLine("  gone after 10s");
            return 0;
        }
        catch (InvalidOperationException failure)
        {
            Console.WriteLine($"  could not be checked: {failure.Message}");
            return 3;
        }
    }
}
