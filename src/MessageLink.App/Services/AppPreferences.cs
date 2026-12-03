using System.Text.Json;

namespace MessageLink.App.Services;

// Small non-sensitive app preferences in app-preferences.json at the data root.
internal static class AppPreferences
{
    // Null is a preference never set here: its default applies, and a restore may fill it from a backup. It also tells
    // an older preferences file from an explicit off choice.
    private sealed record Values(bool? KeepRunningInTray = null, bool? ReceiptsAsText = null, bool? ShowServiceBadges = null,
        bool? LoadLinkPreviews = null, bool? RecordDiagnostics = null, bool? MeasureFrames = null,
        Dictionary<string, string>? BubbleColours = null, bool? MergedServiceColours = null, bool? MinimizeToTray = null,
        string? ShowShortcut = null, int? UndoSendSeconds = null, string[]? PrivateReading = null,
        bool? TrayHintShown = null, bool? StartupOffered = null, bool? TourShown = null, string? DarkBackground = null, bool? JumpListPhotos = null,
        string? TextingAccount = null, bool? WelcomeDone = null, string? AppTheme = null, bool? AnywhereRowHidden = null, bool? SetupShown = null,
        bool? FreezePinned = null);
    private static string FilePath => MessageLink.App.Services.AppPaths.Combine("app-preferences.json");
    // The harness replaces the read. Declared before the first Load, which static initializers run in this order.
    internal static Func<string, string> ReadText = File.ReadAllText;
    private static Values current = Load();
    public static event Action? Changed;

    // The logs are shared with the offline harness and cannot read preferences themselves, so the saved choice is
    // pushed to them once as the app starts.
    public static void Apply() => Diagnostics.Recording = RecordDiagnostics;

    // Closing the window hides it; Message Link keeps running in the notification area.
    public static bool KeepRunningInTray
    {
        get => current.KeepRunningInTray ?? true;
        set { if (value == KeepRunningInTray) return; current = current with { KeepRunningInTray = value }; Save(); }
    }

    // Minimizing hides the window in the notification area instead of leaving it on the taskbar. Off by default: the
    // taskbar is where some people minimize to on purpose.
    public static bool MinimizeToTray
    {
        get => current.MinimizeToTray ?? false;
        set { if (value == MinimizeToTray) return; current = current with { MinimizeToTray = value }; Save(); }
    }

    // The shortcut that shows Message Link from any app: "ctrl_alt_m", "win_alt_m", "ctrl_alt_shift_m" or "off"
    // (GlobalHotkey.Parse). Null is never chosen, which is the default (GlobalHotkey.Effective); "off" is kept apart so
    // it stays off, through a restore too.
    public static string? ShowShortcut
    {
        get => current.ShowShortcut;
        set { if (value == ShowShortcut) return; current = current with { ShowShortcut = value }; Save(); }
    }

    // The one-time notes for someone new to Message Link (MainWindow.FirstRun, FirstUse): the notification the first time
    // closing the window leaves it in the tray, and what follows the first new sign-in (the setup pages, which offer to start
    // with Windows). Null until a launch decides them. Written without raising Changed: nothing follows them, and every open
    // message bubble redraws on Changed.
    public static bool TrayHintDue => current.TrayHintShown == false;
    public static bool StartupOfferDue => current.StartupOffered == false;
    // The setup pages after the first sign-in (MainWindow.Setup, FirstUse.SetupAtLaunch), which make the offer: decided at every
    // launch until they are shown.
    public static bool SetupDue => current.SetupShown == false;
    // The first-run tour (MainWindow.Tour): due on a new install, decided at its first launch like the tray note.
    public static bool TourDue => current.TourShown == false;
    // The welcome (MainWindow.Welcome, FirstUse.WelcomeShows): over once an account connected or a server was joined.
    public static bool WelcomeDone => current.WelcomeDone == true;
    // Connections' "Reach your server from anywhere" row, hidden by its Hide button for someone who never means to set up Tailscale. The
    // Server screen keeps its Tailscale card either way. Written without raising Changed: only that row follows it.
    public static bool AnywhereRowHidden => current.AnywhereRowHidden == true;

    public static void HideAnywhereRow()
    {
        if (current.AnywhereRowHidden == true) return;
        current = current with { AnywhereRowHidden = true };
        Write();
    }

    public static void MarkWelcomeDone()
    {
        if (current.WelcomeDone == true) return;
        current = current with { WelcomeDone = true };
        Write();
    }

