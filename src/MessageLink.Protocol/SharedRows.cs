using System.Text.Json;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

/// <summary>
/// The keys and values of the shared rows that were files before protocol 3: the client's replica and the server both
/// write them, so they are spelled once, here. Each key is the file's own digest (<c>H(profile, id)</c>, the name the
/// file had), so a row and the file it replaces name the same thing; each value is the file's own JSON where the file
/// was JSON, and a JSON string for a name.
/// </summary>
public static class SharedRows
{
    // As the snooze files: one record naming its conversation, in System.Text.Json's default spelling (not the
    // protocol's camelCase), so a row and a file hold the same text.
    private sealed record SnoozeEntry(int Version, string Profile, string ChatId, DateTimeOffset Until);

    /// <summary>The snoozes (<see cref="SharedCategories.Snooze"/>): each row under its conversation, in the snooze
    /// files' own spelling, so a row reads back as its file did. A row that is not one this version reads (the store's
    /// own rule: version 1, naming a conversation) decodes as null.</summary>
    public static SharedRowCodec<ChatSnooze> Snoozes { get; } = new(SharedCategories.Snooze, snooze => snooze.ChatId, SnoozeValue, value => ReadSnooze(value));

    private static byte[] SnoozeValue(ChatSnooze snooze) => JsonSerializer.SerializeToUtf8Bytes(new SnoozeEntry(1, snooze.Profile, snooze.ChatId, snooze.Until));

    private static ChatSnooze? ReadSnooze(ReadOnlySpan<byte> value)
    {
        try
        {
            return JsonSerializer.Deserialize<SnoozeEntry>(value) is { Version: 1, Profile: { } profile, ChatId: { Length: > 0 } chatId } entry
                ? new ChatSnooze(profile, chatId, entry.Until) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The names (<see cref="SharedCategories.ContactName"/>): each a JSON string under the digest its
    /// <c>ContactNames-v1</c> file is named by. The row holds no identity, so the rows carry no id to list them by. A
    /// row that holds no string decodes as null.</summary>
    public static SharedRowCodec<string> Names { get; } = new(SharedCategories.ContactName, encode: NameValue, decode: value => ReadName(value));

    private static byte[] NameValue(string name) => JsonSerializer.SerializeToUtf8Bytes(name);

    private static string? ReadName(ReadOnlySpan<byte> value)
    {
        try { return JsonSerializer.Deserialize<string>(value); }
        catch (JsonException) { return null; }
    }
}
