using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.System;
using Windows.UI.Core;

namespace MessageLink.App;

// Ctrl+Tab and Ctrl+Shift+Tab: the recent conversations, the way Alt+Tab goes through windows. A quick tap goes straight
// back to the previous conversation; holding Ctrl shows the list, each further Tab moves along it, and letting go of Ctrl
// opens the one highlighted. The conversations passed over are only listed: nothing is opened, read or marked read until
// the one chosen is opened, through OpenChatByIdAsync like any other. Alt+Shift+Up and Down, and Ctrl+` (the chat
// console, ConsoleShortcut), are read here too (see InitializeShortcuts for why they are not accelerators).
public sealed partial class MainWindow
{
    // Newest first, in memory only: never saved and never logged.
    internal RecentConversations Recent { get; } = new();

    // Released within this long of the first Tab, the list is never shown.
    private static readonly TimeSpan QuickSwitch = TimeSpan.FromMilliseconds(150);
    private const double SwitcherMargin = 24;
    private sealed class SwitcherSession
    {
        public required IReadOnlyList<string> Ids;
        public int Index;
        public int Moved;
        public bool Shown;
        public int Built;
    }
    private SwitcherSession? switcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? switcherDelay;
    private Popup? switcherPopup;
    private RecentSwitcherView? switcherView;

