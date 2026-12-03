using System.Security.Cryptography;
using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;
using MessageLink.Storage;

// Two costs of every Google Messages list the server reads. The search archive must not re-encrypt and rewrite every
// conversation (a record compares its participants array by reference, so no two copies are ever equal) or every
// message remembered again unchanged. The archive folder is asked for only after the inbox has answered: the helper
// takes one list at a time (lists.go), so asking both together saves nothing, and an inbox that failed would leave the
// archive's read holding the helper. Fakes stand in for the helper; the archive is a scratch file.
internal static class GoogleListReadChecks
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset At = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        FoldersOneAfterTheOther();
        await UnchangedRowsAsync();
    }

    private static void FoldersOneAfterTheOther()
    {
        var list = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Directory.cs");
        var inbox = list.IndexOf("var result = await ReadAsync(\"ui.chatList\", new { count }, cancellationToken);", StringComparison.Ordinal);
        var read = list.IndexOf("var inbox = result.Deserialize<GoogleChat[]>(Json) ?? [];", StringComparison.Ordinal);
        var archive = list.IndexOf("var folder = await ReadAsync(\"ui.chatList\", new { count, folder = \"archive\" }, cancellationToken);", StringComparison.Ordinal);
        Check(inbox > 0 && read > inbox && archive > read, "the archive is not asked for after the inbox has answered");
        Check(Source("helpers/GoogleMessages/helper/lists.go").Contains("a.lists.Lock()", StringComparison.Ordinal),
            "the helper no longer takes one list at a time; asking both folders together may save a round trip now");
        Console.WriteLine("PASS Google's list asks for the archive once the inbox has answered, as the helper takes one list at a time");
    }

    private static GoogleChat Chat(string id, string title, bool hidden = false, params GooglePerson[] people) =>
        new(id, title, people.Length > 0 ? people : [new GooglePerson("p-" + id, "Person " + id, false, "n-" + id, "+15550100" + id.Length)], "preview " + id, At, false, false, Hidden: hidden);

    private static string Source(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static async Task UnchangedRowsAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "native-messages-google-rows-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var archive = new GoogleArchive(new MessageArchive(Path.Combine(folder, "archive.db"), new Protector())) { FlushDelay = TimeSpan.FromMinutes(5) };
            Check(await archive.LoadAsync("account"));
            var people = new[] { new GooglePerson("p1", "Ann", false, "n1", "+15550101"), new GooglePerson("p2", "Me", true, "n2") };
            var list = Enumerable.Range(0, 5).Select(n => Chat("c" + n, "Chat " + n, false, people)).ToArray();
            // Each list as the helper hands it over: read afresh, so no two copies share an array.
            GoogleChat[] Fresh(GoogleChat[] chats) => JsonSerializer.Deserialize<GoogleChat[]>(JsonSerializer.Serialize(chats, Web), Web)!;
            archive.RememberChats("account", Fresh(list));
            Check(archive.FlushState.Pending == 5);
            await archive.FlushAsync();
            // The same list again: nothing to write, not all five again.
            archive.RememberChats("account", Fresh(list));
            Check(archive.FlushState.Pending == 0, "an unchanged list queued " + archive.FlushState.Pending + " rows");
            // One person renamed in one conversation, and one more person in another: those two.
            var changed = Fresh(list);
            changed[1] = changed[1] with { Participants = [changed[1].Participants[0] with { Name = "Ann B." }, changed[1].Participants[1]] };
            changed[3] = changed[3] with { Participants = [.. changed[3].Participants, new GooglePerson("p3", "Bo", false, "n3")] };
            archive.RememberChats("account", changed);
            Check(archive.FlushState.Pending == 2, "changed participants queued " + archive.FlushState.Pending);
            await archive.FlushAsync();
            archive.RememberChats("account", Fresh(changed));
            Check(archive.FlushState.Pending == 0);
            // Any other field is still a change.
            archive.RememberChats("account", [Fresh(changed)[0] with { Unread = true }]);
            Check(archive.FlushState.Pending == 1);
            await archive.FlushAsync();
            Check(GoogleArchive.SameChat(list[0], Fresh(list)[0]) && !GoogleArchive.SameChat(list[0], list[0] with { Title = "Other" })
                && !GoogleArchive.SameChat(list[0], list[0] with { Participants = [people[0]] }));

            // Messages remembered again unchanged (a conversation's newest page, read again) are not written again; a
            // changed one is.
            GoogleMessage[] Page(string status) => JsonSerializer.Deserialize<GoogleMessage[]>(JsonSerializer.Serialize(Enumerable.Range(0, 4)
                .Select(n => new GoogleMessage("m" + n, "c0", "n1", "synthetic " + n, At.AddSeconds(n), n == 3 ? status : "INCOMING_COMPLETE")).ToArray(), Web), Web)!;
            archive.RememberMessages("account", Page("OUTGOING_DELIVERED"));
            Check(archive.FlushState.Pending == 4);
            await archive.FlushAsync();
            archive.RememberMessages("account", Page("OUTGOING_DELIVERED"));
            Check(archive.FlushState.Pending == 0, "an unchanged page queued " + archive.FlushState.Pending + " rows");
            archive.RememberMessages("account", Page("OUTGOING_DISPLAYED"));
            Check(archive.FlushState.Pending == 1);
            await archive.FlushAsync();
            // Still written and searchable.
            var reopened = new GoogleArchive(new MessageArchive(Path.Combine(folder, "archive.db"), new Protector()));
            Check(await reopened.LoadAsync("account") && Enumerable.Range(0, 4).All(n => reopened.Contains("m" + n)) && reopened.Chat("c1")?.Participants[0].Name == "Ann B."
                && reopened.Chat("c3")?.Participants.Length == 3 && reopened.Chat("c0")?.Unread == true);

            // A write that failed is not taken for written: the same rows are written when next remembered.
            var blocked = Path.Combine(folder, "a-file");
            File.WriteAllText(blocked, "x");
            var failing = new GoogleArchive(new MessageArchive(Path.Combine(blocked, "archive.db"), new Protector())) { FlushDelay = TimeSpan.FromMinutes(5) };
            await failing.LoadAsync("account");
            failing.RememberChats("account", Fresh(list));
            failing.RememberMessages("account", Page("OUTGOING_DELIVERED"));
            Check(failing.FlushState.Pending == 9);
            await failing.FlushAsync();
            failing.RememberChats("account", Fresh(list));
            failing.RememberMessages("account", Page("OUTGOING_DELIVERED"));
            Check(failing.FlushState.Pending == 9, "rows whose write failed were taken for written: " + failing.FlushState.Pending);
            await failing.FlushAsync();
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch { } }
        Console.WriteLine("PASS Google's archive writes a conversation only when something in it changed, its people included, and a message only when its bytes did; a failed write is written again");
    }

    // One key for the process, so a second archive over the same file reads what the first wrote.
    private sealed class Protector : IStateProtector
    {
        private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            var output = new byte[value.Length + 28];
            RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(Key, 16);
            aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16));
            return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28];
            using var aes = new AesGcm(Key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output);
            return Task.FromResult(output);
        }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleListReadChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
