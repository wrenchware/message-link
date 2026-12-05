using System.Text.Json;
using System.Text.Json.Serialization;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The JSON of a scheduled message's shared row (<c>scheduled:&lt;H(profile, id)&gt;</c>), which the server writes and every client reads: System.Text.Json's
/// default spelling, with the state and the reason as names in the protocol's casing (<c>"notSent"</c>, <c>"late"</c>) from protocol 38. Before that they were
/// numbers. Only the server reads a row from before (<see cref="ReadSaved"/>): its own rows, which it writes again as names once (ServerScheduledSends), and a
/// backup's.
/// </summary>
/// <remarks>Only this row: the lists and stand-ins a device keeps for itself are never on the wire, and keep .NET's default spelling.</remarks>
public static class ScheduledRowJson
{
    private static readonly JsonSerializerOptions Named = Options(numbers: false), Saved = Options(numbers: true);

    /// <summary>The rows as the server writes and reads them. A client reads them <c>ReadingWith(</c><see cref="Read"/><c>)</c>.</summary>
    public static MessageLink.Protocol.SharedRowCodec<ScheduledSend> Rows { get; } =
        new(MessageLink.Protocol.SharedCategories.Scheduled, item => item is { Id.Length: > 0, ChatId.Length: > 0 } ? item.Id : null, Write, ReadSaved);

    public static byte[] Write(ScheduledSend item) => JsonSerializer.SerializeToUtf8Bytes(item, Named);

    /// <summary>A row as a client reads it from its server, or null when it is no message.</summary>
    public static ScheduledSend? Read(byte[] value) => ReadWith(value, Named);

    /// <summary>A row the server kept, written as names or before protocol 38 as numbers; null when it is no message.</summary>
    public static ScheduledSend? ReadSaved(byte[] value) => ReadWith(value, Saved);

    private static ScheduledSend? ReadWith(byte[] value, JsonSerializerOptions options)
    {
        try { return JsonSerializer.Deserialize<ScheduledSend>(value, options) is { Id.Length: > 0, ChatId.Length: > 0 } item ? item : null; }
        catch (JsonException) { return null; }
    }

    private static JsonSerializerOptions Options(bool numbers) => new()
    {
        Converters =
        {
            new JsonStringEnumConverter<ScheduledSendState>(JsonNamingPolicy.CamelCase, allowIntegerValues: numbers),
            new JsonStringEnumConverter<ScheduledSendReason>(JsonNamingPolicy.CamelCase, allowIntegerValues: numbers),
        },
    };
}
