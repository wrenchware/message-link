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
            Merges.Observe(Chats.AllLoadedChats);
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
            var selected = choice.Additions.ToArray();
            if (selected.Any(c => conversationWindows.IsOpen(c.Id)))
            { ShowChatListNotice("Close the selected conversations' separate windows before merging them. Their drafts will be kept."); return; }
            await Composer.FlushDraftsAsync();
            if (Composer.HasDrafts && !Composer.DraftsSaved) { ShowChatListNotice("Save the current draft before merging conversations."); return; }
            var id = await Merges.MergeAsync(picker.TitleBox!.Text, selected);
            IncludeMergeChoices(selected);
            AppLog.Write($"merge chosen suggested={picker.SuggestedChosen} other={picker.OtherChosen} phones_differ={picker.CautionShown}");
            // The merged row wears every label its conversations wore, Voice call records it took in included.
            TransferLabels(() => Labels.Merge(id, Merges.Members(id).Select(member => member.Id)), "merge");
            Chats.RebuildMerged();
            await History.OpenAsync(await App.Ports.ChatReader.GetChatAsync(id));
            ChatList.SelectedItem = Chats.Chats.FirstOrDefault(c => c.Chat.Id == id);
        }
        catch (Exception failure) { ShowChatListNotice(MergedConversations.FailureWords(failure, "Could not merge these conversations. Refresh the list and try again.")); }
        finally { lease.Dispose(); }
    }

    private IReadOnlyList<ChatSummary> MergeCandidates(IReadOnlyCollection<ChatSummary> anchor) =>
        MergeSuggestions.Candidates(anchor, Chats.AllLoadedChats, Merges.MemberIds(), App.Ports.KnownGoogleConversations);

    // A saved directory choice may never have been in this window's inbox. Retain it there once chosen so unmerge
    // restores its row too, and subsequent additions use the same current summary.
    private void IncludeMergeChoices(IEnumerable<ChatSummary> choices)
    {
        var loaded = Chats.AllLoadedChats.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var choice in choices) if (loaded.Add(choice.Id)) Chats.IncludeCreatedChat(choice);
    }

    private void EnableOlderMergeChoices(MergePickerContent picker, IReadOnlyCollection<ChatSummary> anchors)
    {
        picker.EnableOlderLoading(Chats.LoadMoreCommand, () =>
        {
            Merges.Observe(Chats.AllLoadedChats);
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
            Merges.Observe(Chats.AllLoadedChats);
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
        // A separate window holds its own copy of the history, paged under the old membership.
        if (conversationWindows.IsOpen(id)) { ShowChatListNotice("Move this conversation to the main window before adding to it."); return; }
        if (selected.Any(c => conversationWindows.IsOpen(c.Id)))
        { ShowChatListNotice("Close the selected conversations' separate windows before adding them. Their drafts will be kept."); return; }
        await Composer.FlushDraftsAsync();
        if (Composer.HasDrafts && !Composer.DraftsSaved) { ShowChatListNotice("Save the current draft before adding conversations."); return; }
        await Merges.AddMembersAsync(id, selected);
        IncludeMergeChoices(selected);
        AppLog.Write($"{log} added={selected.Count} members={Merges.Find(id)?.Members.Length ?? 0}");
        AppLog.Write($"merge chosen suggested={picker.SuggestedChosen} other={picker.OtherChosen} phones_differ={picker.CautionShown}");
        // An added conversation's labels move onto the merged row, as at merge time.
        TransferLabels(() => Labels.Merge(id, Merges.Members(id).Select(member => member.Id)), "merge");
        App.Ports.ConversationCache.Remove(id);
        Chats.RebuildMerged();
        var shown = History.ActiveChatId;
        if (shown == id) await History.ReloadMembershipAsync();
        else if (open || shown is not null && selected.Any(c => c.Id == shown))
        {
            await History.OpenAsync(await App.Ports.ChatReader.GetChatAsync(id));
            ChatList.SelectedItem = Chats.Chats.FirstOrDefault(c => c.Chat.Id == id);
        }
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
            Merges.Observe(Chats.AllLoadedChats);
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
            // A separate window holds its own copy of the history, paged under the old membership.
            if (conversationWindows.IsOpen(chat.Id) || conversationWindows.IsOpen(memberId))
            { ShowChatListNotice("Move this conversation to the main window before changing it."); return; }
            await Composer.FlushDraftsAsync();
            if (Composer.HasDrafts && !Composer.DraftsSaved) { ShowChatListNotice("Save the current draft before removing a conversation."); return; }
            var before = Merges.Find(chat.Id);
            var removed = (await Merges.RemoveMemberAsync(chat.Id, memberId)).ToHashSet(StringComparer.Ordinal);
            var after = Merges.Find(chat.Id);
            var routeCleared = before?.SendingRoute is not null && after?.SendingRoute is null;
            // What leaves keeps the labels the merged row wears, as unmerging gives them; the merged row keeps its own, so
            // they are copied rather than moved (LabelStore.Unmerge would take them off the merged row).
            var moved = 0;
            TransferLabels(() =>
            {
                foreach (var label in Labels.For(chat.Id))
                    foreach (var id in removed)
                        if (Labels.Set(id, label.Id, true)) moved++;
                return moved > 0;
            }, "merge-remove");
            App.Ports.ConversationCache.Remove(chat.Id);
            // The saved copy loses the rows of what left, or the next cold open would draw them first and keep them as older
            // history.
            if (await App.Ports.ConversationCache.ReadSavedAsync(chat.Id) is { } saved)
                await App.Ports.ConversationCache.SaveAsync(ConversationViewModel.WithoutMembers(saved, removed));
            Chats.RebuildMerged();
            var open = History.ActiveChatId == chat.Id;
            if (open)
            {
                History.DropMembers(removed);
                await History.ReloadMembershipAsync();
            }
            AppLog.Write($"merge remove members_before={before?.Members.Length ?? 0} members_after={after?.Members.Length ?? 0} " +
                $"route_cleared={routeCleared} open={open} labels_moved={moved}");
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
            var originals = Merges.Find(chat.Id)?.Members ?? [];
            var dialog = new ContentDialog { XamlRoot = root, Title = "Unmerge this conversation?", PrimaryButtonText = "Unmerge", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close, Content = new TextBlock { Text = "The original conversations will appear separately again, with their messages, drafts and service settings intact.\n\n" +
                    string.Join("\n", members.Select(c => c.Network + " · " + c.Title).Distinct()), TextWrapping = TextWrapping.Wrap } };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            if (at.Profile is null || !await at.StillAsync()) return;
            if (conversationWindows.IsOpen(chat.Id)) { ShowChatListNotice("Move this conversation to the main window before unmerging it."); return; }
            await Composer.FlushDraftsAsync();
            if (Composer.HasDrafts && !Composer.DraftsSaved) { ShowChatListNotice("Save the current draft before unmerging."); return; }
            var here = History.ActiveChatId == chat.Id;
            // One of the rows the list shows again: a Voice text route made up for a call is not one, and opened nothing.
            target = here ? MergedConversations.UnmergeTarget(History.SendChatId, members,
                Chats.AllLoadedChats.Select(c => c.Id).ToHashSet(StringComparer.Ordinal)) : null;
            if (here) History.Deselect();
            await Merges.UnmergeAsync(chat.Id);
            IncludeMergeChoices(originals);
            // Each conversation listed on its own again keeps the labels the merged row had.
            TransferLabels(() => Labels.Unmerge(chat.Id, members.Select(member => member.Id)), "unmerge");
            Chats.RebuildMerged();
        }
        catch (Exception failure) { ShowChatListNotice(MergedConversations.FailureWords(failure, "Could not unmerge this conversation. Try again.")); return; }
        finally { lease.Dispose(); }
        if (target is null || closed || Chats.AllLoadedChats.FirstOrDefault(c => c.Id == target) is not { } row) return;
        // The unmerge is done whatever happens here. Opening from the list's own row needs no read that can fail (an
        // Instagram that is not connected throws, which would read as the unmerge failing); the conversation's own
        // loading reports anything wrong with its history.
        await History.OpenAsync(row);
        ChatList.SelectedItem = Chats.Chats.FirstOrDefault(c => c.Chat.Id == target);
        AppLog.Write("merge unmerge reopened=list-row");
    }
}