    public static void MarkTourShown()
    {
        if (current.TourShown == true) return;
        current = current with { TourShown = true };
        Write();
    }

    public static void MarkTrayHintShown()
    {
        if (current.TrayHintShown == true) return;
        current = current with { TrayHintShown = true };
        Write();
    }

    public static void MarkStartupOffered()
    {
        if (current.StartupOffered == true) return;
        current = current with { StartupOffered = true };
        Write();
    }

    // The setup pages ask whether to start with Windows, so the offer is made with them.
    public static void MarkSetupShown()
    {
        if (current.SetupShown == true && current.StartupOffered == true) return;
        current = current with { SetupShown = true, StartupOffered = true };
        Write();
    }

    // At launch, before any sign-in this run (FirstUse.AtLaunch). Looks for saved accounts only while a note is undecided
    // or the offer still to come. Returns what it found: settled | saved_accounts | no_accounts.
    public static string SettleFirstUse(Func<bool> anySavedAccount)
    {
        if (!FirstUse.NeedsAccountCheck(current.TrayHintShown, current.StartupOffered, current.SetupShown) && current.TourShown is not null &&
            current.WelcomeDone == true) return "settled";
        var saved = anySavedAccount();
        var (tray, offered) = FirstUse.AtLaunch(current.TrayHintShown, current.StartupOffered, saved);
        // From the offer as this launch found it, before AtLaunch settles it.
        var setup = FirstUse.SetupAtLaunch(current.SetupShown, current.StartupOffered, saved);
        var tour = FirstUse.TourAtLaunch(current.TourShown, saved);
        var welcome = FirstUse.WelcomeDoneAtLaunch(current.WelcomeDone, saved);
        if (tray != current.TrayHintShown || offered != current.StartupOffered || setup != current.SetupShown || tour != current.TourShown ||
            welcome != current.WelcomeDone)
        {
            current = current with { TrayHintShown = tray, StartupOffered = offered, SetupShown = setup, TourShown = tour, WelcomeDone = welcome };
            Write();
        }
        return saved ? "saved_accounts" : "no_accounts";
    }

    // Settings → Appearance → Theme: "light", "dark" or, until chosen, "system" (Windows' own choice, followed live). WinUI takes an app's theme only as it
    // starts (App's constructor), and setting it window by window leaves dialogs and menus behind, so a change applies at the next start.
    public static string AppTheme
    {
        get => current.AppTheme is "light" or "dark" ? current.AppTheme : "system";
        set
        {
            if (value is not ("light" or "dark" or "system") || value == AppTheme) return;
            current = current with { AppTheme = value };
            Save();
        }
    }

    // Settings → Appearance → Background: the dark theme's surfaces, by id (DarkBackgrounds, applied by ThemeSurfaces).
    // Dark until chosen; an id this build does not have reads as the default.
    public static string DarkBackground
    {
        get => MessageLink.Presentation.Services.DarkBackgrounds.Find(current.DarkBackground).Id;
        set
        {
            if (!MessageLink.Presentation.Services.DarkBackgrounds.Exists(value) || value == DarkBackground) return;
            current = current with { DarkBackground = value };
            Save();
        }
    }

    // Settings → Startup and tray: contact photos beside conversations in the taskbar jump list (JumpListIcons, which says
    // why they are readable files while shown). On until chosen; off draws the app's icon and removes every one.
    public static bool JumpListPhotos
    {
        get => current.JumpListPhotos ?? true;
        set { if (value == JumpListPhotos) return; current = current with { JumpListPhotos = value }; Save(); }
    }

    // Settings → Messaging → New texts, and the same choice in New chat: the account id a phone number found on any
    // service is offered on (TextingServices.Default). Null until chosen, which means Google Messages when connected.
    public static string? TextingAccount
    {
        get => current.TextingAccount;
        set { if (value == TextingAccount) return; current = current with { TextingAccount = value }; Save(); }
    }

    // Delivery status as words ("Delivered", "Read") instead of icons, as the phone shows them. On until chosen.
    public static bool ReceiptsAsText
    {
        get => current.ReceiptsAsText ?? true;
        set { if (value == ReceiptsAsText) return; current = current with { ReceiptsAsText = value }; Save(); }
    }

    // Undo send: how many seconds a message waits on this PC before it goes (Outbox.Hold), 0, 5 or 10. Off until chosen.
    public static int UndoSendSeconds
    {
        get => current.UndoSendSeconds is 5 or 10 ? current.UndoSendSeconds.Value : 0;
        set
        {
            var seconds = value is 5 or 10 ? value : 0;
            if (seconds == UndoSendSeconds && current.UndoSendSeconds is not null) return;
            current = current with { UndoSendSeconds = seconds }; Save();
        }
    }

