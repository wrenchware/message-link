using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MessageLink.Core.Messaging;
using MessageLink.Core.Backend;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

public enum InboxScope { Inbox, Unread, Archived, Spam, Drafts }
public sealed record ChatFilter(string Label, string? AccountId = null, string? Network = null);

// What a conversation is, rather than which service it came from. Google Voice threads every call and every voicemail
// the way it threads a conversation, so they sit in the inbox among ordinary chats with no way to see only one sort.
// It is a second choice beside the service rather than more service rows, because the useful question is usually a
// combination: this account's voicemail, or calls across everything.
public enum ChatKind { All, Messages, Calls, Voicemails }

// Why the list is empty, as ChatListViewModel.EmptyState decides it; the names are also the log's words.
public enum EmptyListReason { NoService, Filtered, LoadedOnly, Empty }
public sealed record EmptyListState(string Text, EmptyListReason Reason, bool OffersAddAccount, bool OffersClearFilters);

/// <summary>
/// The conversation list: the window's view of its <see cref="InboxState"/>. It reconciles each snapshot the inbox publishes into
/// <see cref="Chats"/>, narrowed by the view, services, kind and labels chosen here, and adds what only the window's rows show: the draft and
/// typing lines, a row's working swirl, the conversation New chat opened and the row held while it is read.
/// </summary>
/// <param name="merges">The merges a service filter looks through, to list a merged row when one of its members matches.</param>
/// <param name="labels">The labels the list is narrowed to and each row shows.</param>
/// <param name="drafts">The saved drafts behind each row's draft line and the Drafts view.</param>
public sealed partial class ChatListViewModel : ObservableObject, IDisposable, INoticeSource
{
    private readonly MergedConversations? merges;
    private readonly LabelStore? labels;
    private readonly ComposerDrafts? drafts;
    public ChatListViewModel(InboxState inbox, MergedConversations? merges = null, LabelStore? labels = null, ComposerDrafts? drafts = null)
    {
        Inbox = inbox; this.merges = merges; this.labels = labels; this.drafts = drafts;
        inbox.Published += Reconcile;
        inbox.RowChanged += RowChanged;
        inbox.RowWorkChanged += RowWorkChanged;
        inbox.Notice += Noticed;
        inbox.NewMessages += NewMessagesArrived;
        inbox.PropertyChanged += InboxChanged;
        if (drafts is not null) drafts.Changed += DraftChanged;
    }

    /// <summary>The inbox this list shows.</summary>
    public InboxState Inbox { get; }

    // See ProgressIndicator: how long a row works before it says so. Settable so the offline checks can watch both
    // sides of it without waiting out the real delay.
    public TimeSpan ProgressDelay { get; init; } = ProgressIndicator.Delay;
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;

