using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.System;
using Windows.UI.Core;

namespace MessageLink.App;

// The message box's keys: what each does is ComposerKeys.Route's, and Up to edit's guards and re-check are UpToEdit's
// (Presentation). This view turns WinUI's key states into their input and carries the answer out.
public sealed partial class ConversationView : IUpToEditScreen
{
    private UpToEdit upToEdit = null!;

    private void InitializeUpToEdit() => upToEdit = new(History, Composer, Actions, () => Transfers.HasPhoto, this, AppLog.Write);

    private async void Composer_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        App.Ports.NoteComposerActivity(History.SendChatId);
        // While Send's change-of-service card shows, Esc goes back to the text, which stays as it was (Enter confirms, as Send).
        if (RouteAskOpen && e.Key == VirtualKey.Escape) { e.Handled = true; CancelRouteAsk("escape"); return; }
        // Typing is most of what arrives here, and no row decides an ordinary key by its modifiers, so they are read only for
        // the keys the routing decides about.
        var key = KeyOf(e.Key);
        var route = ComposerKeys.Route(new(key, key == ComposerKey.Other ? KeyModifiers.None : HeldModifiers(), e.KeyStatus.WasKeyDown, new(
            HasMembers: History.HasMembers, Editing: Composer.IsEditing, HasReply: Composer.HasReply, Ready: Composer.IsReady,
            SavingEdit: Composer.IsSavingEdit, CanSchedule: () => CanScheduleHere,
            SendLaterMenu: sendLaterMenu is not null, ClipboardMayHoldPhoto: ClipboardMayHoldPhoto)));
        if (route.Action == ComposerKeyAction.AskUpToEdit)
        {
            if (upToEdit.Choose() is not { } edit) return;
            e.Handled = true;
            await EditNewestAsync(edit);
            return;
        }
        e.Handled = route.Handled;
        switch (route.Action)
        {
            case ComposerKeyAction.OpenServicePicker: ServicePicker.OpenChoices(); break;
            case ComposerKeyAction.CancelEdit: CancelComposerEdit("escape"); break;
            case ComposerKeyAction.CancelReply: Composer.CancelReplyCommand.Execute(null); break;
            case ComposerKeyAction.SaveEdit: await SaveComposerEditAsync(); break;
            case ComposerKeyAction.PastePhoto: await PasteClipboardPhotoAsync(); break;
            case ComposerKeyAction.SendLater: ShowSendLaterMenu(); break;
            case ComposerKeyAction.Send: await SendComposerAsync(); break;
        }
    }

    private static ComposerKey KeyOf(VirtualKey key) => key switch
    {
        VirtualKey.Enter => ComposerKey.Enter,
        VirtualKey.Escape => ComposerKey.Escape,
        VirtualKey.Up => ComposerKey.Up,
        VirtualKey.Down => ComposerKey.Down,
        VirtualKey.V => ComposerKey.V,
        _ => ComposerKey.Other,
    };

    private static KeyModifiers HeldModifiers()
    {
        static bool Down(VirtualKey key) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
        return (Down(VirtualKey.Control) ? KeyModifiers.Control : 0) | (Down(VirtualKey.Shift) ? KeyModifiers.Shift : 0) |
            (Down(VirtualKey.Menu) ? KeyModifiers.Alt : 0) | (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows) ? KeyModifiers.Windows : 0);
    }

    // The composer edit itself, with its own last guards, is the view's: focus and the caret are WinUI's.
    private async Task EditNewestAsync(ChatMessage message)
    {
        if (await upToEdit.BeginAsync(message) is { } start) BeginComposerEdit(start.Message, start.Epoch, start.MaxEditLength, "up");
    }

    string IUpToEditScreen.Text => ComposeBox.Text;
    bool IUpToEditScreen.DialogOpen => dialogOpen;
    bool IUpToEditScreen.Active => IsWindowActiveForEdit;
    bool IUpToEditScreen.Closed => closed;
    bool IUpToEditScreen.InstagramHolds(ChatMessage message) => App.Ports.InstagramLifecycle.AnswersFromMemory(message.ChatId, message.Id);

#if DEBUG
    // The synthetic probe's window is never the active conversation window (so nothing in it marks anything read); it
    // stands in for one here.
    internal bool ProbeTreatAsActive { get; set; }
    private bool IsWindowActiveForEdit => windowActive || ProbeTreatAsActive;
    // What a plain Up in the ready composer runs, for a probe whose window is not in front to take a real key press.
    internal async Task<bool> ProbeUpAsync()
    {
        if (!Composer.IsReady || HeldModifiers() != KeyModifiers.None || upToEdit.Choose() is not { } edit) return false;
        await EditNewestAsync(edit);
        return true;
    }
#else
    private bool IsWindowActiveForEdit => windowActive;
#endif
}