    // The services whose conversations are read without telling them (Settings → Private reading). None until chosen.
    // A word this build does not know is dropped rather than guessed at.
    public static IReadOnlyList<MessageLink.Presentation.Services.ReadService> PrivateReading
    {
        get => [.. (current.PrivateReading ?? []).Select(MessageLink.Presentation.Services.PrivateReading.Parse)
            .OfType<MessageLink.Presentation.Services.ReadService>().Distinct()];
        set
        {
            var words = value.Distinct().Order().Select(MessageLink.Presentation.Services.PrivateReading.Word).ToArray();
            if (current.PrivateReading is { } saved && saved.SequenceEqual(words, StringComparer.Ordinal)) return;
            current = current with { PrivateReading = words };
            Save();
        }
    }

    // Small provider marks on conversation avatars distinguish Google Messages from Messenger.
    public static bool ShowServiceBadges
    {
        get => current.ShowServiceBadges ?? true;
        set { if (value == ShowServiceBadges) return; current = current with { ShowServiceBadges = value }; Save(); }
    }

    // Pinned conversations held at the top of the inbox while the rest of the list scrolls. Off by default.
    public static bool FreezePinned
    {
        get => current.FreezePinned ?? false;
        set { if (value == FreezePinned) return; current = current with { FreezePinned = value }; Save(); }
    }

    // Website metadata can contact a site named in a message. Keep the familiar rich cards by default, with an
    // explicit privacy switch for people who prefer links to remain plain.
    public static bool LoadLinkPreviews
    {
        get => current.LoadLinkPreviews ?? true;
        set { if (value == LoadLinkPreviews) return; current = current with { LoadLinkPreviews = value }; Save(); }
    }

    // Every diagnostic this app keeps about itself: the five sanitized logs and the 25 ms timer that samples the
    // interface thread. On by default, because a log nobody turned on explains nothing later. It is a switch rather
    // than a build option so that "is the instrument causing this?" can be answered in one sitting instead of argued.
    public static bool RecordDiagnostics
    {
        get => current.RecordDiagnostics ?? true;
        set
        {
            if (value == RecordDiagnostics) return;
            current = current with { RecordDiagnostics = value };
            Diagnostics.Recording = value;
            Save();
        }
    }

    // Times each keystroke to the frame that carries it, which is the thing a person actually feels and the one thing
    // the stall log cannot see. Off by default: watching frames asks the compositor to keep producing them, so it can
    // change the very frame pacing it measures. That side effect is itself informative — if turning this on makes
    // typing smooth, the fault is in when frames are scheduled, not in what the thread is doing.
    public static bool MeasureFrames
    {
        get => current.MeasureFrames ?? false;
        set { if (value == MeasureFrames) return; current = current with { MeasureFrames = value }; Save(); }
    }

    // Each service's outgoing bubble colour: a swatch id or a custom #RRGGBB, keyed by family. A family that is absent
    // uses its default, so a better default later reaches everyone who never chose.
    public static string? BubbleColour(MessageLink.Presentation.Services.BubbleFamily family) =>
        current.BubbleColours?.GetValueOrDefault(family.ToString());

    public static void SetBubbleColour(MessageLink.Presentation.Services.BubbleFamily family, string? choice, bool adjusted = false)
    {
        var saved = MessageLink.Presentation.Services.BubbleColours.Normalize(family, choice);
        if (saved == BubbleColour(family)) return;
        var colours = current.BubbleColours is { } existing ? new Dictionary<string, string>(existing) : new Dictionary<string, string>();
        if (saved is null) colours.Remove(family.ToString()); else colours[family.ToString()] = saved;
        current = current with { BubbleColours = colours.Count == 0 ? null : colours };
        NoteBubbleColours(saved is null ? "default" : saved.StartsWith('#') ? "custom" : "swatch", adjusted);
        Save();
    }

    public static void ResetBubbleColours()
    {
        if (current.BubbleColours is null && current.MergedServiceColours is null) return;
        current = current with { BubbleColours = null, MergedServiceColours = null };
        NoteBubbleColours("reset", false);
        Save();
    }

    // A linked conversation shows each message in its own service's colour, or every outgoing message in one neutral one.
    public static bool MergedServiceColours
    {
        get => current.MergedServiceColours ?? true;
        set
        {
            if (value == MergedServiceColours) return;
            current = current with { MergedServiceColours = value };
            NoteBubbleColours("linked", false);
            Save();
        }
    }

