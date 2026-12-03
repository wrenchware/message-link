using System.Text.Json;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

// The whole path a read receipt travels inside the app: the helper's JSON, through the record it deserializes into,
// through the mapper, into the row that decides whose face is drawn. The helper's own half is covered by its Go
// tests; this is the half between the pipe and the screen, written against the exact shape the helper emits.
internal static class MessengerReaderChecks
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static Task RunAsync()
    {
        // Exactly what the helper writes: lower-case names, seenBy as contact ids, omitted when nobody has read.
        const string page = """
        [
          {"id":"m1","chatId":"77","sender":"22","text":"first","at":"2026-09-13T17:44:00Z","outgoing":false,"deleted":false,"status":0,"media":[],"seenBy":["33","44"],"readMark":["44"]},
          {"id":"m2","chatId":"77","sender":"22","text":"second","at":"2026-09-13T17:45:00Z","outgoing":false,"deleted":false,"status":0,"media":[],"seenBy":["33"],"readMark":["33"]},
          {"id":"m3","chatId":"77","sender":"22","text":"third","at":"2026-09-13T17:47:00Z","outgoing":false,"deleted":false,"status":0,"media":[]}
        ]
        """;
        var decoded = JsonSerializer.Deserialize<MessengerMessage[]>(page, Json)!;
        Check(decoded.Length == 3);
        // A record whose parameters are positional: a field added anywhere but the end silently rebinds the rest.
        Check(decoded[0].SeenBy is { Length: 2 } && decoded[0].ReadMark is { Length: 1 } && decoded[0].Text == "first" && decoded[0].Sender == "22");
        Check(decoded[2].SeenBy is null);
        Console.WriteLine("PASS Messenger history carries who has read each message");

        var messages = decoded.Select(MessengerModels.Map).ToArray();
        Check(messages[0].Delivery.SeenBy.Count == 2 && messages[0].Delivery.ReadMark is { Count: 1 });
        // The reader ids have to come out in the same form participants and senders do, or no participant matches.
        Check(messages[0].Delivery.SeenBy.ContainsKey(messages[0].SenderId.Replace("22", "33")));
        Console.WriteLine("PASS Readers are named the same way participants and senders are");

        const string summary = """
        {"id":"77","title":"Group","group":true,"readOnly":false,"encrypted":false,"preview":"third","at":"2026-09-13T17:47:00Z","unread":false,"archived":false,
         "participants":[{"id":"11","name":"You","self":true},{"id":"22","name":"David"},{"id":"33","name":"Nico"},{"id":"44","name":"Jeff"}]}
        """;
        var chat = MessengerModels.Map(JsonSerializer.Deserialize<MessengerChat>(summary, Json)!);
        Check(chat.Type == "group" && chat.Participants.Count == 4);
        Console.WriteLine("PASS A Messenger group summary maps as a group");

        var loaded = messages.ToDictionary(m => m.Id);
        var rows = messages.Select((message, index) => new MessageItemViewModel(message,
            index > 0 ? messages[index - 1] : null, chat, loaded)).ToArray();
        // Jeff stopped at the first message; Nico read one further; nobody has reached the third.
        Check(Names(rows[0]) == "Jeff");
        Check(Names(rows[1]) == "Nico");
        Check(Names(rows[2]) == "");
        Console.WriteLine("PASS Reader faces land on the right rows of a real Messenger page");
        return Task.CompletedTask;
    }

    private static string Names(MessageItemViewModel row) => string.Join(", ", row.ReadBy.Select(face => face.Name));
    private static void Check(bool value) { if (!value) throw new Exception("Messenger reader assertion failed"); }
}
