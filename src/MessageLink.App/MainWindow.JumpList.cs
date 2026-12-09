using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// The taskbar jump list (TaskbarJumpList): pinned conversations, three suggested ones, and New chat, Search and Quit
// Message Link. Suggestions come from what you send and open here (ConversationActivityLog, ConversationSuggestions), kept
// encrypted in PrivateState and never with a message's words; the pictures come from JumpListIcons while "Photos in the
// taskbar menu" is on. Drawn a second after the pins change, a few seconds after you send or open something, and every
// quarter of an hour, since what suits the time of day moves on.
public sealed partial class MainWindow
{
    private const string ActivityCategory = "activity";
    private const string ActivityId = "jump-list";
    private static readonly TimeSpan ActivitySettle = TimeSpan.FromSeconds(5);
    private readonly ConversationActivityLog activity = new();
    private readonly HashSet<string> recordedSends = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? jumpListTimer, activitySave;
    private bool jumpListBusy, jumpListAgain, jumpListPhotos;
    private string? activityProfile;

    private void InitializeJumpList()
    {
        // Only a copy on the default data folder keeps one: a development copy's, a probe's or the welcome's sample's row
        // would start a plain copy there (TaskbarJumpList.Part).
        switch (TaskbarJumpList.Part)
        {
            case JumpListPart.None: return;
            case JumpListPart.Withdrawn:
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    var withdrawn = TaskbarJumpList.Withdraw();
                    // Its pictures went with it: none is shown from here.
                    var removed = withdrawn ? App.Ports.JumpListIcons?.Keep([]) ?? 0 : 0;
                    AppLog.Write($"jump list withdrawn outcome={(withdrawn ? "removed" : "refused")} pictures={removed}");
                });
                return;
        }
        jumpListTimer = DispatcherQueue.CreateTimer();
        jumpListTimer.IsRepeating = false;
        jumpListTimer.Tick += (_, _) => _ = RefreshJumpListAsync();
        var quarter = DispatcherQueue.CreateTimer();
        quarter.Interval = TimeSpan.FromMinutes(15);
        quarter.IsRepeating = true;
        quarter.Tick += (_, _) => ScheduleJumpList(TimeSpan.Zero);
        activitySave = DispatcherQueue.CreateTimer();
        activitySave.Interval = TimeSpan.FromSeconds(30);
        activitySave.IsRepeating = false;
        activitySave.Tick += (_, _) => _ = SaveActivityAsync();
        jumpListPhotos = AppPreferences.JumpListPhotos;

        void PinnedChanged(object? sender, EventArgs args) => ScheduleJumpList(TimeSpan.FromSeconds(1));
        void Opened(object? sender, string? id) { if (id is not null) Record(Merges.DisplayId(id), ConversationActivityKind.Opened, DateTimeOffset.Now); }
        void Sent(object? sender, string localId)
        {
            // Every send, whatever started it (composer, reply, photos, console, Send to), the first time the outbox has it.
            if (outbox.Find(localId) is not { } item || !recordedSends.Add(localId)) return;
            if (recordedSends.Count > 1000) recordedSends.Clear();
            DispatcherQueue.TryEnqueue(() => Record(item.ChatId, ConversationActivityKind.Sent, item.CreatedAt));
        }
        void PreferencesChanged()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (AppPreferences.JumpListPhotos == jumpListPhotos) return;
                jumpListPhotos = AppPreferences.JumpListPhotos;
                ScheduleJumpList(TimeSpan.FromSeconds(1));
            });
        }
        void IconsCleared() => DispatcherQueue.TryEnqueue(() => ScheduleJumpList(TimeSpan.FromSeconds(1)));
        Chats.Inbox.PinnedChatsChanged += PinnedChanged;
        History.ActiveChatChanged += Opened;
        outbox.ItemChanged += Sent;
        AppPreferences.Changed += PreferencesChanged;
        var icons = App.Ports.JumpListIcons;
        if (icons is not null) icons.Cleared += IconsCleared;
        Closed += (_, _) =>
        {
            Chats.Inbox.PinnedChatsChanged -= PinnedChanged;
            History.ActiveChatChanged -= Opened;
            outbox.ItemChanged -= Sent;
            AppPreferences.Changed -= PreferencesChanged;
            if (icons is not null) icons.Cleared -= IconsCleared;
            jumpListTimer.Stop(); quarter.Stop();
            if (activitySave.IsRunning) { activitySave.Stop(); _ = SaveActivityAsync(); }
        };
        quarter.Start();
        // The tasks at once; suggestions once the saved record is read and the list has had time to load.
        ScheduleJumpList(TimeSpan.FromSeconds(1));
        _ = LoadActivityAsync();
    }

    private void ScheduleJumpList(TimeSpan delay)
    {
        if (jumpListTimer is null || closed) return;
        jumpListTimer.Stop();
        jumpListTimer.Interval = delay < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay;
        jumpListTimer.Start();
    }

    private void Record(string chatId, ConversationActivityKind kind, DateTimeOffset at)
    {
        if (closed || !activity.Add(new ActivityEvent(chatId, at, kind))) return;
        ScheduleJumpList(ActivitySettle);
        activitySave?.Start();
    }

    private async Task LoadActivityAsync()
    {
        var state = App.Ports.State;
        try
        {
            activityProfile = await state.ProfileAsync();
            if (activityProfile is not null && await state.ReadAsync<ActivityEvent[]>(activityProfile, ActivityCategory, ActivityId) is { } saved)
                activity.Load(saved, DateTimeOffset.Now);
            AppLog.Write($"jump list activity loaded events={activity.Events.Count} kept={(activityProfile is not null)}");
        }
        catch (Exception e) { AppLog.Write($"jump list activity load failed error={e.GetType().Name}"); }
        ScheduleJumpList(TimeSpan.FromSeconds(20));
    }

    private async Task SaveActivityAsync()
    {
        if (activityProfile is null) return;
        try { await App.Ports.State.WriteAsync(activityProfile, ActivityCategory, ActivityId, activity.Snapshot(DateTimeOffset.Now).ToArray()); }
        catch (Exception e) { AppLog.Write($"jump list activity save failed error={e.GetType().Name}"); }
    }

    private async Task RefreshJumpListAsync()
    {
        if (closed) return;
        if (jumpListBusy) { jumpListAgain = true; return; }
        jumpListBusy = true;
        try
        {
            var now = DateTimeOffset.Now;
            // The pinned chats the list can show (TaskbarJumpList shows up to nine, by name), so no picture is written for
            // one it leaves out.
            var pinned = Chats.Inbox.PinnedChats.OrderBy(chat => chat.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(chat => chat.Id, StringComparer.Ordinal).Take(ConversationSuggestions.MaxPinned).ToArray();
            var exclude = Chats.Inbox.PinnedChats.Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            var suggested = ConversationSuggestions.Rank(activity.Events, Chats.Inbox.InboxChats, Merges.DisplayId, exclude, now);
            var icons = App.Ports.JumpListIcons;
            var drawing = AppPreferences.JumpListPhotos ? icons : null;
            async Task<List<TaskbarJumpList.Entry>> Entries(IEnumerable<ChatSummary> chats)
            {
                var entries = new List<TaskbarJumpList.Entry>();
                foreach (var chat in chats)
                    entries.Add(new(chat.Id, chat.Title, drawing is null ? null : await Task.Run(() => drawing.PrepareAsync(chat))));
                return entries;
            }
            var pinnedEntries = await Entries(pinned);
            var suggestedEntries = await Entries(suggested);
            if (closed) return;
            var shown = TaskbarJumpList.Update(pinnedEntries, suggestedEntries);
            if (shown is not null) icons?.Keep(shown);
        }
        catch (Exception e) { AppLog.Write($"jump list refresh failed error={e.GetType().Name}"); }
        finally
        {
            jumpListBusy = false;
            if (jumpListAgain) { jumpListAgain = false; ScheduleJumpList(TimeSpan.FromSeconds(1)); }
        }
    }
}
