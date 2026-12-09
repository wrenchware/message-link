using System.Runtime.InteropServices;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

// The shell's foundations that run without WinUI: the shared window-message subclass other features register with, the
// --background launch argument's words, and the choice of how the main window is first shown. What the window then does
// with them (a hidden first show, notifications registering for a background launch) needs WinUI and is checked by
// tools/Probe-Shell.ps1 on the development copy.
internal static class ShellFoundationChecks
{
    public static Task RunAsync()
    {
        Messages();
        Background();
        FirstShow();
        return Task.CompletedTask;
    }

    // A message-only window stands in for the main one, as in ShellChecks: it never reaches the desktop or the taskbar.
    // A subclass of the test's own sits beneath WindowMessages and counts what reaches it, standing in for
    // DefWindowProc.
    private static void Messages()
    {
        var window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        Check(window != 0);
        var reachedBelow = 0;
        SubclassProc below = (handle, message, wParam, lParam, id, data) =>
        {
            if (message is Test or Other or Throwing) { reachedBelow++; return 0; }
            return DefSubclassProc(handle, message, wParam, lParam);
        };
        WindowMessages? messages = null;
        try
        {
            Check(SetWindowSubclass(window, below, 99, 0));
            messages = WindowMessages.Install(window);
            Check(messages is not null);
            Check(WindowMessages.Install(0) is null);

            var calls = 0;
            messages!.Add(Test, (wParam, lParam) => { calls++; return wParam == 7 && lParam == 9 ? 1 : null; });
            Check(SendMessage(window, Test, 7, 9) == 1 && calls == 1 && reachedBelow == 0);
            Console.WriteLine("PASS A window message handler's answer is what Windows gets back, and the message goes no further");

            // Passed on by the first, answered by the second, in the order they were added.
            var laterCalls = 0;
            messages.Add(Test, (_, _) => { laterCalls++; return 5; });
            Check(SendMessage(window, Test, 0, 0) == 5 && calls == 2 && laterCalls == 1 && reachedBelow == 0);
            Check(SendMessage(window, Test, 7, 9) == 1 && calls == 3 && laterCalls == 1);
            Console.WriteLine("PASS A handler that returns null lets a later handler of the same message answer");

            Check(SendMessage(window, Other, 0, 0) == 0 && reachedBelow == 1);
            Console.WriteLine("PASS A message with no handler reaches the window's own procedure untouched");

            var afterThrow = 0;
            messages.Add(Throwing, (_, _) => throw new InvalidOperationException("handler failed"));
            messages.Add(Throwing, (_, _) => { afterThrow++; return null; });
            Check(SendMessage(window, Throwing, 0, 0) == 0 && afterThrow == 1 && reachedBelow == 2);
            Console.WriteLine("PASS A handler that throws is contained: the next handler and then Windows still see the message");

            messages.Remove(Test);
            Check(SendMessage(window, Test, 7, 9) == 0 && calls == 3 && laterCalls == 1 && reachedBelow == 3);
            Console.WriteLine("PASS A removed message is no longer handled and reaches Windows");

            var afterDispose = 0;
            messages.Add(Other, (_, _) => { afterDispose++; return 3; });
            Check(SendMessage(window, Other, 0, 0) == 3 && afterDispose == 1);
            messages.Dispose();
            Check(SendMessage(window, Other, 0, 0) == 0 && afterDispose == 1 && reachedBelow == 4);
            messages.Dispose();
            Console.WriteLine("PASS Disposing takes the subclass off the window, and its handlers are no longer called");
        }
        finally
        {
            messages?.Dispose();
            RemoveWindowSubclass(window, below, 99);
            DestroyWindow(window);
            GC.KeepAlive(below);
        }
    }

    // Which start is a background one is LaunchPlanChecks'; here, that the words it reads are no command and no file.
    private static void Background()
    {
        Check(LaunchCommand.BackgroundArgument == "--background");
        Check(LaunchCommand.Parse(["--restored"]) is null && LaunchCommand.Parse(["--restored-front"]) is null);
        Check(ShareRequest.Parse(["--restored"], "MessageLink.exe") is null && ShareRequest.Parse(["--restored-front"], "MessageLink.exe") is null);
        Console.WriteLine("PASS An update's restart with the window open is its own exact argument, never a command or a file");

        Check(LaunchCommand.Parse(["--background"]) is null && LaunchCommand.Parse(["app.exe", "--background"]) is null);
        Check(LaunchCommand.Parse(["--new-chat"]) is { Action: LaunchAction.NewChat, ChatId: null });
        Check(LaunchCommand.Parse(["--search"]) is { Action: LaunchAction.Search, ChatId: null });
        Check(LaunchCommand.Parse([LaunchCommand.OpenChatArgument("google-direct:7")]) is { Action: LaunchAction.OpenChat, ChatId: "google-direct:7" });
        Check(LaunchCommand.Parse(["app.exe", "--background", "--open-chat=messenger:5"]) is { Action: LaunchAction.OpenChat, ChatId: "messenger:5" });
        Check(LaunchCommand.Parse(["--settings"]) is null && LaunchCommand.Parse(["--unread"]) is null && LaunchCommand.Parse(["app.exe", "--open-chat="]) is null);
        // Appended, so the three parsed actions keep their values.
        Check((int)LaunchAction.NewChat == 0 && (int)LaunchAction.Search == 1 && (int)LaunchAction.OpenChat == 2 &&
            (int)LaunchAction.Settings == 3 && (int)LaunchAction.Unread == 4);
        Console.WriteLine("PASS --background is not a command, and every existing argument parses as it did; Settings and Unread have no argument");
    }

    private static void FirstShow()
    {
        Check(FirstShowPlan.For(everShown: false, heldForLaunch: false) == FirstShowStep.PrepareThenShow);
        Check(FirstShowPlan.For(everShown: true, heldForLaunch: false) == FirstShowStep.ShowNow);
        Check(FirstShowPlan.For(everShown: false, heldForLaunch: true) == FirstShowStep.ShowAfterReveal);
        Check(FirstShowPlan.For(everShown: true, heldForLaunch: true) == FirstShowStep.ShowAfterReveal);
        Check(FirstShowPlan.HoldFor("notification") == FirstShowPlan.NotificationHold && FirstShowPlan.NotificationHold < FirstShowPlan.MaximumHold);
        Check(FirstShowPlan.HoldFor("tray") == FirstShowPlan.MaximumHold);
        Console.WriteLine("PASS A window still drawing is shown by its reveal, one seen before at once, and one never shown only once prepared");

        foreach (var origin in new[] { "tray", "hotkey", "redirect", "jumplist", "launch" })
            Check(FirstShowPlan.OpensFirstConversation(origin, hasTarget: false) && !FirstShowPlan.OpensFirstConversation(origin, hasTarget: true));
        foreach (var origin in new[] { "notification", "console" })
            Check(!FirstShowPlan.OpensFirstConversation(origin, hasTarget: false) && !FirstShowPlan.OpensFirstConversation(origin, hasTarget: true));
        Console.WriteLine("PASS A background window's first show opens the top conversation only when asked with no target, never for a notification click or the console");
    }

    private static void Check(bool value) { if (!value) throw new Exception("Shell foundation assertion failed"); }

    private const uint Test = 0x8123, Other = 0x8124, Throwing = 0x8125;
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
