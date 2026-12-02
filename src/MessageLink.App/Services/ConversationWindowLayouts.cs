namespace MessageLink.App.Services;

// A conversation in its own window, as it is saved for the next run: which conversation (a merged one by its merged
// id), and where its window was, in physical pixels. X, Y, Width and Height are its restored bounds, the ones it goes
// back to from maximized or minimized; the two flags say which of those it was in.
internal sealed record ConversationWindowLayout(string ChatId, int X, int Y, int Width, int Height, bool Maximized = false, bool Minimized = false);

// A monitor's work area (the screen less the taskbar), in physical pixels.
internal readonly record struct ScreenArea(int X, int Y, int Width, int Height)
{
    public long Overlap(ScreenArea other)
    {
        var width = Math.Min(X + Width, other.X + other.Width) - Math.Max(X, other.X);
        var height = Math.Min(Y + Height, other.Y + other.Height) - Math.Max(Y, other.Y);
        return width > 0 && height > 0 ? (long)width * height : 0;
    }
    public bool Contains(ScreenArea inner) =>
        inner.X >= X && inner.Y >= Y && inner.X + inner.Width <= X + Width && inner.Y + inner.Height <= Y + Height;
}

// Where a reopened window goes when the monitors are not what they were. It stays on the monitor it overlaps most and
// is moved wholly into that monitor's work area, shrunk to it if it is larger. A window that overlaps no monitor now
// (the one it was on has gone) goes to the middle of the primary one, each such window a step further down and right,
// so two of them do not land exactly on top of each other.
internal static class ConversationWindowPlacement
{
    public const int MinimumWidth = 320, MinimumHeight = 360, CascadeStep = 32;

    public static ScreenArea Place(ConversationWindowLayout saved, IReadOnlyList<ScreenArea> workAreas, ScreenArea primary, int cascade = 0)
    {
        var wanted = new ScreenArea(saved.X, saved.Y, Math.Max(1, saved.Width), Math.Max(1, saved.Height));
        var area = workAreas.Where(candidate => candidate.Width > 0 && candidate.Height > 0)
            .Select(candidate => (Area: candidate, Overlap: candidate.Overlap(wanted)))
            .Where(pair => pair.Overlap > 0).OrderByDescending(pair => pair.Overlap).Select(pair => (ScreenArea?)pair.Area).FirstOrDefault();
        var target = area ?? primary;
        var width = Math.Clamp(wanted.Width, Math.Min(MinimumWidth, target.Width), Math.Max(1, target.Width));
        var height = Math.Clamp(wanted.Height, Math.Min(MinimumHeight, target.Height), Math.Max(1, target.Height));
        int x, y;
        if (area is not null) { x = wanted.X; y = wanted.Y; }
        else
        {
            x = target.X + (target.Width - width) / 2 + cascade * CascadeStep;
            y = target.Y + (target.Height - height) / 2 + cascade * CascadeStep;
        }
        x = Math.Clamp(x, target.X, target.X + target.Width - width);
        y = Math.Clamp(y, target.Y, target.Y + target.Height - height);
        return new ScreenArea(x, y, width, height);
    }
}

// Which conversation windows are open, in the order they were opened, as the saved list the next run reopens. It also
// holds the ones the last run saved that are still to be reopened, so a run that ends before it got to them (a
// Start with Windows launch never opened from the tray) saves them again rather than losing them.
//
// Quitting closes every window on its way out, and a Windows restart or the installer may close them as the process
// ends; none of those is the user closing a window. So the list is frozen when the quit begins, and closes after that
// leave it as it was. A window the user closed before quitting was taken off the list when it closed.
internal sealed class ConversationWindowList
{
    // More than anyone keeps open; a damaged file cannot open hundreds of windows.
    public const int Limit = 16;
    private enum State { Pending, Restoring, Open }
    private sealed class Entry(ConversationWindowLayout layout, State state)
    {
        public ConversationWindowLayout Layout = layout;
        public State State = state;
    }
    private readonly List<Entry> entries = [];
    private IReadOnlyList<ConversationWindowLayout>? frozen;
    private bool finished, loaded;

    // Counts for the one log line: reopened, not reopened (gone, a duplicate, could not open), and opened in the main
    // window by the user before their window came back.
    public int Restored { get; private set; }
    public int Skipped { get; private set; }
    public int OpenedInMain { get; private set; }

    // What the last run saved. Called once; entries without a conversation or a size, and repeats, are left out.
    public void Load(IEnumerable<ConversationWindowLayout>? saved)
    {
        if (loaded) return;
        loaded = true;
        foreach (var layout in Valid(saved, int.MaxValue))
        {
            if (entries.Count >= Limit) { Skipped++; continue; }
            entries.Add(new(layout, State.Pending));
        }
        finished = entries.Count == 0 && Skipped == 0;
    }

