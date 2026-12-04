using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Client;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Settings > Troubleshooting > Google Messages local data. A phone can renumber its conversations (leaving the Google
// Messages beta and pairing again does), and everything this PC keeps by Google conversation number — pins, labels,
// merges, drafts, snoozes, chosen and kept pictures, saved histories, notifications and the search archive — then sits
// on other people's conversations. This clears exactly that. Names and photos set for a person are filed under their
// number and stay, as do Saved Messages, the pairing and everything kept for other services.
public sealed partial class MainWindow
{
    private bool resettingGoogle;
    private bool googleRenumbered;

    // Said in the connection notice until the reset runs; Google sends are refused meanwhile (GoogleMessagesBackend).
    private string? GoogleRenumberedWarning => googleRenumbered ? IGoogleMessagesAccount.RenumberedNotice : null;

    private void InitializeGoogleRenumbering()
    {
        if (App.Ports.GoogleAccount is not { } google) return;
        void Changed(object? sender, bool value) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || googleRenumbered == value) return;
            googleRenumbered = value;
            UpdateShellNotices();
            UpdateGoogleResetCard();
        });
        google.RenumberedChanged += Changed;
        Closed += (_, _) => google.RenumberedChanged -= Changed;
        _ = google.LoadRenumberedAsync();
    }

    private void SetGoogleResetStatus(string text)
    {
        if (!SettingsLoaded || closed) return;
        GoogleResetStatus.Text = text;
        GoogleResetStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateGoogleResetCard()
    {
        if (!SettingsLoaded || closed) return;
        // Only while the phone's renumbering has stopped Google sends, which this is the way out of: nothing a person should
        // see otherwise.
        var needed = googleRenumbered || resettingGoogle ? Visibility.Visible : Visibility.Collapsed;
        foreach (var name in new[] { "GoogleResetHeading", "GoogleResetCard" })
            if (settingsView?.FindName(name) is FrameworkElement part) part.Visibility = needed;
        var paired = App.Ports.GooglePaired;
        GoogleResetButton.IsEnabled = !resettingGoogle && paired;
        if (!paired && !resettingGoogle) SetGoogleResetStatus("Google Messages isn't paired on this PC.");
    }

    // A Google conversation, or a merged one with a Google conversation in it.
    private bool TouchesGoogle(string? id) => GoogleRenumbering.IsGoogleChat(id) || MergedConversations.IsMerged(id) &&
        (Merges.Find(id!)?.Members.Any(member => GoogleRenumbering.IsGoogleChat(member.Id)) == true ||
         Merges.Members(id!).Any(member => GoogleRenumbering.IsGoogleChat(member.Id)));

    // What makes a reset unsafe right now: a send whose conversation it clears.
    private string? GoogleResetRefusal()
    {
        if (outbox.Unsettled.Any(message => message.State is OutgoingState.Sending or OutgoingState.Held && TouchesGoogle(message.ChatId)))
        { AppLog.Write("google reset refused reason=sending"); return "A Google message is still sending. Try again when it has gone."; }
        if (App.Ports.ScheduledSends?.IsSendingIn(TouchesGoogle) == true)
        { AppLog.Write("google reset refused reason=scheduled_sending"); return "A Google message is still sending. Try again when it has gone."; }
        return null;
    }

    internal async void ResetGoogleData_Click(object sender, RoutedEventArgs e)
    {
        if (resettingGoogle || closed || dialogOpen) return;
        if (App.Ports.GoogleAccount is not { } google || !App.Ports.GooglePaired || await ProfileEpochs.ReadAsync(accessTokens) is not { Profile: { } profile } at)
        { SetGoogleResetStatus("Google Messages isn't paired on this PC."); return; }
        if (GoogleResetRefusal() is { } early) { SetGoogleResetStatus(early); return; }
        if (closed || dialogOpen) return;
        // Held through the reset as well as the question: no other dialog opens, and the conversation counts as covered.
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            ContentDialogResult answer;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "Reset Google Messages local data?",
                    Content = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = "Clears what Message Link keeps for your Google Messages conversations, on the server and every device that uses it: pins, labels, drafts, reminders, " +
                            "saved pictures and the copy of their messages used for search. Google conversations are also taken " +
                            "out of merged conversations.\n\nNothing in Google Messages on your phone is deleted. Names and photos you set for people " +
                            "are kept. Pins and labels on Google conversations will need setting again.",
                    },
                    PrimaryButtonText = "Reset",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                };
                answer = await dialog.ShowAsync();
            }
            catch (Exception) { return; }
            if (answer != ContentDialogResult.Primary || closed) return;
            if (!await at.StillAsync())
            { SetGoogleResetStatus("The Google Messages pairing changed. Nothing was reset."); return; }
            if (GoogleResetRefusal() is { } refused) { SetGoogleResetStatus(refused); return; }
            resettingGoogle = true;
            GoogleResetButton.IsEnabled = false;
            SetGoogleResetStatus("Resetting Google Messages local data…");
            try
            {
                var (done, status) = await ResetGoogleAsync(google, profile);
                SetGoogleResetStatus(status);
                // The saved-photo originals, notification photos and jump-list pictures go only with a reset that happened.
                if (done) App.Current.AccountDataReset();
            }
            catch (Exception failure)
            {
                AppLog.Write($"google reset failed error={failure.GetType().Name}");
                SetGoogleResetStatus("Couldn't finish the reset. Try again.");
            }
        }
        finally
        {
            resettingGoogle = false;
            UpdateGoogleResetCard();
        }
    }

    private async Task<(bool Done, string Status)> ResetGoogleAsync(IGoogleMessagesAccount google, string profile)
    {
        // Drafts are saved before anything moves, so nothing typed is lost to a window closing or a conversation left.
        var saved = await Composer.FlushDraftsAsync();
        await conversationWindows.FlushDraftsAsync();
        if (!saved) { AppLog.Write("google reset refused reason=drafts"); return (false, "Couldn't save your drafts, so nothing was reset. Try again."); }
        // Nothing Google stays on screen. Left before its windows close: one shown here would take its composer back as its
        // window closed.
        if (History.ActiveChatId is { } shown && TouchesGoogle(shown)) { History.Deselect(); notificationPreferences.ActiveChatId = null; LeaveConversation(); }
        foreach (var id in conversationWindows.OpenChatIds.Where(TouchesGoogle).ToArray()) await conversationWindows.CloseAsync(id);
        for (var waited = 0; conversationWindows.OpenChatIds.Any(TouchesGoogle) && waited < 20; waited++) await Task.Delay(100);
        if (conversationWindows.OpenChatIds.Any(TouchesGoogle))
        { AppLog.Write("google reset refused reason=window"); return (false, "Close the Google conversation windows, then try again."); }
        if (History.ActiveChatId is { } active && TouchesGoogle(active)) { History.Deselect(); notificationPreferences.ActiveChatId = null; LeaveConversation(); }

        // Every id that could name a Google conversation, gathered before anything is deleted.
        await Merges.EnsureLoadedAsync();
        await Labels.EnsureLoadedAsync();
        await App.Ports.InterruptedSends.LoadAsync();
        var known = await google.KnownChatsForResetAsync();
        var snoozes = (await App.Ports.ChatSnoozes.ListAsync()).Where(s => s.Profile == profile && GoogleRenumbering.IsGoogleChat(s.ChatId)).ToArray();
        var records = (await App.Ports.NotificationRecords.ReadAllAsync(profile)).Where(r => GoogleRenumbering.IsGoogleChat(r.ChatId)).ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void See(string? id) { if (GoogleRenumbering.IsGoogleChat(id)) seen.Add(id!); }
        foreach (var chat in known) See(GoogleModels.Qualify(chat.Id));
        foreach (var chat in Chats.AllLoadedChats) { See(chat.Id); foreach (var member in chat.MemberChatIds) See(member); }
        foreach (var groupId in Merges.GroupIds)
            if (Merges.Find(groupId) is { } group) { foreach (var member in group.Members) See(member.Id); See(group.SendingRoute?.ChatId); See(group.PinnedRoute?.ChatId); }
        foreach (var id in Labels.AssignedChatIds) See(id);
        foreach (var id in Chats.PinnedOrderIds) See(id);
        foreach (var snooze in snoozes) See(snooze.ChatId);
        foreach (var id in App.Ports.InterruptedSends.ChatIds) See(id);
        foreach (var record in records) See(record.ChatId);
        // Group members' faces: kept under "member:" and the member's number, and cached by Google under the conversation
        // and the member's participant id, which the phone renumbers with the conversation.
        var members = new HashSet<string>(StringComparer.Ordinal);
        var faces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chat in known.Where(c => c.Group))
            foreach (var person in chat.Participants.Where(p => !p.Self))
            {
                if (person.Id is { Length: > 0 }) members.Add("member:" + person.Id);
                if (person.NativeId is { Length: > 0 }) faces.Add(chat.Id + "|" + person.NativeId);
            }
        foreach (var chat in Chats.AllLoadedChats.Where(c => GoogleRenumbering.IsGoogleChat(c.Id) && c.Type == "group"))
            foreach (var person in chat.Participants.Where(p => p.IsSelf != true))
            {
                if (person.Id is { Length: > 0 }) members.Add("member:" + person.Id);
                if (person.AvatarUrl is { } url && url.StartsWith("google-avatar:", StringComparison.Ordinal)) faces.Add(url["google-avatar:".Length..]);
            }
        var limit = GoogleRenumbering.SweepLimit(seen);
        var sweep = GoogleRenumbering.Sweep(seen, limit);

        // Merged conversations first: one left with fewer than two members is unmerged, and its labels go to what is left,
        // as unmerging by hand does.
        var merged = await Merges.ForgetMembersAsync(GoogleRenumbering.IsGoogleChat);
        foreach (var (groupId, rest) in merged.Removed) Labels.Unmerge(groupId, rest);
        Chats.RebuildMerged();
        var labels = Labels.ForgetWhere(GoogleRenumbering.IsGoogleChat);
        var pins = await Chats.ForgetPinnedAsync(GoogleRenumbering.IsGoogleChat);
        var prefs = App.Ports.LocalChatPreferences switch
        {
            LocalChatPreferenceStore preferences => await Task.Run(() => preferences.Forget(profile, sweep)),
            ReplicaChatPreferences replicated => await replicated.ForgetAsync(profile, sweep),
            _ => 0,
        };
        var drafts = await Composer.ForgetDraftsAsync(profile, sweep, GoogleRenumbering.IsGoogleChat)
            + await conversationWindows.ForgetDraftsAsync(profile, sweep, GoogleRenumbering.IsGoogleChat);
        foreach (var snooze in snoozes) { await App.Ports.ChatSnoozes.SetAsync(profile, snooze.ChatId, null); Chats.ApplySnooze(snooze.ChatId, null); }
        var rows = Chats.ForgetRows(GoogleRenumbering.IsGoogleChat);
        var names = App.Ports.ContactNames switch
        {
            LocalContactNameStore nameStore => await Task.Run(() => nameStore.Forget(profile, sweep.Select(id => "chat:" + id))),
            ReplicaContactNames replicated => await replicated.ForgetAsync(profile, sweep.Select(id => "chat:" + id)),
            _ => 0,
        };
        var (photos, legacyPhotos) = await App.Ports.Avatars.ForgetAsync(profile, sweep);
        // Kept pictures (ProviderAvatarReader), then Google's own avatar cache and its markers, counted apart: only the first
        // are pictures anyone saw as kept.
        var avatars = await App.Ports.MediaCache.DeleteAsync(profile, sweep.Select(id => "chat-avatar:" + id).Concat(members.Select(member => "chat-avatar:" + member)));
        var googleAvatars = await App.Ports.MediaCache.DeleteAsync(profile, await google.AvatarCacheKeysAsync([.. sweep.Select(GoogleModels.Native).Concat(faces)]));
        await google.ForgetAvatarsAsync();
        App.Ports.ProviderAvatars.Forget(seen.Concat(members));
        // Histories held: every Google conversation's, and every merged conversation's that had a Google member; the thread copies
        // in memory and on this PC (a merge keeps none of its own), and the copies earlier builds saved.
        var histories = sweep.Concat(merged.Changed).ToArray();
        foreach (var id in histories) App.Ports.ConversationCache.Remove(id);
        if (App.Ports.ThreadCopies is { } copies) foreach (var id in sweep) copies.Forget(id);
        var snapshots = (await App.Ports.State.RemoveIdsAsync(profile, "cache", sweep.Select(id => "thread:" + id).Concat(histories.Select(id => "history:" + id)))).Count;
        var unarchive = (await App.Ports.State.RemoveIdsAsync(profile, "incoming-unarchive", sweep)).Count;
        var sends = 0;
        foreach (var id in App.Ports.InterruptedSends.ChatIds.Where(GoogleRenumbering.IsGoogleChat).ToArray()) { await App.Ports.InterruptedSends.DismissAsync(id, all: true); sends++; }
        // A refused Google send still on its row would be sent by Retry to whoever has its number now.
        var refused = App.Ports.Outbox.ForgetRefused(GoogleRenumbering.IsGoogleChat);
        // Send later's Google messages go with the drafts: after renumbering, the number they name is someone else's
        // conversation. Reminders on saved Google messages end too, since opening one would open that other conversation;
        // the saved messages themselves stay, as Saved Messages always do here.
        var scheduled = App.Ports.ScheduledSends is { } later ? await later.ForgetAsync(GoogleRenumbering.IsGoogleChat) : 0;
        var reminders = 0;
        foreach (var item in await App.Ports.SavedMessages.ListAsync((await App.Ports.SavedMessageAccountsAsync()).Values))
            if (item.RemindAt is not null && GoogleRenumbering.IsGoogleChat(item.Chat.Id))
            { await App.Ports.SavedMessages.SetReminderAsync(item.Scope, item.Chat, item.Message, null); reminders++; }
        var notifications = 0;
        foreach (var record in records)
        {
            // The toast first: taking it away reads the record.
            try { await App.Ports.Toasts.RemoveAsync(record.Id); } catch (Exception) { /* A toast already gone is fine. */ }
            try { if (await App.Ports.NotificationRecords.DeleteAsync(record.Id)) notifications++; } catch (Exception) { /* Left for the next reset. */ }
        }
        // The search archive and the conversations and messages the backend holds, filled again from the phone.
        await google.ResetLocalAsync(profile);
        App.Ports.SearchCatalog.Invalidate(new RealtimeEvent(RealtimeKind.Disconnected, Scope: "google-direct:"));

        await Chats.ReloadRestoredAsync();
        LabelsChanged("reset");
        AppLog.Write($"google reset ids={seen.Count} sweep={(limit is { } last ? last.ToString(System.Globalization.CultureInfo.InvariantCulture) : "skipped")} " +
            $"prefs={prefs} pins={pins} merges={merged.Changed.Count} unmerged={merged.Removed.Count} labels={labels} drafts={drafts} " +
            $"snoozes={snoozes.Length} rows={rows} names={names} photos={photos} legacy_photos={legacyPhotos} avatars={avatars} google_avatars={googleAvatars} snapshots={snapshots} unarchive={unarchive} " +
            $"sends={sends} refused={refused} scheduled={scheduled} reminders={reminders} notifications={notifications} archive=cleared");
        // Re-read from the phone under its current numbers.
        for (var waited = 0; Chats.IsBusy && waited < 100 && !closed; waited++) await Task.Delay(100);
        if (!closed) await Chats.RefreshChosenAsync();
        return (true, $"Done. Removed {Plural(pins, "pin")}, labels from {Plural(labels, "conversation")}, {Plural(drafts, "draft")} and {Plural(photos + legacyPhotos + avatars, "saved picture")}.");
    }

    private static string Plural(int count, string one) => count == 1 ? "1 " + one : count.ToString(System.Globalization.CultureInfo.CurrentCulture) + " " + one + "s";

    // The list's selection goes without taking focus from Settings, where the reset was started.
    private void LeaveConversation()
    {
        showingConversation = false;
        ChatList.SelectedItem = null;
        UpdateLayoutMode();
    }
}
