using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Timed mute: the chat menu's Mute for an hour, eight hours, a week or until turned off, and the timer that shows a
// conversation unmuted again the moment its mute ends. Local to this PC like any mute: nothing is sent to a service.
// The notification's Mute, the palette's and Ctrl+Shift+M stay mutes until turned off.
public sealed partial class MainWindow
{
    private DispatcherQueueTimer? muteExpiry;
    // Long waits are taken in steps, so a PC that slept through a mute's end shows it unmuted soon after it wakes.
    private static readonly TimeSpan MuteExpiryStep = TimeSpan.FromMinutes(10);

    partial void InitializeLocalPreferences()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += (_, _) => ExpireMutes();
        muteExpiry = timer;
        // Every rebuild that finds a new nearest end moves the timer to it.
        Chats.Inbox.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Chats.Inbox.NextMuteExpiry)) ArmMuteExpiry(); };
        Chats.Inbox.MergedMutesLapsed += (_, ids) => _ = SettleLapsedGroupMutesAsync(ids);
        // The reader lifts an Instagram archive on whatever thread read the conversation; the log takes any thread. Its
        // only lines are about Instagram conversations, so they go to Instagram's log.
        Action<string> log = Services.Instagram.InstagramLog.Write;
        LocalPreferenceChatReader.Diagnostic += log;
        Closed += (_, _) => { LocalPreferenceChatReader.Diagnostic -= log; timer.Stop(); };
        ArmMuteExpiry();
    }

    private void ArmMuteExpiry()
    {
        if (muteExpiry is not { } timer) return;
        timer.Stop();
        if (closed || Chats.Inbox.NextMuteExpiry is not { } next) return;
        // A moment past its end, so the tick finds it ended rather than a millisecond short.
        var wait = next - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(250);
        timer.Interval = wait < TimeSpan.Zero ? TimeSpan.Zero : wait > MuteExpiryStep ? MuteExpiryStep : wait;
        timer.Start();
    }

    private void ExpireMutes()
    {
        if (closed) return;
        var expired = new List<string>();
        var count = Chats.Inbox.ExpireMutes(DateTimeOffset.UtcNow, expired);
        if (count > 0) Services.AppLog.Write($"chat mute expired count={count}");
        if (expired.Count > 0) _ = ClearLapsedMutesAsync(expired);
        ArmMuteExpiry();
    }

    // The files of mutes that have ended, off the interface thread. Each is read again first, so a conversation muted
    // again in the meantime keeps its new mute. A file left behind is harmless: an ended mute reads as none.
    private async Task ClearLapsedMutesAsync(IReadOnlyList<string> chatIds)
    {
        try
        {
            if (await NotificationIdentity.ProfileAsync(accessTokens) is not { } profile) return;
            var preferences = App.Ports.LocalChatPreferences;
            await Task.Run(async () =>
            {
                foreach (var id in chatIds)
                {
                    var saved = await preferences.GetAsync(profile, id);
                    if (saved is { Muted: true, MutedUntil: { } until } && until <= DateTimeOffset.UtcNow)
                        await preferences.SetMutedAsync(profile, id, false, null);
                }
            });
        }
        catch (Exception ex) { Services.AppLog.Write($"chat mute expired clear failed error={ex.GetType().Name}"); }
    }

    // Merged conversations whose timed mute has ended while their saved group still says muted. The list already shows them
    // unmuted, but the chat console, its typing line and repeat reminders read the group's Muted, so the group is written
    // settled: MergedConversations.SetAsync clears an ended mute, and a group muted again since keeps its new mute. This
    // covers the moment itself and, at the first rebuild after a start, a mute that ended while the app was closed.
    // Interface thread only; a group that could not be written is tried again after a step, not at every rebuild.
    private readonly HashSet<string> settlingGroupMutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> groupMuteRetryAfter = new(StringComparer.Ordinal);
    private async Task SettleLapsedGroupMutesAsync(IReadOnlyList<string> ids)
    {
        // After the rebuild that found them, never inside it: settling raises Merges.Changed, which rebuilds the list.
        await Task.Yield();
        int settled = 0, failed = 0;
        foreach (var id in ids)
        {
            if (closed) return;
            if (groupMuteRetryAfter.TryGetValue(id, out var retry) && DateTimeOffset.UtcNow < retry) continue;
            if (!settlingGroupMutes.Add(id)) continue;
            try
            {
                await Merges.SetAsync(id, group => group);
                groupMuteRetryAfter.Remove(id);
                settled++;
            }
            catch (Exception ex)
            {
                groupMuteRetryAfter[id] = DateTimeOffset.UtcNow + MuteExpiryStep;
                if (failed++ == 0) Services.AppLog.Write($"chat mute expired merged settle failed error={ex.GetType().Name}");
            }
            finally { settlingGroupMutes.Remove(id); }
        }
        if (settled > 0) Services.AppLog.Write($"chat mute expired merged count={settled}");
    }

    // Mute offers how long; muted, the item is the way to turn it off, saying when a timed mute would end by itself (ConversationPreferences).
    private MenuFlyoutItemBase MuteItem(ChatSummary chat, PreferenceOffer offer)
    {
        if (!offer.TurnsOn)
        {
            var unmute = new MenuFlyoutItem { Text = offer.Label, Icon = new FontIcon { Glyph = MuteGlyph }, IsEnabled = !ChatBusy };
            unmute.Click += async (_, _) => await PreferenceShownAsync(preferences => preferences.MuteAsync(chat, false, null));
            return unmute;
        }
        var mute = new MenuFlyoutSubItem { Text = offer.Label, Icon = new FontIcon { Glyph = MuteGlyph }, IsEnabled = !ChatBusy };
        foreach (var (text, length, word) in ConversationPreferences.MuteChoices)
        {
            var choice = new MenuFlyoutItem { Text = text };
            // The end is counted from the click, not from when the menu opened.
            choice.Click += async (_, _) => await PreferenceShownAsync(preferences => preferences.MuteAsync(chat, true, length is { } span ? DateTimeOffset.UtcNow + span : null, word));
            mute.Items.Add(choice);
        }
        return mute;
    }
}
