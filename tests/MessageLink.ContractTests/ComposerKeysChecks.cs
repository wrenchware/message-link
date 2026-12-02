using MessageLink.Presentation.Services;
using static MessageLink.Presentation.Services.ComposerKeyAction;

// What each key in the message box does (ComposerKeys.Route), row by row in its order, with the modifiers and repeats
// of each row. The conversation view only turns WinUI's key states into this input and performs the answer.
internal static class ComposerKeysChecks
{
    // Scheduling reads the whole draft, so it is asked only for a first Ctrl+Shift+Enter with the menu: every other row
    // here would throw if it asked.
    private static readonly Func<bool> Yes = () => true, No = () => false, Unasked = () => throw new Exception("Asked for scheduling outside Ctrl+Shift+Enter.");
    private static readonly ComposerKeyFacts Ready = new(HasMembers: false, Editing: false, HasReply: false, Ready: true, SavingEdit: false,
        CanSchedule: Unasked, SendLaterMenu: true, ClipboardMayHoldPhoto: () => false);
    private const KeyModifiers None = KeyModifiers.None, Ctrl = KeyModifiers.Control, Shift = KeyModifiers.Shift, Alt = KeyModifiers.Alt,
        Win = KeyModifiers.Windows;

    public static void Run()
    {
        ServicePickerRows();
        EscapeRows();
        NotReadyRows();
        SaveEditRows();
        UpRows();
        PasteRows();
        SendLaterRows();
        SendRows();
        Console.WriteLine("PASS Composer keys: each row of the order with its modifiers and repeats, Esc and Alt+Down while not ready, Ctrl+Enter sending, Shift+Enter left to the box");
    }

    // 1. Alt+Down in a merged conversation, not editing: the service picker, once for a held key. Ahead of the
    // not-ready swallow.
    private static void ServicePickerRows()
    {
        var merged = Ready with { HasMembers = true };
        Is(ComposerKey.Down, Alt, false, merged, OpenServicePicker, true);
        Is(ComposerKey.Down, Alt, true, merged, Swallow, true);
        Is(ComposerKey.Down, Alt | Ctrl | Shift, false, merged, OpenServicePicker, true);
        Is(ComposerKey.Down, Alt, false, merged with { Ready = false }, OpenServicePicker, true);
        Is(ComposerKey.Down, Alt, false, merged with { SavingEdit = true }, OpenServicePicker, true);
        Is(ComposerKey.Down, Alt, false, Ready, LeaveToBox, false);
        Is(ComposerKey.Down, Alt, false, merged with { Editing = true }, LeaveToBox, false);
        Is(ComposerKey.Down, None, false, merged, LeaveToBox, false);
        Is(ComposerKey.Down, Ctrl, false, merged, LeaveToBox, false);
    }

    // 2 and 3. Esc cancels an edit first and a reply second, repeat or not, ready or not.
    private static void EscapeRows()
    {
        Is(ComposerKey.Escape, None, false, Ready with { Editing = true, HasReply = true }, CancelEdit, true);
        Is(ComposerKey.Escape, None, true, Ready with { Editing = true }, CancelEdit, true);
        Is(ComposerKey.Escape, Shift | Ctrl, false, Ready with { Editing = true }, CancelEdit, true);
        Is(ComposerKey.Escape, None, false, Ready with { Editing = true, Ready = false, SavingEdit = true }, CancelEdit, true);
        Is(ComposerKey.Escape, None, false, Ready with { HasReply = true }, CancelReply, true);
        Is(ComposerKey.Escape, None, true, Ready with { HasReply = true }, CancelReply, true);
        Is(ComposerKey.Escape, None, false, Ready with { HasReply = true, Ready = false }, CancelReply, true);
        Is(ComposerKey.Escape, None, false, Ready, LeaveToBox, false);
        Is(ComposerKey.Escape, None, false, Ready with { Ready = false }, Swallow, true);
    }

    // 4. Not ready (a draft being restored) or an edit being saved: every other key is swallowed.
    private static void NotReadyRows()
    {
        foreach (var facts in new[] { Ready with { Ready = false }, Ready with { SavingEdit = true, Editing = true } })
        {
            Is(ComposerKey.Enter, None, false, facts, Swallow, true);
            Is(ComposerKey.Enter, Shift, false, facts, Swallow, true);
            Is(ComposerKey.Up, None, false, facts, Swallow, true);
            Is(ComposerKey.Other, None, false, facts, Swallow, true);
            Is(ComposerKey.V, Ctrl, false, facts with { ClipboardMayHoldPhoto = () => true }, Swallow, true);
        }
    }