    // Also what the store keeps: nothing unreadable reaches the next run.
    public static IReadOnlyList<ConversationWindowLayout> Valid(IEnumerable<ConversationWindowLayout?>? saved, int limit = Limit)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = new List<ConversationWindowLayout>();
        foreach (var layout in saved ?? [])
            if (layout is { Width: > 0, Height: > 0 } && !string.IsNullOrWhiteSpace(layout.ChatId) && valid.Count < limit && seen.Add(layout.ChatId))
                valid.Add(layout);
        return valid;
    }

    public bool HasPending => entries.Any(entry => entry.State == State.Pending);
    public bool IsPending(string chatId) => entries.Any(entry => entry.State == State.Pending && entry.Layout.ChatId == chatId);
    public bool IsFrozen => frozen is not null;

    // What to write now.
    public IReadOnlyList<ConversationWindowLayout> Saved => frozen ?? [.. entries.Select(entry => entry.Layout)];

    // The saved windows whose conversation can be opened now, taken off the pending list (they stay on the saved one).
    // resolve: the id the conversation is listed under now (a member merged since shows as its merged conversation), or
    // null when it is not listed. isOpen: whether that id already has a window. final: every service has loaded, so a
    // conversation still not listed has gone or its service has, and it is dropped.
    public IReadOnlyList<ConversationWindowLayout> TakeReady(Func<string, string?> resolve, Func<string, bool> isOpen, bool final)
    {
        var ready = new List<ConversationWindowLayout>();
        foreach (var entry in entries.Where(entry => entry.State == State.Pending).ToArray())
        {
            var id = resolve(entry.Layout.ChatId);
            if (id is null)
            {
                if (final) { entries.Remove(entry); Skipped++; }
                continue;
            }
            if (isOpen(id) || entries.Any(other => other != entry && other.Layout.ChatId == id))
            {
                entries.Remove(entry); Skipped++;
                continue;
            }
            if (id != entry.Layout.ChatId) entry.Layout = entry.Layout with { ChatId = id };
            entry.State = State.Restoring;
            ready.Add(entry.Layout);
        }
        return ready;
    }

    // A window opened, by the user or by a restore. Returns whether the saved list changed.
    public bool Opened(ConversationWindowLayout layout)
    {
        if (frozen is not null) return false;
        var entry = entries.FirstOrDefault(entry => entry.Layout.ChatId == layout.ChatId);
        if (entry is null) { entries.Add(new(layout, State.Open)); return true; }
        if (entry.State == State.Restoring) Restored++;
        entry.State = State.Open;
        entry.Layout = layout;
        return true;
    }

    // An open window moved, was resized, maximized or minimized.
    public bool Changed(ConversationWindowLayout layout)
    {
        if (frozen is not null) return false;
        var entry = entries.FirstOrDefault(entry => entry.Layout.ChatId == layout.ChatId && entry.State == State.Open);
        if (entry is null || entry.Layout == layout) return false;
        entry.Layout = layout;
        return true;
    }

    // A window closed. While frozen that is the quit closing it, and it stays on the list.
    public bool Closed(string chatId)
    {
        if (frozen is not null) return false;
        return entries.RemoveAll(entry => entry.Layout.ChatId == chatId && entry.State == State.Open) > 0;
    }

    // A restore that could not open its window (the conversation busy, its draft not released).
    public bool Failed(string chatId)
    {
        if (entries.RemoveAll(entry => entry.Layout.ChatId == chatId && entry.State == State.Restoring) == 0) return false;
        Skipped++;
        return frozen is null;
    }

    // The user opened a conversation still waiting for its window in the main window instead: it is read there now, and
    // bringing its window back afterwards would take it out from under them.
    public bool OpenedElsewhere(string chatId)
    {
        if (entries.RemoveAll(entry => entry.Layout.ChatId == chatId && entry.State == State.Pending) == 0) return false;
        OpenedInMain++;
        return frozen is null;
    }

    public void Freeze() => frozen ??= Saved;
    // The quit did not happen after all (a window refused to close, another application refused the session end).
    // What is open now is what is saved from here on.
    public void Thaw() => frozen = null;

    // True once, when nothing is left to reopen: the moment for the log line.
    public bool Finish()
    {
        if (finished || entries.Any(entry => entry.State is State.Pending or State.Restoring)) return false;
        finished = true;
        return true;
    }

    public string Summary => $"restored={Restored} skipped={Skipped} opened_in_main={OpenedInMain}";
}

// Whether a conversation window may count as being read. Only a window that has focus marks its messages read, and a
// window reopened by itself at launch also has to have been turned to by the user first. Windows can hand it focus
// that nobody asked for: hiding or closing the main window activates the next window down, which can be this one. So
// until the user clicks in it, types or scrolls in it, restores it from the taskbar after it came back minimized, or
// asks Message Link to show it (the list's Show button, a notification, Ctrl+Tab), its focus is not reading. Alt+Tab or a
// taskbar click to a window already on screen looks to the window like the focus Windows hands it, so reading there
// waits for the first click, key or scroll. A window opened by the user is turned to from the start.
internal enum WindowActivationKind { Deactivated, Code, Pointer }

internal sealed class ConversationWindowAttention(bool restored)
{
    private bool active;
    public bool Engaged { get; private set; } = !restored;
    public bool Reading => active && Engaged;

    public bool Activated(WindowActivationKind kind)
    {
        active = kind != WindowActivationKind.Deactivated;
        // A click into the window is the user choosing it.
        if (kind == WindowActivationKind.Pointer) Engaged = true;
        return Reading;
    }

    // Input in the window, or Message Link bringing it forward because the user asked for it.
    public bool Engage()
    {
        Engaged = true;
        return Reading;
    }
}

// A reopened window is placed below the window the user is looking at, so it does not cover it. Windows can answer that placement with success and leave
// the order as it was: the history probe saw it do so on every full run (placed=True each time, never once below, and no z-order change
// on the reopened window at all), and a user would see the reopened window in front. The order is therefore read back after each placement, and when it did not
// take and the window it should be under is the one in front, that window is raised over it instead, without activating anything. Being the foreground window, it
// is normally above every other ordinary window already, so in practice only the reopened window moves beneath it (a non-activating window another program showed
// over it would go beneath too). Never otherwise, and never once the user has turned to the reopened window: raising a window the user is not looking at would
// put it over whatever they are.
internal static class ConversationWindowOrder
{
    /// <summary>Whether to raise the window the reopened one should be under: it is not under it after the placement (whatever the placement answered), and that window is in front.</summary>
    public static bool RaiseAnchor(bool below, bool anchorInFront) => !below && anchorInFront;
}
