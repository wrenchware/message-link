using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private MergedConversations Merges => App.Ports.Merges;
    private async Task MergeConversationAsync(ChatSummary chat, XamlRoot root)
    {
        if (dialogOpen || ChatBusy) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var at = await ProfileEpochs.ReadAsync(accessTokens);
            await Merges.EnsureLoadedAsync();
            Merges.Observe(Chats.Inbox.AllLoadedChats);
            var candidates = MergeCandidates([chat]);
            var suggestions = MergeSuggestions.Find([chat], candidates);
            AppLog.Write(MergeSuggestions.LogLine(candidates.Count, suggestions));
            // The merged conversations this one could join: a person's other conversations already merged are
            // never candidates of their own, so without these the only way in would be to find the merged row and use its Add.
            var joinable = MergeJoins.Targets(Merges, [chat]);
            using var picker = new MergePickerContent("Combine existing chats with the same person into one history in Message Link. Replies keep their original service. You can unmerge at any time.",
                "Starting with " + chat.Title + " · " + chat.Network, [chat], candidates, suggestions, Merges.ServiceLabel, Merges.ServiceRouteLabel,
                MergedConversations.MaxMembers - 1, chat.Title, joinable: joinable);
            AppLog.Write($"merge joinable offered={joinable.Count} suggested={MergeJoins.Suggest([chat], joinable).Count}");
            EnableOlderMergeChoices(picker, [chat]);
            var dialog = new ContentDialog { XamlRoot = root, Title = "Merge conversations", Content = picker,
                PrimaryButtonText = "Merge", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false };
            picker.SelectionChanged += (_, _) =>
            {
                dialog.IsPrimaryButtonEnabled = picker.IsValid;
                dialog.PrimaryButtonText = picker.JoinChosen ? "Add" : "Merge";
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            if (at.Profile is null || !await at.StillAsync()) return;
            if (picker.Choice is not { } choice) return;
            // A merged conversation was chosen: this one (and any plain ones chosen with it) joins it, exactly as its Add.
            if (choice.JoinId is { } joinId)
            {
                await AddChosenToMergeAsync(joinId, choice.Additions, picker, "merge join", open: true);
                return;
            }
            var edit = await Membership.MergeAsync(picker.TitleBox!.Text, choice.Additions);
            if (edit.Refused is { } why)
            {
                ShowChatListNotice(why == MembershipRefusal.DraftNotSaved ? "Save the current draft before merging conversations."
                    : "Close the selected conversations' separate windows before merging them. Their drafts will be kept.");
                return;
            }
            AppLog.Write($"merge chosen suggested={picker.SuggestedChosen} other={picker.OtherChosen} phones_differ={picker.CautionShown}");
            await ShowMergedAsync(edit.Open!);
        }
        catch (Exception failure) { ShowChatListNotice(MergedConversations.FailureWords(failure, "Could not merge these conversations. Refresh the list and try again.")); }
        finally { lease.Dispose(); }
    }

    private IReadOnlyList<ChatSummary> MergeCandidates(IReadOnlyCollection<ChatSummary> anchor) =>
        MergeSuggestions.Candidates(anchor, Chats.Inbox.AllLoadedChats, Merges.MemberIds(), App.Ports.KnownGoogleConversations);

    // Every change to a merged conversation's membership, and everything it does here; this window keeps its dialogs and words.
    private MergeMembership? membership;
    private MergeMembership Membership => membership ??= new(Merges, Labels, Chats.Inbox, App.Ports.ConversationCache, History, Composer,
        conversationWindows.IsOpen, change =>
        {
            if (change is not null) LabelsChanged(change);
            else ShowChatListNotice("Could not move this conversation's labels. Check them in its Labels menu.");
        });

    // Opens a merged conversation reading it afresh, and selects its row.
    private async Task ShowMergedAsync(string id)
    {
        await History.OpenAsync(await App.Ports.ChatReader.GetChatAsync(id));
        ChatList.SelectedItem = Chats.Chats.FirstOrDefault(c => c.Chat.Id == id);
    }

    private void EnableOlderMergeChoices(MergePickerContent picker, IReadOnlyCollection<ChatSummary> anchors)
    {
        picker.EnableOlderLoading(Chats.LoadMoreCommand, () =>
        {
            Merges.Observe(Chats.Inbox.AllLoadedChats);
            var candidates = MergeCandidates(anchors);
            var suggestions = MergeSuggestions.Find(anchors, candidates);
            AppLog.Write(MergeSuggestions.LogLine(candidates.Count, suggestions));
            return (candidates, suggestions, Chats.StatusIsAdvisory ? null : Chats.Status);
        });
    }

    // Adds conversations to a merged one. Local only, like merging: no service is asked or told anything. Details' "Also on"
    // opens it with that conversation already checked; the user still chooses Add.
    private async Task AddToMergeAsync(ChatSummary chat, XamlRoot root, string? preselect = null)
    {
        if (dialogOpen || ChatBusy) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var at = await ProfileEpochs.ReadAsync(accessTokens);
            await Merges.EnsureLoadedAsync();
            Merges.Observe(Chats.Inbox.AllLoadedChats);
            if (Merges.Find(chat.Id) is not { } group) return;
            var room = MergedConversations.MaxMembers - group.Members.Length;
            if (room <= 0) { ShowChatListNotice("A merged conversation holds up to eight conversations."); return; }
            // Said before the dialog rather than after it, for Details' "Also on" in a conversation's own window.
            if (preselect is not null && conversationWindows.IsOpen(chat.Id)) { ShowChatListNotice("Move this conversation to the main window before adding to it."); return; }
            var members = Merges.Members(chat.Id);
            var candidates = MergeCandidates(members);
            var suggestions = MergeSuggestions.Find(members, candidates);
            AppLog.Write(MergeSuggestions.LogLine(candidates.Count, suggestions));
            using var picker = new MergePickerContent("Add more chats with the same person to this history in Message Link. Replies keep their original service.",
                "Adding to " + chat.Title, members, candidates, suggestions, Merges.ServiceLabel, Merges.ServiceRouteLabel, room, null,
                preselect is null ? null : new HashSet<string>([preselect], StringComparer.Ordinal));
            EnableOlderMergeChoices(picker, members);
            var dialog = new ContentDialog { XamlRoot = root, Title = "Add to merged conversation", Content = picker,
                PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = picker.IsValid };
            picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.IsValid;
            if (preselect is not null) AppLog.Write($"merge also-on opened preselected={picker.Selected.Count}");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            if (at.Profile is null || !await at.StillAsync()) return;
            await AddChosenToMergeAsync(chat.Id, picker.Selected, picker, "merge add");
        }
        catch (Exception failure) { ShowChatListNotice(MergedConversations.FailureWords(failure, "Could not add to this merged conversation. Refresh the list and try again.")); }
        finally { lease.Dispose(); }
    }

    // What adding to a merged conversation does once the user has chosen, from its own Add or from a plain conversation's
    // Merge that chose it (the starting conversation among the additions then). Throws as the add does; the caller says so.
    // Opened is how Merge ends, so a join from its dialog opens the merged conversation as a new merge does; Add opens it
    // only when one of the added conversations was the one open.
    private async Task AddChosenToMergeAsync(string id, IReadOnlyList<ChatSummary> selected, MergePickerContent picker, string log, bool open = false)
    {
        var edit = await Membership.AddAsync(id, selected, open);
        if (edit.Refused is { } why)
        {
            ShowChatListNotice(why switch
            {
                MembershipRefusal.MergedInOwnWindow => "Move this conversation to the main window before adding to it.",
                MembershipRefusal.ChosenInOwnWindow => "Close the selected conversations' separate windows before adding them. Their drafts will be kept.",
                _ => "Save the current draft before adding conversations.",
            });
            return;
        }
        AppLog.Write($"{log} added={selected.Count} members={edit.MembersAfter}");
        AppLog.Write($"merge chosen suggested={picker.SuggestedChosen} other={picker.OtherChosen} phones_differ={picker.CautionShown}");
        if (edit.Open is { } opened) await ShowMergedAsync(opened);
    }

    // Takes one conversation back out of a merged conversation: the undo for adding it. Local only, like merging: no service
    // is asked or told anything. The merged conversation keeps its name, local preferences, labels and sending choice (unless
    // the choice was the conversation leaving); the conversation that leaves is listed on its own again. Unmerge is the
    // answer for a merge of two, so it is never offered there.
    internal async Task RemoveFromMergeAsync(ChatSummary chat, XamlRoot root)
    {
        if (dialogOpen || ChatBusy) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var at = await ProfileEpochs.ReadAsync(accessTokens);
            await Merges.EnsureLoadedAsync();
            Merges.Observe(Chats.Inbox.AllLoadedChats);
            if (Merges.Find(chat.Id) is not { } group) return;
            if (!Merges.CanRemoveMember(chat.Id)) { ShowChatListNotice("A merged conversation keeps at least two conversations. Unmerge it instead."); return; }
            // Only the conversations the user chose. Voice call records and text routes that joined through a Voice member
            // leave with it.
            var choices = new RadioButtons
            {
                ItemsSource = group.Members.Select(member => Merges.Source(member.Id) ?? member)
                    .Select(member => Merges.ServiceLabel(member) + (MergedConversations.IsCall(member) ? " · Calls and voicemail" : "")).ToArray()
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choices, "Conversation to remove");
            var body = new StackPanel { Spacing = 12, MinWidth = 300, MaxWidth = 440 };
            body.Children.Add(choices);
            body.Children.Add(new TextBlock { Text = "The conversation goes back to the list on its own with its messages and drafts. Nothing changes on the service.",
                TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = root, Title = "Remove from merged conversation", Content = body,
                PrimaryButtonText = "Remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false };
            choices.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choices.SelectedIndex >= 0;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || choices.SelectedIndex < 0) return;
            var memberId = group.Members[choices.SelectedIndex].Id;
            if (at.Profile is null || !await at.StillAsync()) return;
            var edit = await Membership.RemoveAsync(chat.Id, memberId);
            if (edit.Refused is { } why)
            {
                ShowChatListNotice(why == MembershipRefusal.DraftNotSaved ? "Save the current draft before removing a conversation."
                    : "Move this conversation to the main window before changing it.");
                return;
            }
            AppLog.Write($"merge remove members_before={edit.MembersBefore} members_after={edit.MembersAfter} " +
                $"route_cleared={edit.RouteCleared} open={edit.WasOpen} labels_moved={edit.LabelsMoved}");
        }
        // Taking out a Voice conversation takes the same person's other chosen Voice conversation with it, which can leave
        // fewer than two.
        catch (InvalidOperationException e) when (e.Message == "Unmerge instead")
        { ShowChatListNotice("A merged conversation keeps at least two conversations. Unmerge it instead."); }
        catch (Exception failure) { ShowChatListNotice(MergedConversations.FailureWords(failure, "Could not remove this conversation. Refresh the list and try again.")); }
        finally { lease.Dispose(); }
    }

    // A service was signed out: every merged conversation that always sent with one of its conversations goes back to the
    // usual rule and says so once (MergedConversations.EndPinsAsync). An open one is told now; any other when next opened.
    internal async Task EndRoutePinsAsync(Func<ChatSummary, bool> signedOut, string service)
    {
        try
        {
            var ended = await Merges.EndPinsAsync(signedOut);
            if (ended.Count == 0 || closed) return;
            AppLog.Write($"merged route pins ended reason=signed-out service={service} count={ended.Count}");
            foreach (var id in ended)
            {
                if (History.ActiveChatId == id) History.RefreshAutomaticSendRoute();
                conversationWindows.ViewFor(id)?.History.RefreshAutomaticSendRoute();
            }
        }
        catch (Exception) { AppLog.Write($"merged route pins end failed service={service}"); }
    }

    private async Task UnmergeConversationAsync(ChatSummary chat, XamlRoot root)
    {
        if (dialogOpen || ChatBusy) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        string? target = null;
        try
        {
            var at = await ProfileEpochs.ReadAsync(accessTokens);
            var members = Merges.Members(chat.Id);
            var dialog = new ContentDialog { XamlRoot = root, Title = "Unmerge this conversation?", PrimaryButtonText = "Unmerge", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close, Content = new TextBlock { Text = "The original conversations will appear separately again, with their messages, drafts and service settings intact.\n\n" +
                    string.Join("\n", members.Select(c => c.Network + " · " + c.Title).Distinct()), TextWrapping = TextWrapping.Wrap } };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            if (at.Profile is null || !await at.StillAsync()) return;
            var edit = await Membership.UnmergeAsync(chat.Id);
            if (edit.Refused is { } why)
            {
                ShowChatListNotice(why == MembershipRefusal.DraftNotSaved ? "Save the current draft before unmerging."
                    : "Move this conversation to the main window before unmerging it.");
                return;
            }
            target = edit.Open;
        }
        catch (Exception failure) { ShowChatListNotice(MergedConversations.FailureWords(failure, "Could not unmerge this conversation. Try again.")); return; }
        finally { lease.Dispose(); }
        if (target is null || closed || Chats.Inbox.AllLoadedChats.FirstOrDefault(c => c.Id == target) is not { } row) return;
        // The unmerge is done whatever happens here. Opening from the list's own row needs no read that can fail (an
        // Instagram that is not connected throws, which would read as the unmerge failing); the conversation's own
        // loading reports anything wrong with its history.
        await History.OpenAsync(row);
        ChatList.SelectedItem = Chats.Chats.FirstOrDefault(c => c.Chat.Id == target);
        AppLog.Write("merge unmerge reopened=list-row");
    }
}
