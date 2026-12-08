using System.Text.Json;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.SampleServer;

/// <summary>
/// The rows the phone's sample shows that live in a server's shared state rather than with a provider: the merges (Becca, Greg), the labels, Danielle's draft,
/// and the private reading choice. Written with the PC's own row types and its own JSON (PascalCase, as <see cref="PrivateState"/> writes them), under the
/// PC's own keys (<see cref="PrivateState.KeyOf"/> of the profile <see cref="NotificationIdentity.ProfileOf"/> gives the served key), so a client that reads
/// these reads what a real server's rows hold. Each is written only where no row is yet (<c>ifRev</c> 0), so what a client changed survives a restart on
/// the same folder.
/// </summary>
internal static class SampleShared
{
    /// <summary>Instagram has no row on purpose: a service with no choice saved is read privately, and the sample shows a client honouring that.</summary>
    public static readonly string[] ReadOpenly = ["google-messages", "messenger", "google-voice"];

    public static async Task SeedAsync(SharedStateStore shared, string localKey, SampleWorld world)
    {
        var profile = NotificationIdentity.ProfileOf(localKey)!;
        // Becca's merge is pinned, as the phone's sample shows it.
        var merges = SampleWorld.Merges.Select((merge, i) => new MergedConversation($"merged:{i + 1:D32}", merge.Title,
            [.. merge.Members.Select(id => world.Summary(id) ?? throw new InvalidOperationException("A merge names a conversation the sample lacks."))], Pinned: i == 0)).ToArray();
        var labels = LabelBook.Of(
            [.. SampleWorld.Labels.Select((label, i) => new Label($"label-{i + 1}", label.Name, label.Colour))],
            SampleWorld.Labels.SelectMany((label, i) => label.Chats.Select(chat => (Chat: Shown(chat, merges), Label: $"label-{i + 1}")))
                .GroupBy(pair => pair.Chat).ToDictionary(group => group.Key, group => group.Select(pair => pair.Label).Distinct().ToArray()));
        var writes = new List<SharedWrite>
        {
            Write(profile, SharedCategories.Merges.Category, SharedCategories.Merges.Row!, merges),
            Write(profile, SharedCategories.Labels.Category, SharedCategories.Labels.Row!, labels),
            // The composer's draft row (ComposerDrafts' SavedDraft): the words, and no reply.
            // A Messenger conversation's draft is filed under its account too (DraftOwners.FileUnder), as the PC files one.
            Write(DraftOwners.FileUnder(profile, SampleWorld.Draft.ChatId, SampleHost.MessengerScope), SharedCategories.Draft.Category, SampleWorld.Draft.ChatId,
                new { Text = SampleWorld.Draft.Text, ReplyId = (string?)null, ReplyPreview = (string?)null }),
        };
        writes.AddRange(ReadOpenly.Select(word => Write(profile, SharedCategories.Preferences, SharedCategories.PrivateReadingRowPrefix + word, false)));
        await shared.PutAsync(new StatePutParams("sample-seed-" + Guid.NewGuid().ToString("N"), writes)).ConfigureAwait(false);
    }

    // A label is worn by what the list shows: a merged conversation's members wear it as the merge.
    private static string Shown(string chatId, MergedConversation[] merges) => merges.FirstOrDefault(merge => merge.Members.Any(member => member.Id == chatId))?.Id ?? chatId;

    private static SharedWrite Write<T>(string profile, string category, string id, T value) =>
        new(PrivateState.KeyOf(profile, category, id), JsonSerializer.SerializeToElement(value), IfRev: 0);
}
