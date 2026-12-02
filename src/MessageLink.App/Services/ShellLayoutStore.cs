using System.Text;
using System.Text.Json;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

// The main window's size is in physical pixels. Null is a size never saved (a first run, or a file
// only the conversation windows have written so far): the window then opens at its first-run size for
// the display's scale (MainWindow.RestoreLayout) rather than at a fixed number of physical pixels.
internal sealed record ShellLayout(int Version = 1, bool NavigationVisible = true, double ThreadWidth = 340, bool ShowSidebarLabels = true, string ChatColor = "Teal", int? WindowWidth = null, int? WindowHeight = null, bool Maximized = false,
    IReadOnlyList<ConversationWindowLayout>? ConversationWindows = null, bool ThreadListCollapsed = false);

// A conversation window's id names its conversation, and a Google Voice text's holds the contact's number (t.<number>), so
// the file holds each one sealed with the app's protector, as "sealed:" and base64, while the places stay readable. A file
// that holds them plain is read as it is, and the next save seals them. An id that cannot be unsealed
// (another Windows user's file, a damaged one) is dropped, and that window is simply not reopened. With no protector set,
// no conversation window is written at all rather than one in the clear.
internal static class ShellLayoutStore
{
    private static string FilePath => MessageLink.App.Services.AppPaths.Combine("shell-layout-v1.json");
    // The main window and the conversation windows each save their own part of one file. What the file last held is kept here, so a
    // save by one keeps the other's part, and the saves go one at a time so neither writes over the other's newer file.
    private static readonly SemaphoreSlim Writing = new(1, 1);
    private static ShellLayout? known;
    private static readonly object Gate = new();
    private const string SealedPrefix = "sealed:";
    // Each id's sealed form, kept for the ids in the file, so a save seals only an id it has not sealed before: as a rule none
    // by the time a session ends, which saves too.
    private static readonly Dictionary<string, string> Sealed = new(StringComparer.Ordinal);

    // Program.Main sets the app's protector before anything reads or writes the file; the harness sets its own.
    internal static IStateProtector? Protector { get; set; }

    // Read before the window is first shown: a small file, and reading it afterwards would show the window at the default
    // size and then resize it in front of the user.
    public static ShellLayout Load()
    {
        var value = Read();
        lock (Gate) known = value;
        return value;
    }

