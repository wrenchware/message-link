using Microsoft.UI.Xaml;
using MessageLink.App.Services;

namespace MessageLink.App;

// Sample conversations, the welcome's third way in (SampleMode, SampleConversations): Message Link quits and starts again over an invented
// inbox in a temporary folder of its own, with a banner that says nothing here is real and a way back. Starting again rather than
// swapping the inbox in place means no saved account, store or helper of the real run is ever open beside the sample's, and leaving it
// leaves nothing behind. Both ways go through Program.StartAgain, which lets this run finish its own shutdown (drafts, the run marker,
// the data lock) before the next starts, and hands that run the environment it should have; AppInstance.Restart ends the process
// without that shutdown and cannot set the next run's environment.
public sealed partial class MainWindow
{
    private void InitializeSample()
    {
        if (!SampleMode.Active) return;
        SampleBanner.IsOpen = true;
    }

    // From the welcome: this run quits as the tray's Quit does, and Message Link starts again with --sample.
    private Task EnterSampleAsync() => StartAgainAsync(SampleMode.Argument, "sample mode start");

    private async void LeaveSample_Click(object sender, RoutedEventArgs args) => await StartAgainAsync("", "sample mode leave");

    private async Task StartAgainAsync(string arguments, string line)
    {
        if (closed) return;
        if (!await ReadyToQuitAsync()) { AppLog.Write($"{line} refused reason=busy"); return; }
        AppLog.Write(line);
        Program.RelaunchArguments = arguments;
        await CloseWithConversationWindowsAsync();
        // A conversation window that would not close keeps this run, and with it the choice not to start another.
        if (!closingApproved) Program.RelaunchArguments = null;
    }

    // The invented inbox, as a launch would show a real one: connected, listed, with three labels, and the first conversation open.
    // Nothing is checked or photographed here; the development preview does that over the same inbox (MainWindow.NavigationProbe).
    private async Task RunSampleAsync()
    {
        try
        {
            var opening = await LoadSampleInboxAsync();
            await OpenChatByIdAsync(opening, "sample");
            AppLog.Write($"sample mode inbox conversations={Chats.Chats.Count} filters={Chats.Filters.Count}");
        }
        catch (Exception failure) { AppLog.Write($"sample mode inbox error={failure.GetType().Name}"); }
    }

    // Returns the conversation to open first: Becca's merged one where the ordinary-looking people are shown, else the first row.
    private async Task<string> LoadSampleInboxAsync()
    {
        ShowSettings(false);
        await Connection.ConnectCommand.ExecuteAsync(null);
        // Becca on three services, Kyle Brennan and Dad on two, merged as a person would merge them, so the list shows one row for
        // each from its first drawing and the conversation every service's messages. Becca's is opened.
        var rows = SampleConversations.Backend.Rows;
        string? opening = null;
        if (SampleConversations.Storefront)
            foreach (var (title, members) in SampleConversations.Fixture.StoreMerges)
            {
                var merged = Merges.MemberIds().Contains(rows[members[0]].Id) ? Merges.DisplayId(rows[members[0]].Id)
                    : await Merges.MergeAsync(title, [.. members.Select(index => rows[index])]);
                opening ??= merged;
            }
        // The plain preview's person with two Google Voice numbers, for Send using and the link badge. Its
        // "Sample 1" is still the one opened.
        var plainMerged = false;
        if (SampleConversations.Preview && !SampleConversations.Storefront)
            foreach (var (title, members) in SampleConversations.Fixture.PreviewMerges)
            {
                if (!Merges.MemberIds().Contains(rows[members[0]].Id)) await Merges.MergeAsync(title, [.. members.Select(index => rows[index])]);
                plainMerged = true;
            }
        if (SampleConversations.Storefront)
            await SetSampleFacesAsync([
                .. rows.Where(row => row.Type != "group").Select(row => (row.Title, Presentation.Services.AvatarOverrideIdentity.ForChat(row), row.Id)),
                .. SampleConversations.Fixture.StoreMerges.Select(merge => (merge.Title, "chat:" + Merges.DisplayId(rows[merge.Rows[0]].Id), Merges.DisplayId(rows[merge.Rows[0]].Id)))]);
        await Chats.RefreshChosenAsync();
        // The ordinary-looking people get labels that suit them (SampleConversations.Storefront).
        foreach (var (name, color, ids) in SampleConversations.Storefront ? new[]
        {
            ("Work", "blue", new[] { 1, 4 }), ("Family", "green", new[] { 5, 6, 7, 19 }), ("Friends", "teal", new[] { 2, 3, 8, 9, 10, 12, 18 }),
        } : new[]
        {
            ("Work", "blue", new[] { 0, 1, 4, 8 }), ("Family", "green", new[] { 0, 2, 5, 9 }), ("Friends", "teal", new[] { 3, 6, 7, 10, 11, 12 }),
        })
        {
            var label = Labels.Labels.FirstOrDefault(item => item.Name == name) ?? Labels.Create(name, color);
            foreach (var id in ids) Labels.Set("synthetic:" + id, label.Id, true);
        }
        await Labels.LastSave;
        Chats.ApplyLabels(); UpdateScopePills();
        if (opening is not null)
        {
            Chats.Inbox.Publish();
            return opening;
        }
        if (plainMerged) Chats.Inbox.Publish();
        return "synthetic:0";
    }

    // The sample people's faces (SampleConversations.Fixture.Face), each set as the row's own chosen photo, the local store that never asks a
    // service. A merged row is a conversation of its own, with its own chosen photo. Set after merging and before anything is listed: a
    // merged row's face set once the list is drawn, even seconds later, leaves its initials on one or two of the three merged rows, a
    // different one each run.
    private async Task SetSampleFacesAsync(IEnumerable<(string Name, string OverrideId, string ChatId)> faces)
    {
        if (await Presentation.Services.ProfileEpochs.ReadAsync(accessTokens) is not { Profile: not null } at) return;
        foreach (var (name, overrideId, chatId) in faces)
            if (SampleConversations.Fixture.Face(name) is { } face)
                await App.Ports.Avatars.SetAsync(at, overrideId, chatId, face);
    }

    // Settings' sign-ins, server and restore in the sample: an account signed in there would be a real one, kept in a
    // folder about to be removed, and the sample reaches no network. Said where it was asked, and nothing starts.
    internal bool RefusedInSample(string action)
    {
        if (!SampleMode.Active) return false;
        AppLog.Write($"sample mode refused action={action}");
        ShowActionNotice("This is the sample, so nothing here connects. Choose Leave sample to use Message Link with your own accounts.");
        return true;
    }
}