    public bool IsBusy => Inbox.IsBusy;
    public bool IsListLoading => Inbox.IsListLoading;
    public bool HasMore => Inbox.HasMore;
    private void InboxChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(InboxState.IsBusy) or nameof(InboxState.IsListLoading) or nameof(InboxState.HasMore)) OnPropertyChanged(e.PropertyName);
        if (e.PropertyName is nameof(InboxState.IsBusy) or nameof(InboxState.HasMore)) { RefreshCommand.NotifyCanExecuteChanged(); LoadMoreCommand.NotifyCanExecuteChanged(); }
    }

    [ObservableProperty] private string status = "Connect to load conversations.";
    private bool markingAdvisory;
    public bool StatusIsAdvisory { get; private set; } = true;
    partial void OnStatusChanging(string value) { if (!markingAdvisory) StatusIsAdvisory = false; }
    private void Advisory(string value)
    {
        markingAdvisory = true; StatusIsAdvisory = true;
        try { Status = value; }
        finally { markingAdvisory = false; }
    }
    private void Noticed(object? sender, InboxNotice notice)
    {
        if (notice.Text is not { } text) UpdateSummaryStatus();
        else if (notice.Advisory) Advisory(text);
        else Status = text;
    }
    [ObservableProperty] private string title = "Chats";
    [ObservableProperty] private InboxScope scope;
    public FillableCollection<ChatItemViewModel> Chats { get; } = new();
    /// <summary>A realtime batch brought a new message to a conversation this list shows.</summary>
    public event EventHandler? NewMessagesReceived;
    // Events name the provider's conversation, and a merged one is listed under its own row, so a member's id counts.
    private void NewMessagesArrived(object? sender, IReadOnlyList<string> ids)
    {
        if (ids.Any(id => Chats.Any(c => c.Chat.Id == id || c.Chat.MemberChatIds.Contains(id)))) NewMessagesReceived?.Invoke(this, EventArgs.Empty);
    }

    public ObservableCollection<ChatFilter> Filters { get; } = [new("All services")];
    private IReadOnlyList<ChatFilter> selectedFilters = Array.Empty<ChatFilter>();
    public IReadOnlyList<ChatFilter> SelectedFilters => selectedFilters;
    // Single-choice callers (Commands, New chat) retain their existing behavior. Multiple choices have no preferred account.
    public ChatFilter? SelectedFilter
    {
        get => selectedFilters.Count == 1 ? selectedFilters[0] : Filters.FirstOrDefault();
        set => SetServiceFilters(value is null ? [] : [value]);
    }
    public void SetServiceFilters(IEnumerable<ChatFilter> choices)
    {
        var next = choices.Where(f => f.AccountId is not null || f.Network is not null).Distinct().ToArray();
        if (selectedFilters.SequenceEqual(next)) return;
        selectedFilters = Array.AsReadOnly(next);
        OnPropertyChanged(nameof(SelectedFilters)); OnPropertyChanged(nameof(SelectedFilter));
        OnPropertyChanged(nameof(FilterDescription)); OnPropertyChanged(nameof(HasAccountFilter));
        OnPropertyChanged(nameof(AccountFilterLabel)); Rebuild();
    }
    public void ToggleServiceFilter(ChatFilter filter)
    {
        if (filter.AccountId is null && filter.Network is null) SetServiceFilters([]);
        else SetServiceFilters(selectedFilters.Contains(filter) ? selectedFilters.Where(f => f != filter) : selectedFilters.Append(filter));
    }
    public string FilterDescription
    {
        get
        {
            var filter = HasAccountFilter ? AccountFilterLabel : null;
            var scopeLabel = Scope == InboxScope.Inbox ? null : Scope.ToString();
            var kindLabel = Kind == ChatKind.All ? null : Kind.ToString();
            return string.Join(" · ", new[] { scopeLabel, filter, kindLabel, LabelFilterName }.OfType<string>()) is { Length: > 0 } label ? label : "All";
        }
    }
    public bool HasAccountFilter => selectedFilters.Count > 0;
    /// <summary>
    /// Whether anything narrows the list: a view other than the inbox, a service, a kind or a label. Exactly what
    /// ClearFilters(InboxScope.Inbox) would change, so a Clear filters link shown on this does something when pressed.
    /// </summary>
    public bool HasActiveFilters => Scope != InboxScope.Inbox || HasAccountFilter || Kind != ChatKind.All || HasLabelFilter;

    /// <summary>
    /// What an empty list says, and which ways out it offers. With no service set up there is nothing to filter or load:
    /// one line and a way to add an account, not "No matches in loaded chats." with Clear filters and Load more links over
    /// a list that has nothing to match. Clear filters is offered only while a filter is on.
    /// </summary>
    public static EmptyListState EmptyState(bool noServiceSetUp, bool hasMore, bool filtered) => noServiceSetUp
        ? new("No accounts connected yet.", EmptyListReason.NoService, OffersAddAccount: true, OffersClearFilters: false)
        : new(hasMore ? "No matches in loaded chats." : "No conversations in this view.",
            filtered ? EmptyListReason.Filtered : hasMore ? EmptyListReason.LoadedOnly : EmptyListReason.Empty,
            OffersAddAccount: false, OffersClearFilters: filtered);
    // The service switcher appears only when there is a meaningful choice. Account rows are added only for a
    // provider that actually exposes more than one account, so two filters means "all" plus one service.
    public bool HasMultipleSources => Filters.Count > 2;
    // The pinned rows held above the scrolling list (Settings, "Freeze pinned conversations"), in the
    // main inbox only. They stay in Chats too, where the window hides them, so selection, Up and Down and Ctrl+1–9 keep
    // the one list's order whether or not pins are frozen.
    public ObservableCollection<ChatItemViewModel> FrozenChats { get; } = [];
    private bool freezePinned;
    public bool FreezePinned
    {
        get => freezePinned;
        set
        {
            if (freezePinned == value) return;
            freezePinned = value;
            Rebuild();
        }
    }
    private void UpdateFrozen(IReadOnlyList<ChatItemViewModel> rows)
    {
        var freeze = freezePinned && !HasActiveFilters;
        if (!freeze)
        {
            for (var i = 0; i < rows.Count; i++) rows[i].SetFrozen(false);
            if (FrozenChats.Count > 0) FrozenChats.Clear();
            return;
        }
        var frozen = new List<ChatItemViewModel>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var isFrozen = row.IsRealChat && row.Chat.IsPinned;
            row.SetFrozen(isFrozen);
            if (isFrozen) frozen.Add(row);
        }
        if (FrozenChats.SequenceEqual(frozen) || CollectionReordering.TrySingleMove(FrozenChats, frozen)) return;
        FrozenChats.Clear();
        foreach (var row in frozen) FrozenChats.Add(row);
    }
    private bool showServiceBadges = true;
    public bool ShowServiceBadges
    {
        get => showServiceBadges;
        set
        {
            if (showServiceBadges == value) return;
            showServiceBadges = value;
            foreach (var item in Chats) item.ShowNetwork = Inbox.Snapshot.MultipleSources && value;
        }
    }
    public string AccountFilterLabel => string.Join(", ", selectedFilters.Select(f => f.Label));
    [ObservableProperty] private ChatKind kind;
    partial void OnKindChanged(ChatKind value) { OnPropertyChanged(nameof(FilterDescription)); Rebuild(); }
    // A call thread of any sort — missed, answered, outgoing, or one nobody picked up. Voicemail is its own kind,
    // because a voicemail is something to listen to rather than a record of a call that happened.
    public static bool Matches(ChatKind kind, string? callKind) => kind switch
    {
        ChatKind.Messages => callKind is null,
        ChatKind.Calls => callKind is "missed" or "incoming" or "outgoing" or "unanswered",
        ChatKind.Voicemails => callKind == "voicemail",
        _ => true,
    };
    // Google Voice keeps every call as a thread of its own, and a business that called twice would be two rows of
    // "Voice call". A call answered, made or not picked up leaves nothing to do, so it has no row, unread or badge of its
    // own: Calls lists it with the rest. A missed call and a voicemail keep theirs. The phone's list follows the same rule.
    private bool Listed(ChatSummary chat) => Kind == ChatKind.Calls || !ShownUnread.IsQuietCall(chat);
    public void SetAccounts(IEnumerable<ChatAccount> accounts)
    {
        var prior = selectedFilters;
        var items = accounts.ToArray();
        Filters.Clear(); Filters.Add(new("All services"));
        var networks = items.GroupBy(a => a.Network, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var network in networks)
            Filters.Add(new(network.Key, Network: network.Key));
        // Hermes profiles are one assistant's personas, not separate inboxes: the single Hermes row lists them all, and each conversation's title already says which profile it is.
        foreach (var network in networks.Where(group => group.Count() > 1 &&
                     !string.Equals(group.Key, HermesThreads.Network, StringComparison.OrdinalIgnoreCase)))
            foreach (var account in network.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase))
                Filters.Add(new($"{network.Key} · {account.DisplayName}", account.Id));
        SetServiceFilters(prior.Select(old => Filters.FirstOrDefault(f => f.AccountId == old.AccountId &&
            string.Equals(f.Network, old.Network, StringComparison.OrdinalIgnoreCase))).OfType<ChatFilter>());
        OnPropertyChanged(nameof(HasMultipleSources));
    }

    // Leaving the Unread view ends the hold: the row was kept only so the list would not move while it was being read.
    partial void OnScopeChanged(InboxScope value) { heldUnreadChatId = null; heldDraftChatId = null; Title = value == InboxScope.Inbox ? "Chats" : value.ToString(); OnPropertyChanged(nameof(FilterDescription)); Rebuild(); }
    private bool CanLoad() => !IsBusy;
    private bool CanLoadMore() => !IsBusy && HasMore;

    // The app refreshes the list on its own at launch and whenever a service connects; see InboxState.RefreshAsync.
    [RelayCommand(CanExecute = nameof(CanLoad))]
    private Task RefreshAsync() => Inbox.RefreshAsync(announce: false);
    public Task RefreshChosenAsync() => Inbox.RefreshChosenAsync();
    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private Task LoadMoreAsync() => Inbox.LoadMoreAsync();

    // Every change to what the list shows here is drawn through the inbox's publish, so the clocks and the counts are read with it.
    private void Rebuild() => Inbox.Publish();

    // One row's content, from the inbox, without reconciling the whole list for it.
    private void RowChanged(object? sender, ChatSummary chat)
    {
        foreach (var item in Chats)
            if (item.Chat.Id == chat.Id) { UpdateItem(item, chat); return; }
    }
    // The last snapshot's rows decide whether a row shows its badge; see InboxSnapshot.MultipleSources.
    private void Reconcile(object? sender, InboxSnapshot snapshot)
    {
        SyncLabels();
        var existing = new Dictionary<string, ChatItemViewModel>(Chats.Count, StringComparer.Ordinal);
        for (var i = 0; i < Chats.Count; i++) existing[Chats[i].Chat.Id] = Chats[i];
        var desired = new List<ChatItemViewModel>(Chats.Count + 1);
        if (newChatDraft is not null) desired.Add(newChatDraft);
        var presented = snapshot.Rows;
        SettlePromotion(presented);
        var filtered = HasAccountFilter || Kind != ChatKind.All || HasLabelFilter;
        var held = Scope switch { InboxScope.Unread => heldUnreadChatId, InboxScope.Drafts => heldDraftChatId, _ => null };
        var visible = new List<ChatSummary>(presented.Count);
        for (var i = 0; i < presented.Count; i++)
        {
            var c = presented[i];
            if (!MergedConversations.IsMerged(c.Id) &&
                (MergedConversations.IsMerged(c.MergedIntoChatId) || (filtered ? c.MemberChatIds.Count != 0 : snapshot.ShownThroughParent(c))))
                continue;
            if (!MatchesFilters(c) || !Listed(c)) continue;
            if (InboxViews.Lists(c, Scope, HasDraft(c), MatchesLabel(c), promotion?.Id, held)) visible.Add(c);
        }
        foreach (var chat in InboxOrder.Of(visible, snapshot.PinnedRank, promotion?.Id))
        {
            if (existing.TryGetValue(chat.Id, out var item)) UpdateItem(item, chat);
            else item = new(chat);
            // Before a new row is added, so it is first drawn with its draft line and typing as they are.
            item.SetDraft(DraftFor(chat));
            item.SetTyping(TypingFor(chat));
            item.SetLoading(rowWorkShown.Contains(chat.Id));
            item.SetLabels(LabelsOf(chat));
            item.ShowNetwork = snapshot.MultipleSources && ShowServiceBadges;
            desired.Add(item);
        }
        // Preserve item identity and selection when adding pages or changing a scope.
        var ids = new HashSet<string>(desired.Count, StringComparer.Ordinal);
        for (var i = 0; i < desired.Count; i++) ids.Add(desired[i].Chat.Id);
        for (var i = Chats.Count - 1; i >= 0; i--) if (!ids.Contains(Chats[i].Chat.Id)) Chats.RemoveAt(i);
        var reordered = CollectionReordering.TrySingleMove(Chats, desired);
        // A list filled from nothing (the cached inbox at launch) goes in as one change; see FillableCollection.
        if (!reordered && Chats.Count == 0 && desired.Count > 1)
        {
            Chats.Fill(desired);
            reordered = true;
            Allocated?.Invoke(this, $"list filled in one batch rows={desired.Count}");
        }
        // Everything below i is already in its final place, so the search for the next row starts there rather than
        // rescanning the whole collection for each of up to two thousand rows.
        for (var i = 0; !reordered && i < desired.Count; i++)
        {
            if (i < Chats.Count && ReferenceEquals(Chats[i], desired[i])) continue;
            var index = -1;
            for (var j = i; j < Chats.Count; j++) if (ReferenceEquals(Chats[j], desired[i])) { index = j; break; }
            if (index >= 0) Chats.Move(index, i);
            else Chats.Insert(i, desired[i]);
        }
        while (Chats.Count > desired.Count) Chats.RemoveAt(Chats.Count - 1);
        UpdateFrozen(desired);
        UpdateSummaryStatus();
    }
    private void UpdateSummaryStatus()
    {
        var filtered = HasAccountFilter || Kind != ChatKind.All || HasLabelFilter;
        var summary = $"{Chats.Count} shown · {Inbox.Snapshot.Loaded} loaded" + (HasMore ? " · More available" : "");
        if (filtered) summary += " · Filter applies to loaded chats";
        if (Chats.Count == 0) summary = HasMore ? "No matches in loaded chats. Load more conversations." : "No conversations in this view.";
        Advisory(summary);
    }
    // The service and kind filters; the labels are the view's (InboxViews).
    private bool MatchesFilters(ChatSummary chat)
    {
        bool Match(ChatSummary source) => (!HasAccountFilter || selectedFilters.Any(filter =>
            (filter.AccountId is not { } account || source.AccountId == account) &&
            (filter.Network is not { } network || string.Equals(source.Network, network, StringComparison.OrdinalIgnoreCase)))) && Matches(Kind, source.Preview?.CallKind);
        return MergedConversations.IsMerged(chat.Id) && merges is not null ? merges.Members(chat.Id).Any(Match) : Match(chat);
    }

    // Reported rather than logged: this view model is shared presentation and knows nothing about where a log lives.
    public event EventHandler<string>? Allocated;

    // ---- A row's working swirl ----
    //
    // A row says it is updating only once the update has been running long enough to be worth saying — see
    // ProgressIndicator. Nearly all of this work is a few hundred milliseconds of reading one conversation's summary
    // back after a receipt, and a swirl that appears and disappears inside a second reads as a fault in that row
    // rather than as progress. Which row it was is exactly what it fails to explain, so it is worse than nothing.
    private readonly HashSet<string> rowWorkShown = [];
    // Bumped when rows are forgotten, so a swirl waiting out its delay from before then is not shown.
    private int rowEpoch;
    private void RowWorkChanged(object? sender, string chatId)
    {
        if (Inbox.IsWorking(chatId)) { _ = RevealRowWorkAsync(chatId, rowEpoch); return; }
        if (rowWorkShown.Remove(chatId)) Chats.FirstOrDefault(item => item.Chat.Id == chatId)?.SetLoading(false);
    }
    private async Task RevealRowWorkAsync(string chatId, int epoch)
    {
        if (ProgressDelay > TimeSpan.Zero)
        {
            try { await Task.Delay(ProgressDelay, lifetime.Token); }
            catch (OperationCanceledException) { return; }
        }
        // Still running, still this list, and not already saying so.
        if (epoch != rowEpoch || disposed || !Inbox.IsWorking(chatId) || !rowWorkShown.Add(chatId)) return;
        Chats.FirstOrDefault(item => item.Chat.Id == chatId)?.SetLoading(true);
    }

    /// <summary>
    /// Drops the loaded rows the test matches from the inbox (<see cref="InboxState.ForgetRows"/>), with everything this list remembers about
    /// them. Returns how many rows went.
    /// </summary>
    public int ForgetRows(Func<string, bool> matches)
    {
        rowEpoch++;
        rowWorkShown.RemoveWhere(id => matches(id));
        if (promotion is { } promoted && matches(promoted.Id)) SetPromotion(null);
        if (heldUnreadChatId is { } held && matches(held)) heldUnreadChatId = null;
        if (heldDraftChatId is { } heldDraft && matches(heldDraft)) heldDraftChatId = null;
        foreach (var id in typingTexts.Keys.Where(matches).ToArray()) typingTexts.Remove(id);
        return Inbox.ForgetRows(matches);
    }

    public void Dispose()
    {
        disposed = true; lifetime.Cancel(); lifetime.Dispose();
        Inbox.Published -= Reconcile; Inbox.RowChanged -= RowChanged; Inbox.RowWorkChanged -= RowWorkChanged;
        Inbox.Notice -= Noticed; Inbox.NewMessages -= NewMessagesArrived; Inbox.PropertyChanged -= InboxChanged;
        if (drafts is not null) drafts.Changed -= DraftChanged;
        if (followed is not null) { followed.ActiveChatChanged -= FollowedChanged; followed = null; drafts?.Holding(openHold, null); }
        // The window's list and the inbox it shows end together.
        Inbox.Dispose();
    }

    // ---- The row's second line: "Draft: …" and "typing…" ----
    //
    // Both are set on the row by the reconcile, before a new row is first added, and changed one row at a time between
    // publishes. Neither is ever put on a ChatSummary, so the saved list cache holds no draft text.

    // The conversation open in the Drafts view, kept listed while it is open (as heldUnreadChatId is in Unread), so
    // sending the draft does not pull the row out from under the reader.
    private string? heldDraftChatId;

    // What a row's draft line shows: nothing for a conversation open in any composer, whose text belongs to whoever is
    // writing it; a merged row shows a member's draft, and nothing while any member (or the row itself) is open.
    private string? DraftFor(ChatSummary chat)
    {
        if (drafts is null) return null;
        if (drafts.IsOpen(chat.Id) || chat.MergedIntoChatId is { } parent && drafts.IsOpen(parent)) return null;
        if (chat.MemberChatIds.Count == 0) return drafts.For(chat.Id);
        string? found = null;
        foreach (var member in chat.MemberChatIds)
        {
            if (drafts.IsOpen(member)) return null;
            found ??= drafts.For(member);
        }
        return found ?? drafts.For(chat.Id);
    }

    // Whether the Drafts view lists a conversation: it has a saved draft, open or not.
    private bool HasDraft(ChatSummary chat) =>
        drafts is not null && (drafts.For(chat.Id) is not null || chat.MemberChatIds.Any(member => drafts.For(member) is not null));

    // The interface thread this list was made on, which a draft change made elsewhere comes back to.
    private readonly SynchronizationContext? home = SynchronizationContext.Current;
    // A draft saved, sent, cleared, or a conversation opened or left in a composer. Only the rows it names change, and each
    // only if its line does; the Drafts view is recomputed, since whether a row is listed there can change too.
    private void DraftChanged(object? sender, string chatId)
    {
        if (home is not null && SynchronizationContext.Current != home) { home.Post(_ => DraftChanged(sender, chatId), null); return; }
        if (disposed) return;
        if (Scope == InboxScope.Drafts) { Rebuild(); return; }
        foreach (var item in Chats)
            if (chatId.Length == 0 || item.Chat.Id == chatId || item.Chat.MergedIntoChatId == chatId || item.Chat.MemberChatIds.Contains(chatId))
                item.SetDraft(DraftFor(item.Chat));
    }

    // The main window's open conversation, as a holder in the draft index (see FollowOpenConversation).
    private readonly object openHold = new();
    private ConversationViewModel? followed;

    /// <summary>
    /// Follows the main window's open conversation. It counts as open for the draft line from the moment it is chosen,
    /// not only once a composer holds it: a merged conversation's composer holds nothing until a service is chosen to
    /// send through, which can take the whole history load or never happen. It is also kept listed in the Drafts view
    /// while it stays open (<see cref="HoldDraftChat"/>).
    /// </summary>
    public void FollowOpenConversation(ConversationViewModel history)
    {
        if (followed is not null) followed.ActiveChatChanged -= FollowedChanged;
        followed = history;
        history.ActiveChatChanged += FollowedChanged;
        FollowedChanged(history, history.ActiveChatId);
    }

    private void FollowedChanged(object? sender, string? id)
    {
        // A merged parent passes through no active id while its member is chosen; what it opened is already named.
        HoldOpenConversation(id ?? followed?.CurrentChat?.Id);
        HoldDraftChat(id);
    }

    /// <summary>
    /// The conversation the main window has open, or is about to reopen (a conversation window handing its conversation
    /// back, before the main window has read it), counts as open: its row shows no draft line.
    /// </summary>
    public void HoldOpenConversation(string? chatId) => drafts?.Holding(openHold, chatId);

    /// <summary>
    /// Keeps the conversation just opened listed in the Drafts view while it stays open, as <see cref="HoldUnreadChat"/>
    /// does for Unread. Only a row the view is showing is held.
    /// </summary>
    public void HoldDraftChat(string? activeChatId)
    {
        var hold = Scope == InboxScope.Drafts && activeChatId is not null &&
            (activeChatId == heldDraftChatId || Chats.Any(c => c.Chat.Id == activeChatId)) ? activeChatId : null;
        if (hold == heldDraftChatId) return;
        heldDraftChatId = hold;
        Rebuild();
    }

    // Row id -> what its second line says while someone types there. Kept here rather than only on the row, so a row
    // rebuilt or added while someone types is drawn with it.
    private readonly Dictionary<string, string> typingTexts = new(StringComparer.Ordinal);

    /// <summary>How many rows show typing now.</summary>
    public int TypingRows => typingTexts.Count;

    /// <summary>
    /// Raised with a row's id when its time or preview changed while it shows typing: the message typed has arrived, so
    /// the caller can end the typing line in the same pass (see ListTyping.Activity).
    /// </summary>
    public event EventHandler<string>? RowActivity;

    /// <summary>
    /// Shows or clears the typing line on the list row with this id, only where it changes, and on no other row. A merged
    /// conversation's members are never rows of their own (a service filter lists the merged row when a member matches),
    /// so their typing, mapped to the merged row by ListTyping, shows there only.
    /// </summary>
    public void SetTyping(string rowId, string? text)
    {
        if (string.IsNullOrEmpty(text)) { if (!typingTexts.Remove(rowId)) return; text = null; }
        else if (typingTexts.GetValueOrDefault(rowId) == text) return;
        else typingTexts[rowId] = text;
        foreach (var item in Chats)
            if (item.Chat.Id == rowId) item.SetTyping(text);
    }

    private string? TypingFor(ChatSummary chat) => typingTexts.Count == 0 ? null : typingTexts.GetValueOrDefault(chat.Id);

    // A row's summary replaced. Where it shows typing and its time or preview moved, the typed message is here.
    private void UpdateItem(ChatItemViewModel item, ChatSummary chat)
    {
        if (TypingFor(chat) is null) { item.Update(chat); return; }
        // The line its last message gives, typing and any draft aside.
        var was = RowSummary.Of(item.Chat);
        item.Update(chat);
        if (RowSummary.Of(item.Chat) != was) RowActivity?.Invoke(this, chat.Id);
    }
}