    private static ShellLayout Read()
    {
        try { return Valid(Unsealed(JsonSerializer.Deserialize<ShellLayout>(File.ReadAllText(FilePath)))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private static ShellLayout Valid(ShellLayout? value) => value is { Version: 1 } && double.IsFinite(value.ThreadWidth)
        ? value with { ThreadWidth = Math.Clamp(value.ThreadWidth, 240, 640),
            ConversationWindows = value.ConversationWindows is null ? null : ConversationWindowList.Valid(value.ConversationWindows) } : new();
    // The conversation windows open when the last run ended, to reopen; empty when there were none.
    public static IReadOnlyList<ConversationWindowLayout> LoadConversationWindows()
    {
        lock (Gate) if (known is { } value) return value.ConversationWindows ?? [];
        return Load().ConversationWindows ?? [];
    }

    // The main window's layout. It does not carry the conversation windows' part, so the ones last
    // saved are kept.
    public static Task SaveAsync(ShellLayout value)
    {
        lock (Gate)
        {
            value = value with { ConversationWindows = value.ConversationWindows ?? known?.ConversationWindows };
            known = value;
        }
        return WriteAsync();
    }

    // The conversation windows to reopen next time (ConversationWindowList.Saved), in the order they were opened.
    public static Task SaveConversationWindowsAsync(IReadOnlyList<ConversationWindowLayout> windows)
    {
        // Read first if nothing has, so the main window's part is not lost.
        ReadOnce();
        lock (Gate) known = (known ?? new()) with { ConversationWindows = [.. windows] };
        return WriteAsync();
    }

    // Outside the lock: reading may unseal, which waits on another thread.
    private static void ReadOnce()
    {
        lock (Gate) if (known is not null) return;
        var value = Read();
        lock (Gate) known ??= value;
    }

    // The ids as the app knows them. The wait is for a few small unseals, and only when windows were saved; they run off the
    // calling thread so a UI thread's context is never waited on (SavedServerStore.Read).
    private static ShellLayout? Unsealed(ShellLayout? value) =>
        value?.ConversationWindows is { Count: > 0 } windows ? value with { ConversationWindows = Task.Run(() => UnsealAsync(windows)).GetAwaiter().GetResult() } : value;

    private static async Task<IReadOnlyList<ConversationWindowLayout>> UnsealAsync(IReadOnlyList<ConversationWindowLayout> windows)
    {
        var protector = Protector;
        var opened = new List<ConversationWindowLayout>(windows.Count);
        var seals = new List<(string Id, string Sealed)>();
        var unreadable = 0;
        foreach (var window in windows)
        {
            // No more than Valid keeps, so a damaged file cannot hold the launch up with hundreds.
            if (opened.Count >= ConversationWindowList.Limit) break;
            if (window?.ChatId is not { } saved) continue;
            // Plain: a file from before ids were sealed. Sealed here, at launch, rather than by the next save: that save may be
            // the one made as Windows ends the session, where waiting on the protector's asynchronous call can hold a sign-out
            // for ten seconds, as an asynchronous write there does (Write).
            if (!saved.StartsWith(SealedPrefix, StringComparison.Ordinal))
            {
                opened.Add(window);
                if (protector is not null)
                    try { seals.Add((saved, SealedPrefix + Convert.ToBase64String(await protector.ProtectAsync(Encoding.UTF8.GetBytes(saved)).ConfigureAwait(false)))); }
                    catch (Exception) { /* left for the next save to seal */ }
                continue;
            }
            try
            {
                if (protector is null) throw new InvalidOperationException("No protector.");
                var id = Encoding.UTF8.GetString(await protector.UnprotectAsync(Convert.FromBase64String(saved[SealedPrefix.Length..])).ConfigureAwait(false));
                opened.Add(window with { ChatId = id });
                seals.Add((id, saved));
            }
            catch (Exception) { unreadable++; }
        }
        lock (Sealed) foreach (var (id, saved) in seals) Sealed[id] = saved;
        if (unreadable > 0) AppLog.Write($"shell layout windows unreadable={unreadable}");
        return opened;
    }

    // The windows as written. An id is sealed once and its sealed form reused; one that cannot be sealed is left out.
    private static async ValueTask<IReadOnlyList<ConversationWindowLayout>?> SealAsync(IReadOnlyList<ConversationWindowLayout>? windows)
    {
        if (windows is null) return null;
        var protector = Protector;
        var written = new List<ConversationWindowLayout>(windows.Count);
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        var unsealed = 0;
        foreach (var window in windows)
        {
            string? saved;
            lock (Sealed) Sealed.TryGetValue(window.ChatId, out saved);
            if (saved is null && protector is not null)
            {
                // Started on the thread pool: this save may be the one made on the UI thread inside WM_ENDSESSION, for a window
                // opened just before, and a WinRT call started there resumes there (WriteAsync).
                var plain = Encoding.UTF8.GetBytes(window.ChatId);
                try { saved = SealedPrefix + Convert.ToBase64String(await Task.Run(() => protector.ProtectAsync(plain)).ConfigureAwait(false)); }
                catch (Exception) { }
            }
            if (saved is null) { unsealed++; continue; }
            kept[window.ChatId] = saved;
            written.Add(window with { ChatId = saved });
        }
        lock (Sealed)
        {
            Sealed.Clear();
            foreach (var pair in kept) Sealed[pair.Key] = pair.Value;
        }
        if (unsealed > 0) AppLog.Write($"shell layout windows unsealed={unsealed}");
        return written;
    }

    // Whatever is newest when its turn comes: two saves queued close together both write the latest value.
    //
    // The file is written synchronously: it is a few hundred bytes, and session end writes it from inside WM_ENDSESSION,
    // which another process sent. An asynchronous write there leaves COM re-posting a call to this thread millions of times
    // until that message returns (0x403 to OleMainThreadWndClass), starving WM_QUIT: a sign-out hangs for 10 s and an
    // installer close takes 5 s (Probe-SessionEnd). Any window move just before a sign-out could do the same.
    // Sealing comes first, and awaits only for an id not sealed before, on the thread pool; the write then runs there too.
    private static async Task WriteAsync()
    {
        await Writing.WaitAsync();
        try
        {
            ShellLayout value;
            lock (Gate) value = known ?? new();
            value = value with { ConversationWindows = await SealAsync(value.ConversationWindows).ConfigureAwait(false) };
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, FilePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine("Could not save shell layout preferences."); }
        finally { Writing.Release(); }
    }
}
