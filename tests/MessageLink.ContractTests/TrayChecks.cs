using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

// The tray menu and icon as far as they run without a notification area: the menu's model (what it lists, in what
// order, with which ids), a conversation's row text, the model rendered into a real HMENU that is never shown, the
// meaning of each tray callback in both callback versions, the add-retry policy and the tooltip. Opening the menu on a
// real icon and choosing from it is checked by tools/Probe-Tray.ps1 on the development copy.
internal static class TrayChecks
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("tray-check", TimeSpan.FromHours(-5), "tray-check", "tray-check");

    public static Task RunAsync()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Model();
            Text();
            Rendering();
            Callbacks();
            Icon();
        }
        finally { CultureInfo.CurrentCulture = culture; }
        return Task.CompletedTask;
    }

    private static DateTimeOffset At(int hour, int minute) => new(2026, 5, 10, hour, minute, 0, TimeSpan.FromHours(-5));

    // Short time as the current culture writes it (en-US may put a narrow no-break space before AM).
    private static string Time(int hour, int minute) => new DateTime(2026, 5, 10, hour, minute, 0).ToString("t", CultureInfo.CurrentCulture);

    private static (string, string, string)[] Unread(int count)
        => Enumerable.Range(0, count).Select(i => ($"gm:{i:00}", $"Person {i}", "Google Messages")).ToArray();

    private static string[] Texts(IReadOnlyList<TrayMenuItem> items) => items.Select(i => i.IsSeparator ? "-" : i.Text).ToArray();

    private static void Model()
    {
        var noon = At(12, 0);
        var eight = Unread(8);
        var items = TrayMenuModel.Build(eight, 8, true, null, false, noon, Zone);
        Check(Texts(items).SequenceEqual(
        [
            "Open Message Link", "-",
            "Person 0\tGoogle Messages", "Person 1\tGoogle Messages", "Person 2\tGoogle Messages", "Person 3\tGoogle Messages", "Person 4\tGoogle Messages",
            "3 more unread…", "-", "New chat", "Pause notifications", "Settings", "-", "Quit Message Link",
        ]));
        Check(items[0] is { Id: 1, IsDefault: true, Command: TrayCommand.Open });
        Check(items.Skip(2).Take(5).Select(i => i.ChatId).SequenceEqual(eight.Take(5).Select(u => u.Item1)));
        Check(items.Skip(2).Take(5).Select(i => i.Id).SequenceEqual([100, 101, 102, 103, 104]));
        Check(items.Skip(2).Take(5).All(i => i.Command == TrayCommand.OpenChat && i.Enabled && i.Children is null));
        Check(items[7] is { Id: 13, Command: TrayCommand.OpenUnread, ChatId: null });
        Console.WriteLine("PASS Tray menu: eight unread lists the five newest in order, then \"3 more unread…\" opening the Unread view");

        Check(TrayMenuModel.MoreCount(10, 14) == 9 && TrayMenuModel.MoreCount(5, 5) == 0 && TrayMenuModel.MoreCount(3, 3) == 0);
        Check(Texts(TrayMenuModel.Build(Unread(5), 5, true, null, false, noon, Zone)).Count(t => t.EndsWith("more unread…", StringComparison.Ordinal)) == 0);
        Console.WriteLine("PASS Tray menu: \"N more unread…\" counts what is not listed and appears only past five");

        var none = TrayMenuModel.Build([], 0, true, null, false, noon, Zone);
        Check(Texts(none).SequenceEqual(["Open Message Link", "-", "New chat", "Pause notifications", "Settings", "-", "Quit Message Link"]));
        Console.WriteLine("PASS Tray menu: with nothing unread the section is absent, with no placeholder and no extra separator");

        var pause = none[3];
        Check(pause is { Id: 0, Children.Count: 2 });
        Check(pause.Children![0] is { Id: 10, Text: "For 1 hour", Command: TrayCommand.PauseHour });
        var tomorrow = "Until " + Time(8, 0) + " tomorrow";
        Check(pause.Children[1] is { Id: 11, Command: TrayCommand.PauseMorning } && pause.Children[1].Text == tomorrow);
        Check(Time(8, 0).StartsWith("8:00", StringComparison.Ordinal) && Time(8, 0).EndsWith("AM", StringComparison.Ordinal));
        var early = TrayMenuModel.Build([], 0, true, null, false, At(3, 59), Zone)[3].Children![1].Text;
        var late = TrayMenuModel.Build([], 0, true, null, false, At(4, 1), Zone)[3].Children![1].Text;
        Check(early == $"Until {Time(8, 0)}" && late == $"Until {Time(8, 0)} tomorrow");
        Console.WriteLine("PASS Tray menu: Pause notifications offers For 1 hour and the morning, which is today's before 4:00 and tomorrow's after");

        var until = At(15, 15);
        var paused = TrayMenuModel.Build([], 0, true, until, false, noon, Zone);
        Check(Texts(paused).SequenceEqual(["Open Message Link", "-", "New chat", $"Notifications paused until {Time(15, 15)}", "Resume notifications", "Settings", "-", "Quit Message Link"]));
        Check(paused[3] is { Id: 0, Enabled: false, Children: null } && paused[4] is { Id: 12, Command: TrayCommand.Resume, Enabled: true });
        Check(paused.All(i => i.Children is null));
        Console.WriteLine("PASS Tray menu: while paused, a disabled \"Notifications paused until 3:15 PM\" and Resume notifications, no submenu");

        var off = TrayMenuModel.Build([], 0, false, null, false, noon, Zone);
        var offPaused = TrayMenuModel.Build([], 0, false, until, false, noon, Zone);
        Check(Texts(off).SequenceEqual(["Open Message Link", "-", "New chat", "Settings", "-", "Quit Message Link"]));
        Check(Texts(offPaused).SequenceEqual(Texts(off)));
        Console.WriteLine("PASS Tray menu: with notifications off there are no pause entries");

        Check(!Texts(none).Contains("Open console"));
        var console = TrayMenuModel.Build([], 0, true, null, true, noon, Zone);
        Check(console[3] is { Id: 4, Text: "Open console", Command: TrayCommand.Console } && console[2].Text == "New chat" && console[4].Text == "Pause notifications");
        Console.WriteLine("PASS Tray menu: Open console appears after New chat only when a console is available");

        var ids = TrayMenuModel.Build(Unread(8), 8, true, null, true, noon, Zone, ownServer: true).Concat(paused).SelectMany(i => i.Children is { } c ? c.Prepend(i) : new[] { i })
            .Where(i => !i.IsSeparator && i.Id != 0).ToLookup(i => i.Command, i => i.Id);
        Check(ids[TrayCommand.Open].All(id => id == 1) && ids[TrayCommand.Quit].All(id => id == 2) && ids[TrayCommand.NewChat].All(id => id == 3) &&
            ids[TrayCommand.Console].All(id => id == 4) && ids[TrayCommand.Settings].All(id => id == 5) && ids[TrayCommand.PauseHour].All(id => id == 10) &&
            ids[TrayCommand.PauseMorning].All(id => id == 11) && ids[TrayCommand.Resume].All(id => id == 12) && ids[TrayCommand.OpenUnread].All(id => id == 13) &&
            ids[TrayCommand.ServerPage].All(id => id == 14) && ids[TrayCommand.StopServer].All(id => id == 15));
        Check(Enum.GetValues<TrayCommand>().All(c => ids[c].Any()));
        Check(items.Where(i => i.IsSeparator).All(i => i.Id == 0));
        Console.WriteLine("PASS Tray menu: every entry carries its fixed id, separators and non-commands 0");

        // The model is a snapshot: the source changing after the menu was built cannot redirect a row.
        var source = Unread(3);
        var snapshot = TrayMenuModel.Build(source, 3, true, null, false, noon, Zone);
        source[0] = ("ig:other", "Someone else", "Instagram");
        Check(TrayMenuModel.Find(snapshot, 100) is { ChatId: "gm:00", Command: TrayCommand.OpenChat } found && found.Text.StartsWith("Person 0", StringComparison.Ordinal));
        Check(TrayMenuModel.Find(snapshot, 0) is null && TrayMenuModel.Find(snapshot, 999) is null);
        Check(TrayMenuModel.Find(none, 11) is { Command: TrayCommand.PauseMorning });
        Check(TrayMenuModel.Find(paused, 0) is null);
        Console.WriteLine("PASS Tray menu: a chosen id is looked up in the list the menu was drawn from, submenus included, and 0 means nothing");

        Check(Texts(TrayMenuModel.Fallback).SequenceEqual(["Open Message Link", "-", "Quit Message Link"]) && TrayMenuModel.Fallback[0].IsDefault);
        Console.WriteLine("PASS Tray menu: the fallback is today's Open / Quit");
    }

    private static void Text()
    {
        Check(TrayMenuModel.MenuText("Tom & Jerry", "Messenger") == "Tom && Jerry\tMessenger");
        Check(TrayMenuModel.MenuText("A&&B", "R&D") == "A&&&&B\tR&&D");
        Console.WriteLine("PASS Tray menu text: every & is doubled, so a name never grows a mnemonic");

        var messy = "A" + (char)9 + "B" + (char)7 + "C" + (char)13 + (char)10 + "D" + (char)0x85;
        var clean = TrayMenuModel.MenuText(messy, "Google" + (char)9 + "Voice");
        Check(clean == "A B C D\tGoogle Voice");
        Check(clean.Count(c => c == (char)9) == 1 && !clean.Where(c => c != (char)9).Any(char.IsControl));
        Check(TrayMenuModel.MenuText("  ", "Instagram") == "Conversation\tInstagram");
        Console.WriteLine("PASS Tray menu text: tabs and control characters are taken out, leaving the one tab before the service");

        var grin = char.ConvertFromUtf32(0x1F600);
        var title = string.Concat(Enumerable.Repeat(grin, 60));
        var clipped = TrayMenuModel.MenuText(title, "Messenger").Split((char)9)[0];
        Check(clipped == string.Concat(Enumerable.Repeat(grin, 40)) + "…");
        Check(new StringInfo(clipped).LengthInTextElements == 41 && WellFormed(clipped));
        var family = char.ConvertFromUtf32(0x1F468) + (char)0x200D + char.ConvertFromUtf32(0x1F469) + (char)0x200D + char.ConvertFromUtf32(0x1F467);
        var families = TrayMenuModel.MenuText(string.Concat(Enumerable.Repeat(family, 45)), "Messenger").Split((char)9)[0];
        Check(families == string.Concat(Enumerable.Repeat(family, 40)) + "…" && WellFormed(families));
        var exact = new string('x', 40);
        Check(TrayMenuModel.MenuText(exact, "Messenger") == exact + "\tMessenger");
        // Clipped before the ampersands are doubled, so a clip can never leave half of a pair.
        var amps = TrayMenuModel.MenuText(new string('&', 45), "Messenger").Split((char)9)[0];
        Check(amps == new string('&', 80) + "…");
        Console.WriteLine("PASS Tray menu text: a long title is clipped to 40 text elements plus …, never splitting a surrogate pair or joined emoji");
    }

    private static bool WellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i])) { if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(value[i])) return false;
        }
        return true;
    }

    private static void Rendering()
    {
        var noon = At(12, 0);
        var model = TrayMenuModel.Build([("gm:1", "Tom & Jerry", "Messenger"), ("merged:1", "Family", "Linked")], 8, true, null, false, noon, Zone);
        var menu = TrayIcon.CreateMenu(model);
        Check(menu != 0);
        try
        {
            Check(GetMenuItemCount(menu) == model.Count);
            for (var i = 0; i < model.Count; i++)
            {
                var item = model[i];
                var state = GetMenuState(menu, (uint)i, ByPosition);
                if (item.IsSeparator) { Check((state & Separator) != 0); continue; }
                Check(Read(menu, i) == item.Text);
                Check(((state & Grayed) != 0) == !item.Enabled);
                Check(((state & Popup) != 0) == item.Children is not null);
                if (item.Children is null) Check(GetMenuItemID(menu, i) == item.Id);
            }
            Check(Read(menu, 2) == "Tom && Jerry\tMessenger" && Read(menu, 3) == "Family\tLinked");
            Check(GetMenuDefaultItem(menu, 0, 0) == 1);
            var index = model.ToList().FindIndex(i => i.Children is not null);
            var sub = GetSubMenu(menu, index);
            Check(sub != 0 && GetMenuItemCount(sub) == 2 && GetMenuItemID(sub, 0) == 10 && GetMenuItemID(sub, 1) == 11);
            Check(Read(sub, 0) == "For 1 hour" && Read(sub, 1) == $"Until {Time(8, 0)} tomorrow");
            Check((GetMenuState(menu, (uint)index, ByPosition) >> 8) == 2);
        }
        finally { Check(DestroyMenu(menu)); }
        Console.WriteLine("PASS Tray HMENU: items, text, ids, the pause submenu and the bold default match the model");

        var paused = TrayMenuModel.Build([], 0, true, At(15, 15), true, noon, Zone);
        var pausedMenu = TrayIcon.CreateMenu(paused);
        Check(pausedMenu != 0);
        try
        {
            Check(GetMenuItemCount(pausedMenu) == paused.Count);
            var info = paused.ToList().FindIndex(i => i.Text.StartsWith("Notifications paused until", StringComparison.Ordinal));
            Check(info > 0 && (GetMenuState(pausedMenu, (uint)info, ByPosition) & Grayed) != 0);
            Check(Read(pausedMenu, info + 1) == "Resume notifications" && GetMenuItemID(pausedMenu, info + 1) == 12);
            Check((GetMenuState(pausedMenu, (uint)(info + 1), ByPosition) & Grayed) == 0);
            Check(GetMenuItemID(pausedMenu, 3) == 4 && Read(pausedMenu, 3) == "Open console");
        }
        finally { Check(DestroyMenu(pausedMenu)); }
        Console.WriteLine("PASS Tray HMENU: while paused the until-line is grayed and Resume is enabled");
    }

    private static string Read(IntPtr menu, int position)
    {
        var text = new StringBuilder(256);
        GetMenuStringW(menu, (uint)position, text, text.Capacity, ByPosition);
        return text.ToString();
    }

    private static void Callbacks()
    {
        const uint v4 = 4, v0 = 0;
        static nint Event(uint message) => (nint)((1 << 16) | message); // HIWORD is the icon id in version 4.
        Check(TrayIcon.Decode(v4, 0, Event(0x400)).Event == TrayEvent.Open);
        Check(TrayIcon.Decode(v4, 0, Event(0x401)).Event == TrayEvent.Open);
        Check(TrayIcon.Decode(v4, 0, Event(0x202)).Event == TrayEvent.None);
        Check(TrayIcon.Decode(v4, 0, Event(0x205)).Event == TrayEvent.None);
        Check(TrayIcon.Decode(v4, 0, Event(0x200)).Event == TrayEvent.None);
        var at = TrayIcon.Decode(v4, (nint)((300 << 16) | unchecked((ushort)(short)-20)), Event(0x7B));
        Check(at == (TrayEvent.Menu, -20, 300));
        var below = TrayIcon.Decode(v4, (nint)(((int)unchecked((ushort)(short)-5) << 16) | 1900), Event(0x7B));
        Check(below == (TrayEvent.Menu, 1900, -5));
        Console.WriteLine("PASS Tray callbacks v4: NIN_SELECT and NIN_KEYSELECT open, the context menu opens at signed wParam coordinates, button-up does nothing");

        Check(TrayIcon.Decode(v0, 0, 0x202) == (TrayEvent.Open, 0, 0));
        Check(TrayIcon.Decode(v0, 0, 0x205) == (TrayEvent.Menu, int.MinValue, int.MinValue));
        Check(TrayIcon.Decode(v0, 0, 0x7B).Event == TrayEvent.Menu);
        Check(TrayIcon.Decode(v0, 0, 0x400).Event == TrayEvent.None && TrayIcon.Decode(v0, 0, 0x200).Event == TrayEvent.None);
        Console.WriteLine("PASS Tray callbacks v0: left button up opens, right button up opens the menu at the cursor");
    }

    private static void Icon()
    {
        Check(TrayIcon.RetryIntervalMs == 2000 && TrayIcon.MaxRetries == 15 && TrayIcon.RetryIntervalMs * TrayIcon.MaxRetries == 30000);
        Check(Enumerable.Range(0, 15).All(TrayIcon.ShouldRetry) && !TrayIcon.ShouldRetry(15) && !TrayIcon.ShouldRetry(16));
        Console.WriteLine("PASS Tray icon: a failed add is retried every 2 s, 15 times, then given up");

        Identity();

        Check(TrayIcon.TipText(0, false) == "Message Link");
        Check(TrayIcon.TipText(1, false) == "Message Link · 1 unread conversation");
        Check(TrayIcon.TipText(4, false) == "Message Link · 4 unread conversations");
        Check(TrayIcon.TipText(0, true) == "Message Link · notifications paused");
        Check(TrayIcon.TipText(4, true) == "Message Link · 4 unread conversations · notifications paused");
        Check(TrayIcon.TipText(int.MaxValue, true).Length <= 127);
        Console.WriteLine("PASS Tray tooltip: unread conversations, and notifications paused while they are");

        // A hidden tray window must ignore WM_CLOSE so Restart Manager / package teardown leaves shutdown to MainWindow
        // / ServerShell.
        var className = "MessageLink.TrayCheck." + Guid.NewGuid().ToString("N")[..8];
        var iconPath = Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.App", "Assets", "AppIcon.ico");
        using (var hidden = new TrayIcon(iconPath, null, className, "", "Message Link", identity: null, show: false))
        {
            var hwnd = FindWindowW(className, null);
            Check(hwnd != IntPtr.Zero && IsWindow(hwnd));
            Check(SendMessageW(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero);
            Check(IsWindow(hwnd));
            hidden.Dispose();
            Check(!IsWindow(hwnd));
        }
        Console.WriteLine("PASS Tray icon window ignores WM_CLOSE and stays intact until disposed");

        ProbeLookup(iconPath);
    }

    // Which identity each add asks with (TrayIcon.Add), over a shell that is ready or not, may still show an icon under
    // the GUID (this one, or a crashed run's) until it is removed, and may refuse the GUID itself; and the fixed GUIDs,
    // whose change would forget every person's placement.
    private static void Identity()
    {
        static (TrayAdd Result, string Calls) Run(bool withGuid, bool shown, bool ready = true, bool lingering = false, bool refusesGuid = false)
        {
            var calls = "";
            var result = TrayIcon.Add(withGuid, shown,
                guid => { calls += guid ? "G" : "U"; return ready && (!guid || (!lingering && !refusesGuid)); },
                () => { calls += "R"; lingering = false; });
            return (result, calls);
        }
        Check(Run(withGuid: true, shown: false) == (TrayAdd.Added, "G"));
        Check(Run(withGuid: true, shown: false, lingering: true) == (TrayAdd.Added, "GRG"));
        Check(Run(withGuid: true, shown: false, refusesGuid: true) == (TrayAdd.AddedWithoutGuid, "GRGU"));
        Check(Run(withGuid: true, shown: false, ready: false) == (TrayAdd.Refused, "GRGU"));
        Check(Run(withGuid: true, shown: true, lingering: true) == (TrayAdd.Refused, "G"));
        Check(Run(withGuid: false, shown: false) == (TrayAdd.Added, "U"));
        Check(Run(withGuid: false, shown: false, ready: false) == (TrayAdd.Refused, "U"));
        Console.WriteLine("PASS Tray icon identity: the GUID is asked first; refused while the icon is thought gone, the GUID's icon is removed and asked for again, then the uID; never for an icon thought shown; a copy without a GUID asks by uID alone");

        Check(TrayIcon.AppIdentity == new Guid("82340bbe-d7f8-4f64-8a75-3dea2c6b6f0d") && TrayIcon.ServerIdentity == new Guid("f3038c63-4d9a-4911-84a2-3b340500812f"));
        Check(TrayIcon.IdentityFor(TrayIcon.AppIdentity, isolated: false) == TrayIcon.AppIdentity && TrayIcon.IdentityFor(TrayIcon.ServerIdentity, isolated: true) is null);
        var tray = File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.Server.Windows", "ServerTray.cs"));
        Check(tray.Contains("TrayIcon.IdentityFor(TrayIcon.ServerIdentity, AppPaths.IsIsolated)", StringComparison.Ordinal));
        Console.WriteLine("PASS Tray icon identity: the app's and the server's GUIDs are fixed and distinct, and a copy with its own data root uses none");
    }

    // The probes talk to the windows they find through tools/ProbeWindow.cs. The installed app and server register the
    // same tray classes, so a lookup takes only a window the launched copy owns, and every post or send asks again,
    // right before it goes, whether the window is still that process's and of the class expected. Here with a class of
    // this run's own: a hidden top-level window (as TrayIcon makes) and message-only ones, which are looked at first.
    // The System process (4) owns none of them, and stands in for another process; ownerOf stands in for windows
    // another process owns.
    private static void ProbeLookup(string iconPath)
    {
        var className = "MessageLink.TrayProbeCheck." + Guid.NewGuid().ToString("N")[..8];
        var self = Environment.ProcessId;
        using var icon = new TrayIcon(iconPath, null, className, "", "Message Link", identity: null, show: false);
        var topLevel = FindWindowW(className, null);
        Check(topLevel != IntPtr.Zero && ProbeWindow.TrayOf(self, className) == topLevel);
        IntPtr MessageOnly() => CreateWindowExW(0, className, "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        uint RealOwner(IntPtr window) { GetWindowThreadProcessId(window, out var owner); return owner; }
        var ours = MessageOnly();
        Check(ours != IntPtr.Zero);
        try
        {
            Check(ProbeWindow.TrayOf(self, className) == ours);
            Check(ProbeWindow.TrayOf(4, className) == IntPtr.Zero && ProbeWindow.TrayOf(0, className) == IntPtr.Zero && ProbeWindow.TrayOf(-1, className) == IntPtr.Zero);

            // A same-class window of another process, met first in the walk, is passed over.
            var foreign = MessageOnly();
            Check(foreign != IntPtr.Zero);
            var visited = new List<IntPtr>();
            var found = ProbeWindow.MessageOnlyOf(self, className, window => { visited.Add(window); return window == foreign ? 4u : RealOwner(window); });
            Check(found == ours && visited.Count >= 2 && visited[0] == foreign);
            // Destroyed between two steps, it makes the next step fail rather than continue: the walk starts again and
            // still finds ours.
            visited.Clear();
            found = ProbeWindow.MessageOnlyOf(self, className, window =>
            {
                visited.Add(window);
                if (window != foreign) return RealOwner(window);
                DestroyWindow(foreign);
                return 4u;
            });
            Check(found == ours && visited.Count >= 2 && visited[0] == foreign && !IsWindow(foreign));
        }
        finally { DestroyWindow(ours); }
        Check(ProbeWindow.TrayOf(self, className) == topLevel && ProbeWindow.TrayOf(4, className) == IntPtr.Zero);

        // Checked again right before each message: still a window, of this class, of this process. WM_NULL does
        // nothing.
        Check(ProbeWindow.StillOwnedBy(topLevel, self, className) && !ProbeWindow.StillOwnedBy(topLevel, 4, className) &&
            !ProbeWindow.StillOwnedBy(topLevel, self, className + ".other") && !ProbeWindow.StillOwnedBy(IntPtr.Zero, self, className));
        Check(ProbeWindow.Post(topLevel, self, className, 0, IntPtr.Zero, IntPtr.Zero) && !ProbeWindow.Post(topLevel, 4, className, 0, IntPtr.Zero, IntPtr.Zero) &&
            !ProbeWindow.Post(topLevel, self, "WinUIDesktopWin32WindowClass", 0, IntPtr.Zero, IntPtr.Zero));
        Check(ProbeWindow.Send(topLevel, self, className, 0, 0, 0, 1000) == 0 && ProbeWindow.Send(topLevel, 4, className, 0, 0, 0, 1000) is null);
        icon.Dispose();
        Check(!IsWindow(topLevel) && !ProbeWindow.StillOwnedBy(topLevel, self, className) && !ProbeWindow.Post(topLevel, self, className, 0, IntPtr.Zero, IntPtr.Zero) &&
            ProbeWindow.Send(topLevel, self, className, 0, 0, 0, 1000) is null && ProbeWindow.TrayOf(self, className) == IntPtr.Zero);
        Console.WriteLine("PASS Probe windows: a tray window is taken only from the given process, message-only first, past another process's even one destroyed mid-walk; a post or send goes only to a window still that process's, of the class expected");

        // The scripts reach windows no other way: no FindWindow, no message call of their own, and each that names a
        // tray class or talks to a window loads ProbeWindow.cs. PrintWindow sends WM_PRINT, so a script that captures
        // asks StillOwnedBy first.
        var scripts = Directory.EnumerateFiles(Path.Combine(TestKit.AppSourceRoot(), "tools"), "*.ps1", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Name: Path.GetFileName(path), Text: File.ReadAllText(path))).ToList();
        var messaging = new Regex(@"extern\s+[\w?]+\s+(PostMessage|SendMessage|SendNotifyMessage|PostThreadMessage|SendInput|keybd_event)\w*\s*\(");
        foreach (var (_, text) in scripts)
        {
            // A process id from a snapshot is stopped only through Stop-SnapshotProcess (ProbeProtocol.ps1), which
            // checks it is still that process.
            Check(!text.Contains("FindWindow", StringComparison.Ordinal) && !messaging.IsMatch(text) && !Regex.IsMatch(text, @"Stop-Process -Id \$_\.ProcessId|taskkill"));
            if (Regex.IsMatch(text, @"MessageLink(Server)?\.Tray|\[ProbeWindow\]::"))
                Check(text.Contains("Add-Type -Path (Join-Path $PSScriptRoot 'ProbeWindow.cs')", StringComparison.Ordinal));
            if (text.Contains("PrintWindow", StringComparison.Ordinal))
                Check(text.Contains("[ProbeWindow]::StillOwnedBy(", StringComparison.Ordinal));
        }
        var talking = scripts.Where(script => script.Text.Contains("[ProbeWindow]::", StringComparison.Ordinal)).Select(script => script.Name).ToHashSet();
        Check(talking.IsSupersetOf(["Probe-Shell.ps1", "Probe-Tray.ps1", "Probe-SessionEnd.ps1"]));
        Console.WriteLine("PASS Probe windows: the probe scripts find and message windows only through tools/ProbeWindow.cs, and stop a process from a snapshot only through Stop-SnapshotProcess");
    }

    private const uint ByPosition = 0x400, Grayed = 0x1, Popup = 0x10, Separator = 0x800;

    [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll")] private static extern uint GetMenuState(IntPtr menu, uint item, uint flags);
    [DllImport("user32.dll")] private static extern int GetMenuItemID(IntPtr menu, int position);
    [DllImport("user32.dll")] private static extern IntPtr GetSubMenu(IntPtr menu, int position);
    [DllImport("user32.dll")] private static extern uint GetMenuDefaultItem(IntPtr menu, uint byPosition, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMenuStringW(IntPtr menu, uint item, StringBuilder text, int max, uint flags);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string className, string? windowName);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? moduleName);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Tray assertion failed at TrayChecks.cs:{line}"); }
}
