using MessageLink.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using MessageLink.Presentation.Services;
using MessageLink.App.Services;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private readonly CancellationTokenSource typingLifetime = new();
    private readonly Dictionary<string, IReadOnlyList<TypingParticipant>> chatTyping = [];
    private readonly OutgoingTypingThrottle outgoingTyping = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? typingExpiry;
    private string? editingChat;
    private int editRevision;
    private bool transmittingTyping;
    private bool replaceEmoticonOnEdit, replacingEmoticon;
    private void InitializeDirectTyping()
    {
        History.SendChatChanged += TypingChatChanged;
        ComposeBox.PreviewKeyDown += TypingKeyDown;
        ComposeBox.Paste += (_, _) =>
        {
            App.Ports.NoteComposerActivity(History.SendChatId);
            ArmTypingEdit();
        };
        ComposeBox.TextChanged += TypingTextChanged;
        OnClose(() => { typingLifetime.Cancel(); History.SendChatChanged -= TypingChatChanged; });
        _ = ObserveDirectTypingAsync();
    }
    private void TypingChatChanged(object? sender, string? chatId) => RenderDirectTyping();
    private void TypingKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || e.Key is VirtualKey.Enter or VirtualKey.Escape or VirtualKey.Tab) return;
        var ctrl = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        if (ctrl && e.Key is not (VirtualKey.V or VirtualKey.X or VirtualKey.Z or VirtualKey.Y or VirtualKey.Back or VirtualKey.Delete)) return;
        replaceEmoticonOnEdit = !ctrl;
        ArmTypingEdit();
    }
    private void ArmTypingEdit()
    {
        editingChat = History.SendChatId;
        var revision = ++editRevision;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (editRevision == revision) editingChat = null; });
    }
    private async void TypingTextChanged(object sender, TextChangedEventArgs e)
    {
        var measured = MessageLink.Presentation.Services.UiActivity.Start();
        var chat = editingChat;
        editingChat = null;
        App.Ports.NoteComposerActivity(chat);
        if (replaceEmoticonOnEdit && !replacingEmoticon && ComposeBox.SelectionLength == 0 &&
            EmoticonReplacement.TryAtCaret(ComposeBox.Text, ComposeBox.SelectionStart, out var replacement, out var caret))
        {
            replacingEmoticon = true;
            ComposeBox.Text = replacement;
            ComposeBox.SelectionStart = caret;
            replacingEmoticon = false;
        }
        replaceEmoticonOnEdit = false;
        if (chat is null || chat != History.SendChatId || typingLifetime.IsCancellationRequested || transmittingTyping ||
            ComposeBox.FocusState == FocusState.Unfocused || !Composer.IsLive || Composer.IsChecking || Composer.IsEditing || string.IsNullOrWhiteSpace(ComposeBox.Text))
        { MessageLink.Presentation.Services.UiActivity.Typing(measured); return; }
        var service = App.Ports.Typing;
        if (!service.CanSend || !outgoingTyping.TryAcquire(chat, DateTimeOffset.UtcNow))
        { MessageLink.Presentation.Services.UiActivity.Typing(measured); return; }
        MessageLink.Presentation.Services.UiActivity.Typing(measured);
        transmittingTyping = true;
        try { await service.SetTypingAsync(chat, true, typingLifetime.Token); }
        catch (Exception) { /* Ephemeral best effort; never retry or disturb the text draft. */ }
        finally { transmittingTyping = false; }
    }
    // Drawn again when the first of them runs out, whether or not anything says so: a connection to the server lost
    // meanwhile brings neither the stop nor the update for the expiry, so drawing only on an update would leave the dots
    // until something unrelated redrew them. Each drawing sets the time for the next one still showing.
    private void ScheduleTypingExpiry(TypingParticipant[] showing)
    {
        typingExpiry?.Stop();
        if (showing.Length == 0) return;
        // OwnTimer detaches its Tick on close: an attached one keeps a closed view alive.
        typingExpiry ??= OwnTimer((_, _) => RenderDirectTyping(), TimeSpan.FromSeconds(1));
        var due = showing.Min(p => p.ExpiresAt) - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(50);
        typingExpiry.Interval = TimeSpan.FromMilliseconds(Math.Clamp(due.TotalMilliseconds, 50, 60_000));
        typingExpiry.Start();
    }
    private async Task ObserveDirectTypingAsync()
    {
        try
        {
            await foreach (var update in App.Ports.Typing.WatchAsync(typingLifetime.Token))
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (typingLifetime.IsCancellationRequested) return;
                    if (update.Participants.Count == 0) chatTyping.Remove(update.ChatId);
                    else chatTyping[update.ChatId] = update.Participants;
                    RenderDirectTyping();
                });
        }
        catch (OperationCanceledException) { }
        catch (Exception) { DispatcherQueue.TryEnqueue(() => { chatTyping.Clear(); RenderDirectTyping(); }); }
    }
    private void RenderDirectTyping()
    {
        if (closed) return;
        TypingParticipant[] typing = chatTyping.Where(pair => History.ContainsChat(pair.Key))
            .SelectMany(pair => pair.Value).Where(p => p.ExpiresAt > DateTimeOffset.UtcNow).ToArray();
        ScheduleTypingExpiry(typing);
        // One-to-one chats show the conversation's avatar; groups show each typing participant.
        var chat = History.CurrentChat;
        DirectTypingIndicator.SetPeople(typing.Select(p => chat is { Type: not "group" }
            ? new Views.TypingPerson(p.DisplayName, History.AvatarChatId, History.AvatarOverrideId, chat.AvatarUrl, chat.AvatarColor)
            : new Views.TypingPerson(p.DisplayName, null, chat is null ? null : AvatarOverrideIdentity.ForParticipant(chat, p.UserId),
                chat?.Participants.FirstOrDefault(person => person.Id == p.UserId)?.AvatarUrl, null)).ToArray());
        // The dots alone, Hermes too: the tool it is using stays in mlink, and "Hermes is working…" is on hover.
        var text = HermesThreads.TypingText(typing, HermesThreads.Is(chat));
        DirectTypingIndicator.SetStatus(null);
        // Animated dots on screen; the names stay available to screen readers and the tooltip.
        var changed = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(DirectTypingIndicator) != text;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DirectTypingIndicator, text);
        ToolTipService.SetToolTip(DirectTypingIndicator, text.Length == 0 ? null : text);
        DirectTypingIndicator.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (changed && Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(DirectTypingIndicator) is { } peer)
            peer.RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }
}