    private void InitializeRecentSwitcher()
    {
        void ActiveChanged(object? sender, string? id)
        {
            if (id is not null) Recent.Visit(Merges.DisplayId(id));
        }
        History.ActiveChatChanged += ActiveChanged;
        Root.PreviewKeyDown += SwitcherPreviewKeyDown;
        var keyUp = new KeyEventHandler(SwitcherKeyUp);
        Root.AddHandler(UIElement.KeyUpEvent, keyUp, true);
        switcherDelay = DispatcherQueue.CreateTimer();
        switcherDelay.Interval = QuickSwitch;
        switcherDelay.IsRepeating = false;
        switcherDelay.Tick += (_, _) => SwitcherDelayElapsed();
        // Coming back to this window from a conversation window: what is open here is being looked at again.
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) { EndSwitcher(chose: false); return; }
            if (switcher is null && History.ActiveChatId is { } open) Recent.Visit(Merges.DisplayId(open));
        };
        Closed += (_, _) =>
        {
            History.ActiveChatChanged -= ActiveChanged;
            Root.PreviewKeyDown -= SwitcherPreviewKeyDown;
            Root.RemoveHandler(UIElement.KeyUpEvent, keyUp);
            // Shut rather than faded: this runs before the window's own Closed handler sets `closed`.
            if (switcherPopup is not null) switcherPopup.IsOpen = false;
            EndSwitcher(chose: false);
            switcherDelay.Stop();
        };
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void SwitcherPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var control = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);
        var alt = IsDown(VirtualKey.Menu);
        if (switcher is not null)
        {
            if (e.Key == VirtualKey.Tab && control) { e.Handled = true; StepSwitcher(shift ? -1 : 1); return; }
            if (e.Key == VirtualKey.Escape) { e.Handled = true; EndSwitcher(chose: false); return; }
            // Shift turns the direction and Ctrl is what is being held; any other key ends the switch without choosing.
            if (e.Key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift) return;
            EndSwitcher(chose: false);
            return;
        }
        if (e.Key == VirtualKey.Tab && control && !alt)
        {
            if (!CanRunCommand()) return;
            e.Handled = true;
            StartSwitcher(shift ? -1 : 1);
            return;
        }
        if (e.Key is VirtualKey.Up or VirtualKey.Down && alt && shift && !control)
        {
            if (!CanRunCommand()) return;
            e.Handled = true;
            MoveUnreadSelection(e.Key == VirtualKey.Down ? 1 : -1);
            return;
        }
        if (ConsoleShortcut.Matches((int)e.Key, e.KeyStatus.ScanCode, control, alt))
        {
            if (!CanRunCommand()) return;
            e.Handled = true;
            _ = OpenChatConsole("shortcut");
        }
    }

    private void SwitcherKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (switcher is not null && e.Key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl) CommitSwitcher();
    }

    private void StartSwitcher(int direction)
    {
        var ids = Recent.Available(id => Chats.Chats.Any(row => row.Chat.Id == id));
        // Index 0 is the conversation open here, so one Tab goes to the one before it. With none open here (it is in its
        // own window, or nothing is open), there is no current row and the first Tab lands on the newest.
        var current = History.ActiveChatId is { } open ? Merges.DisplayId(open) : null;
        var hasCurrent = ids.Count > 0 && ids[0] == current;
        if (ids.Count < (hasCurrent ? 2 : 1)) return;
        var index = hasCurrent ? RecentConversations.Step(ids.Count, 0, direction) : direction > 0 ? 0 : ids.Count - 1;
        // A card still fading from the last switch goes at once, before its rows are rebuilt for this one.
        if (switcherPopup is { IsOpen: true } fading) { fading.IsOpen = false; switcherShows++; }
        switcher = new SwitcherSession { Ids = ids, Index = index, Moved = 1 };
        // The rows are made ready now, before they can be seen, so a new row's avatar has the quick-switch time to come
        // from the picture cache and the list is drawn once, finished, rather than with initials that turn into faces.
        // A row kept from an earlier use is reused as it is, so its avatar does not ask for its picture again
        // (RecentSwitcherView); only a conversation new to the switcher gets a row, once.
        PrepareSwitcher(switcher);
        switcherDelay!.Stop(); switcherDelay.Start();
    }

    private void StepSwitcher(int direction)
    {
        if (switcher is not { } session) return;
        session.Index = RecentConversations.Step(session.Ids.Count, session.Index, direction);
        session.Moved++;
        switcherView?.Highlight(session.Index);
    }

    // Still held past the quick-switch time: show the list. Already let go (a key-up this window never saw, because it
    // arrived as focus moved): that was a quick switch.
    private void SwitcherDelayElapsed()
    {
        if (switcher is not { } session || session.Shown || closed) return;
        if (!IsDown(VirtualKey.Control)) { CommitSwitcher(); return; }
        ShowSwitcher(session);
    }

    private void PrepareSwitcher(SwitcherSession session)
    {
        if (switcherView is null)
        {
            switcherView = new RecentSwitcherView();
            switcherView.RowInvoked += (_, index) =>
            {
                if (switcher is not { } active || index >= active.Ids.Count) return;
                if (index != active.Index) { active.Index = index; active.Moved++; }
                CommitSwitcher();
            };
        }
        // Every id is a listed row: Available was asked exactly that.
        var entries = session.Ids.Select(id => Chats.Chats.First(row => row.Chat.Id == id))
            .Select(row => new RecentSwitcherEntry(row.Chat, row.Network, row.ShowNetworkBadge)).ToArray();
        switcherView.RequestedTheme = Root.ActualTheme;
        // A margin of the window either side, so the card never meets its edges.
        switcherView.SetEntries(entries, session.Index, Root.ActualWidth - 2 * SwitcherMargin);
        session.Built = switcherView.LastBuilt;
    }

    private void ShowSwitcher(SwitcherSession session)
    {
        if (Root.XamlRoot is null || switcherView is null) return;
        switcherPopup ??= new Popup { IsLightDismissEnabled = false, ShouldConstrainToRootBounds = true };
        switcherPopup.XamlRoot = Root.XamlRoot;
        switcherPopup.Child = switcherView;
        switcherPopup.HorizontalOffset = Math.Max(0, (Root.ActualWidth - switcherView.PanelWidth) / 2);
        switcherPopup.VerticalOffset = Math.Max(0, (Root.ActualHeight - switcherView.PanelHeight) / 2);
        switcherPopup.IsOpen = true;
        switcherView.IsHitTestVisible = true;
        switcherShows++;
        // Fades in and grows a little, as the app's other overlays do; Tab and the release of Ctrl act on it at once.
        Motion.Appear(switcherView, .96f, new System.Numerics.Vector2((float)switcherView.PanelWidth / 2, (float)switcherView.PanelHeight / 2));
        session.Shown = true;
    }
    private int switcherShows;

    private void CommitSwitcher()
    {
        if (switcher is not { } session) return;
        var id = session.Index >= 0 && session.Index < session.Ids.Count ? session.Ids[session.Index] : null;
        var current = History.ActiveChatId is { } open ? Merges.DisplayId(open) : null;
        // Back on the conversation already open here is no switch at all.
        var chose = id is not null && id != current;
        EndSwitcher(chose);
        if (chose) _ = OpenChatByIdAsync(id!, "mru");
    }

    private void EndSwitcher(bool chose)
    {
        if (switcher is not { } session) return;
        switcher = null;
        switcherDelay?.Stop();
        // The card fades out over what it chose, which opens at once; one shown again meanwhile stays open.
        if (switcherPopup is { IsOpen: true } popup && switcherView is not null)
        {
            var shows = switcherShows;
            switcherView.IsHitTestVisible = false;
            Motion.FadeOut(switcherView, Motion.HideMilliseconds, () => { if (!closed && shows == switcherShows) popup.IsOpen = false; });
        }
        AppLog.Write($"shortcut switcher recent={session.Ids.Count} shown={session.Shown} moved={session.Moved} chose={chose} built={session.Built}");
    }
}