    // Counts and flags only: which kind of change, and how many families now differ from their default.
    private static void NoteBubbleColours(string change, bool adjusted)
    {
        var choices = current.BubbleColours?.Values ?? (IEnumerable<string>)[];
        var custom = choices.Count(choice => choice.StartsWith('#'));
        AppLog.Write($"bubble colours change={change} swatch={choices.Count() - custom} custom={custom} adjusted={adjusted} " +
            $"linked-service-colours={MergedServiceColours}");
    }

    // The file as written, for a backup: a preference missing from it, or null, is one this PC never set.
    internal static System.Text.Json.Nodes.JsonObject? ReadForBackup()
    {
        try { return File.Exists(FilePath) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(FilePath)) as System.Text.Json.Nodes.JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // A restore takes only preferences this PC has never set, and leaves every one it has.
    internal static (int Added, int Skipped) RestoreMissing(System.Text.Json.Nodes.JsonObject saved)
    {
        // Only preferences this build has; one from a newer build would be counted and then dropped on save.
        var known = JsonSerializer.SerializeToNode(current)!.AsObject().Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var offered = new System.Text.Json.Nodes.JsonObject(saved.Where(pair => known.Contains(pair.Key))
            .Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
        // A damaged file reads as nothing, so the backup would fill choices it must not touch: the fail-closed values in
        // effect (Unreadable) count as this PC's own.
        var (merged, added, skipped) = Backup.LocalStateBackup.MergeMissing(damaged ? JsonSerializer.SerializeToNode(current)!.AsObject() : ReadForBackup(), offered);
        if (added == 0) return (0, skipped);
        current = merged.Deserialize<Values>() is { } restored
            ? restored with { BubbleColours = MessageLink.Presentation.Services.BubbleColours.Clean(restored.BubbleColours) }
            : current;
        Apply();
        Save();
        return (added, skipped);
    }

    // Set while the file on disk exists but could not be read or parsed, until a change the user makes rewrites it. The
    // file is then the only record of what they chose, so nothing but that change may replace it (Write).
    private static bool damaged;

    // Raised when a change the user made could not be written, so the window can say so (MainWindow.PreferenceNotice).
    // It may come from any thread.
    public static event Action? SaveFailed;

    // The harness reads a damaged or healthy file again as a launch would.
    internal static void Reload() { announced = false; current = Load(); Apply(); }

    private static Values Load()
    {
        damaged = false;
        try
        {
            // Read, not looked for: File.Exists is false for a file whose existence cannot be determined (the folder denied, a filesystem
            // error) as much as for one that is not there, and that would load the defaults, the least private choices, for a file that is there.
            // Only an absence the read itself confirms is "no file"; every other failure is retried and then Unreadable.
            string text;
            try { text = ReadFile(); }
            catch (FileNotFoundException) { return new(); }
            // The data folder itself is not there (a first run): nothing was ever chosen. Any other path failure is not that.
            catch (DirectoryNotFoundException) when (!Directory.Exists(Path.GetDirectoryName(FilePath))) { return new(); }
            var values = JsonSerializer.Deserialize<Values>(text) ?? throw new JsonException("The file holds no preferences.");
            // JSON accepts a null colour without complaint; only what a choice could have saved is kept.
            return values with { BubbleColours = MessageLink.Presentation.Services.BubbleColours.Clean(values.BubbleColours) };
        }
        catch (Exception e) { return Unreadable(e); }
    }

    // A transient lock (a backup or a scanner reading the file as Message Link starts) is not damage, and neither is a file
    // that is momentarily denied while another program replaces it (UnauthorizedAccessException): a second of trying
    // costs only a launch that would otherwise treat a healthy file as lost.
    private static string ReadFile()
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return ReadText(FilePath); }
            // A missing file or folder is an answer, not a lock: waiting a second for it would only slow every first run.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && e is not (FileNotFoundException or DirectoryNotFoundException) && attempt < 10) { Thread.Sleep(100); }
        }
    }

    // What a file that exists but cannot be read means. The privacy choices fall to their most private answer rather
    // than to the defaults, because the defaults are the least private ones and the person's own choice is unknown: every
    // service reads privately (a restored conversation would otherwise send read receipts), link previews do not contact
    // the sites in messages, and the jump list keeps contact photos off disk. Everything else keeps its default.
    // Diagnostics recording keeps its default as well: the logs hold only counts and one-way tags, and they are what
    // records this very failure. Nothing is written back until the user changes a setting.
    // A file that exists belongs to an install that has run before, so the setup pages (and the Start with Windows offer) count as made: a PC
    // whose accounts are all a server's has no session saved here to say so, and the pages would otherwise open over the fail-closed values.
    private static Values Unreadable(Exception failure)
    {
        damaged = true;
        AppLog.Write($"preferences unreadable error={failure.GetType().Name} private-reading=all link-previews=off jump-list-photos=off");
        return baseline = new Values(PrivateReading: [.. MessageLink.Presentation.Services.PrivateReading.All.Select(MessageLink.Presentation.Services.PrivateReading.Word)],
            LoadLinkPreviews: false, JumpListPhotos: false, StartupOffered: true, SetupShown: true);
    }

    // What Unreadable stood in for the file, to tell the user's changes since from it.
    private static Values? baseline;
    private static bool announced;

    // Settings the window says could not be read, once per run: true the first time it is asked while the file is damaged.
    internal static bool TakeUnreadableNotice()
    {
        if (!damaged || announced) return false;
        return announced = true;
    }

    // Written by Message Link itself rather than chosen by the user: the file's own value stands over these.
    private static readonly string[] RecordedByItself = [nameof(Values.TrayHintShown), nameof(Values.StartupOffered), nameof(Values.TourShown),
        nameof(Values.WelcomeDone), nameof(Values.SetupShown)];

    // The first change after a damaged read looks at the file once more. If it now parses, the damage was passing (a
    // program holding it as it was replaced): the user's changes since the load go onto what the file holds, and none of
    // their other choices are lost. Only a file that is still unreadable is replaced by the fail-closed set.
    private static bool TryRecover()
    {
        try
        {
            if (baseline is null || !File.Exists(FilePath)) return false;
            var text = ReadFile();
            _ = JsonSerializer.Deserialize<Values>(text) ?? throw new JsonException("The file holds no preferences.");
            var merged = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
            var changed = JsonSerializer.SerializeToNode(current)!.AsObject();
            var was = JsonSerializer.SerializeToNode(baseline)!.AsObject();
            foreach (var (key, value) in changed)
                if (!RecordedByItself.Contains(key) && !System.Text.Json.Nodes.JsonNode.DeepEquals(value, was[key])) merged[key] = value?.DeepClone();
            var values = merged.Deserialize<Values>() ?? throw new JsonException("The merged preferences are empty.");
            current = values with { BubbleColours = MessageLink.Presentation.Services.BubbleColours.Clean(values.BubbleColours) };
            damaged = false;
            baseline = null;
            AppLog.Write("preferences readable again, change merged");
            return true;
        }
        catch (Exception) { return false; }
    }

    // Written beside the file and renamed over it. A crash or power loss mid-write would otherwise leave a torn file,
    // which Load reads as damaged; a backup reading the file meanwhile sees the whole old version or the whole new one.
    // The temp name is unique because a restore can save off the interface thread.
    private static void Save()
    {
        Persist();
        Changed?.Invoke();
    }

    // A change the user made: a failed write is reported, and the choice stays in effect until Message Link closes.
    private static void Persist()
    {
        if (!Write(true)) SaveFailed?.Invoke();
    }

    // False when the file could not be written. userChange is false for the notes Message Link records by itself (the first-run
    // notes, when the console opened): they never replace a damaged file, since the setting someone changes next is
    // what gets to, and only after the damaged file is copied aside.
    private static bool Write(bool userChange = false)
    {
        if (damaged)
        {
            if (!userChange) return true;
            if (!TryRecover() && !KeepUnreadableCopy()) return false;
        }
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(current));
            File.Move(temp, FilePath, true);
            damaged = false;
            return true;
        }
        catch (Exception e)
        {
            AppLog.Write($"preferences save failed error={e.GetType().Name}");
            return false;
        }
        finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    // The damaged file is kept beside the original, as app-preferences.json.unreadable, before anything replaces it.
    private static bool KeepUnreadableCopy()
    {
        try
        {
            var copy = FilePath + ".unreadable";
            if (File.Exists(copy)) copy += "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            // Copied rather than looked for, as Load reads: a file whose existence cannot be told is not one that may be replaced unkept.
            try { File.Copy(FilePath, copy, true); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
            AppLog.Write("preferences unreadable copy kept");
            return true;
        }
        catch (Exception e)
        {
            AppLog.Write($"preferences save failed error={e.GetType().Name}");
            return false;
        }
    }
}