    // 5. Enter while editing saves, once for a held key, and never sends; Shift+Enter is a new line in the edit.
    private static void SaveEditRows()
    {
        var editing = Ready with { Editing = true, CanSchedule = Yes };
        Is(ComposerKey.Enter, None, false, editing, SaveEdit, true);
        Is(ComposerKey.Enter, None, true, editing, Swallow, true);
        Is(ComposerKey.Enter, Ctrl, false, editing, SaveEdit, true);
        Is(ComposerKey.Enter, Shift, false, editing, LeaveToBox, false);
        // Ctrl+Shift+Enter while editing: the Send later menu's row takes it, and nothing opens (it can't be
        // scheduled).
        Is(ComposerKey.Enter, Ctrl | Shift, false, editing with { CanSchedule = No }, Swallow, true);
    }

    // 6. A plain Up is the Up-to-edit question; any modifier, or a held Up, is the caret's.
    private static void UpRows()
    {
        Is(ComposerKey.Up, None, false, Ready, AskUpToEdit, false);
        Is(ComposerKey.Up, None, false, Ready with { Editing = true, HasReply = true }, AskUpToEdit, false);
        Is(ComposerKey.Up, None, true, Ready, LeaveToBox, false);
        foreach (var modifier in new[] { Ctrl, Shift, Alt, Win })
            Is(ComposerKey.Up, modifier, false, Ready, LeaveToBox, false);
    }

    // 7. Ctrl+V with a photo on the clipboard, not editing: pasted, once for a held key. The clipboard is asked only
    // then.
    private static void PasteRows()
    {
        var asked = 0;
        var photo = Ready with { ClipboardMayHoldPhoto = () => { asked++; return true; } };
        Is(ComposerKey.V, Ctrl, false, photo, PastePhoto, true);
        Is(ComposerKey.V, Ctrl, true, photo, Swallow, true);
        Is(ComposerKey.V, Ctrl | Shift, false, photo, PastePhoto, true);
        Check(asked == 3);
        Is(ComposerKey.V, Ctrl, false, Ready, LeaveToBox, false);
        Is(ComposerKey.V, None, false, photo, LeaveToBox, false);
        Is(ComposerKey.V, Ctrl, false, photo with { Editing = true }, LeaveToBox, false);
        Is(ComposerKey.Enter, None, false, photo, Send, true);
        Is(ComposerKey.Other, Ctrl, false, photo, LeaveToBox, false);
        Check(asked == 3);
    }

    // 8. Ctrl+Shift+Enter with the Send later menu: handled always; the menu opens only for a first press of a message
    // that can be scheduled (its staged photos and files included: the window says).
    private static void SendLaterRows()
    {
        var schedulable = Ready with { CanSchedule = Yes };
        Is(ComposerKey.Enter, Ctrl | Shift, false, schedulable, SendLater, true);
        Is(ComposerKey.Enter, Ctrl | Shift | Alt, false, schedulable, SendLater, true);
        Is(ComposerKey.Enter, Ctrl | Shift, true, schedulable, Swallow, true);
        Is(ComposerKey.Enter, Ctrl | Shift, false, Ready with { CanSchedule = No }, Swallow, true);
        // Without the menu (no scheduled sends here), Ctrl+Shift+Enter is a Shift+Enter: the box's new line.
        Is(ComposerKey.Enter, Ctrl | Shift, false, schedulable with { SendLaterMenu = false }, LeaveToBox, false);
    }

    // 9 and 10. Enter sends, once for a held key, Ctrl+Enter too; Shift+Enter and every other key are the box's.
    private static void SendRows()
    {
        Is(ComposerKey.Enter, None, false, Ready, Send, true);
        Is(ComposerKey.Enter, None, true, Ready, Swallow, true);
        Is(ComposerKey.Enter, Ctrl, false, Ready, Send, true);
        Is(ComposerKey.Enter, Alt, false, Ready with { HasReply = true }, Send, true);
        Is(ComposerKey.Enter, Shift, false, Ready, LeaveToBox, false);
        Is(ComposerKey.Enter, Shift, true, Ready, LeaveToBox, false);
        Is(ComposerKey.Enter, Shift | Alt, false, Ready, LeaveToBox, false);
        Is(ComposerKey.Other, None, false, Ready, LeaveToBox, false);
        Is(ComposerKey.Down, None, false, Ready, LeaveToBox, false);
    }

    private static void Is(ComposerKey key, KeyModifiers modifiers, bool repeat, ComposerKeyFacts facts, ComposerKeyAction action, bool handled,
        [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var route = ComposerKeys.Route(new(key, modifiers, repeat, facts));
        if (route.Action != action || route.Handled != handled)
            throw new Exception($"Composer keys assertion failed at ComposerKeysChecks.cs:{line}: {key} {modifiers} repeat={repeat} gave {route.Action} handled={route.Handled}");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Composer keys assertion failed at ComposerKeysChecks.cs:{line}"); }
}
