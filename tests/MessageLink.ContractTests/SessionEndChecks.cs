using System.Runtime.InteropServices;
using MessageLink.App.Services;

// Windows ending the session, without WinUI: the run marker the next launch reads, the words logged for each message,
// the shutdown budgets, and the routing the main window installs on its shared message subclass (SessionEnd.Route and
// SessionEnd.Watch, driven here with a message-only window and a stand-in for the app). What the window then does
// (writing drafts, closing within the bound under its own message pump) needs WinUI and is checked by
// tools/Probe-SessionEnd.ps1 on the development copy.
internal static class SessionEndChecks
{
    public static Task RunAsync()
    {
        Marker();
        Words();
        Budgets();
        Routing();
        return Task.CompletedTask;
    }

    private static void Marker()
    {
        Check(RunMarker.Classify(null) == "clean");
        Check(RunMarker.Classify("running\n") == "unclean" && RunMarker.Classify("running") == "unclean");
        Check(RunMarker.Classify("session\n") == "session_unfinished");
        Check(RunMarker.Classify("garbage") == "unclean" && RunMarker.Classify("") == "unclean");
        Console.WriteLine("PASS The run marker reads as clean when absent, session_unfinished after a session end, and unclean otherwise");

        var folder = Path.Combine(HarnessIsolation.DataRoot, "session-end-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "run.marker");
        try
        {
            // A first run creates the folder and the marker; a clean shutdown removes it.
            Check(RunMarker.Begin(path) == "clean" && File.ReadAllText(path) == "running\n");
            RunMarker.End(path);
            Check(!File.Exists(path));
            Check(RunMarker.Begin(path) == "clean");
            // A run that never reached its shutdown.
            Check(RunMarker.Begin(path) == "unclean" && File.ReadAllText(path) == "running\n");
            // Windows ending the session, cancelled by another application, then ending it for real.
            RunMarker.MarkSessionEnding(path);
            Check(File.ReadAllText(path) == "session\n");
            RunMarker.MarkRunning(path);
            Check(File.ReadAllText(path) == "running\n");
            RunMarker.MarkSessionEnding(path);
            // Ended by Windows before the close finished: the next launch says so, and marks itself running.
            Check(RunMarker.Begin(path) == "session_unfinished" && File.ReadAllText(path) == "running\n");
            // The close finished within the bound.
            RunMarker.MarkSessionEnding(path);
            RunMarker.End(path);
            Check(RunMarker.Begin(path) == "clean");
            RunMarker.End(path);
            RunMarker.End(path);
            Check(!File.Exists(path));
            Console.WriteLine("PASS Begin, MarkSessionEnding, MarkRunning and End round-trip through the marker file");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
    }

    private static void Words()
    {
        Check(SessionEnd.Reason(0) == "shutdown");
        Check(SessionEnd.Reason(0x1) == "close_app");
        Check(SessionEnd.Reason(0x40000000) == "critical");
        Check(SessionEnd.Reason(unchecked((nint)0x80000000L)) == "logoff");
        Check(SessionEnd.Reason(unchecked((nint)0xC0000000L)) == "critical" && SessionEnd.Reason(unchecked((nint)0x80000001L)) == "close_app");
        // As a sign-extended 32-bit value, the way a 32-bit sender's lParam can arrive.
        Check(SessionEnd.Reason(unchecked((nint)(int)0x80000000)) == "logoff");
        Console.WriteLine("PASS A session end's reason is close_app, then critical, then logoff, otherwise shutdown");

        Check(SessionEnd.PowerWord(0x4) == "suspend" && SessionEnd.PowerWord(0x12) == "resume");
        Check(SessionEnd.PowerWord(0) is null && SessionEnd.PowerWord(0x7) is null && SessionEnd.PowerWord(0xA) is null);
        Check(SessionEnd.SessionWord(7) == "lock" && SessionEnd.SessionWord(8) == "unlock");
        Check(SessionEnd.SessionWord(0) is null && SessionEnd.SessionWord(5) is null && SessionEnd.SessionWord(6) is null);
        Console.WriteLine("PASS Power and lock messages name suspend, resume, lock and unlock, and nothing else");
    }

    private static void Budgets()
    {
        Check(ShutdownBudget.Normal == new ShutdownBudget(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(4)));
        Check(ShutdownBudget.Session.Total <= TimeSpan.FromSeconds(3.5));
        Check(ShutdownBudget.Session.Sends <= TimeSpan.FromSeconds(1) && ShutdownBudget.Session.Providers <= TimeSpan.FromSeconds(2));
        // The session's close and the draft flush (1.5 s, started at the query) fit inside the window's 4.5 s pump.
        Check(ShutdownBudget.Session.Total < TimeSpan.FromSeconds(4.5));
        Console.WriteLine("PASS An ordinary close keeps 5/10/4 s; a session end's close fits in 3.5 s");
    }

    // A message-only window stands in for the main one, as in ShellFoundationChecks. A subclass of the test's own sits
    // beneath WindowMessages and counts what reaches it, standing in for DefWindowProc.
    private static void Routing()
    {
        var window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        Check(window != 0);
        var reachedBelow = new List<uint>();
        SubclassProc below = (handle, message, wParam, lParam, id, data) =>
        {
            if (message is SessionEnd.WM_POWERBROADCAST or SessionEnd.WM_WTSSESSION_CHANGE or Other or SessionEnd.WM_QUERYENDSESSION or SessionEnd.WM_ENDSESSION)
            { reachedBelow.Add(message); return 0; }
            return DefSubclassProc(handle, message, wParam, lParam);
        };
        WindowMessages? messages = null;
        try
        {
            Check(SetWindowSubclass(window, below, 99, 0));
            messages = WindowMessages.Install(window);
            Check(messages is not null);
            var queries = new List<string>();
            var ends = new List<string>();
            var cancels = 0;
            var logged = new List<string>();
            SessionEnd.Route(messages!, reason => queries.Add(reason), () => cancels++, reason => ends.Add(reason));
            SessionEnd.Watch(messages!, logged.Add);

            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, 0) == 1);
            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, 0x1) == 1);
            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, 0x40000000) == 1);
            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, unchecked((nint)0x80000000L)) == 1);
            Check(queries.SequenceEqual(["shutdown", "close_app", "critical", "logoff"]) && ends.Count == 0 && cancels == 0);
            Check(reachedBelow.Count == 0);
            Console.WriteLine("PASS Every session-end query is agreed to at once, with its reason, and goes no further");

            Check(SendMessage(window, SessionEnd.WM_ENDSESSION, 0, unchecked((nint)0x80000000L)) == 0);
            Check(cancels == 1 && ends.Count == 0 && reachedBelow.Count == 0);
            Console.WriteLine("PASS A session end another application refused cancels, and ends nothing");

            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, 0x1) == 1);
            Check(SendMessage(window, SessionEnd.WM_ENDSESSION, 1, 0x1) == 0);
            Check(SendMessage(window, SessionEnd.WM_ENDSESSION, 1, 0x1) == 0);
            Check(SendMessage(window, SessionEnd.WM_ENDSESSION, 0, 0x1) == 0);
            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, 0x1) == 1);
            Check(ends.SequenceEqual(["close_app"]) && cancels == 1 && queries.Count == 5 && reachedBelow.Count == 0);
            Console.WriteLine("PASS A session end runs once however often Windows sends it, and nothing follows it");

            Check(SendMessage(window, SessionEnd.WM_POWERBROADCAST, 0x4, 0) == 0);
            Check(SendMessage(window, SessionEnd.WM_POWERBROADCAST, 0x12, 0) == 0);
            Check(SendMessage(window, SessionEnd.WM_POWERBROADCAST, 0xA, 0) == 0);
            Check(SendMessage(window, SessionEnd.WM_WTSSESSION_CHANGE, 7, 1) == 0);
            Check(SendMessage(window, SessionEnd.WM_WTSSESSION_CHANGE, 8, 1) == 0);
            Check(SendMessage(window, SessionEnd.WM_WTSSESSION_CHANGE, 5, 1) == 0);
            Check(SendMessage(window, Other, 0, 0) == 0);
            Check(logged.SequenceEqual(["power suspend", "power resume", "session lock", "session unlock"]));
            Check(reachedBelow.SequenceEqual([SessionEnd.WM_POWERBROADCAST, SessionEnd.WM_POWERBROADCAST, SessionEnd.WM_POWERBROADCAST,
                SessionEnd.WM_WTSSESSION_CHANGE, SessionEnd.WM_WTSSESSION_CHANGE, SessionEnd.WM_WTSSESSION_CHANGE, Other]));
            Console.WriteLine("PASS Power, lock and other messages are only logged and pass on to the window");
        }
        finally
        {
            messages?.Dispose();
            RemoveWindowSubclass(window, below, 99);
            DestroyWindow(window);
            GC.KeepAlive(below);
        }
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Session end assertion failed at SessionEndChecks.cs:{line}"); }

    private const uint Other = 0x8126;
    private static readonly nint MessageOnly = -3;
    private delegate nint SubclassProc(nint handle, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint handle, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint handle, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint handle, uint message, nint wParam, nint lParam);
}
