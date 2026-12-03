using MessageLink.Presentation.Services;

internal static class StartupConversationChecks
{
    public static Task RunAsync()
    {
        var startup = new StartupConversationSelection();
        startup.InitialLoadCompleted();
        Check(startup.TakeFirst(["first"], true, false, false) is null);
        Console.WriteLine("PASS notification-only startup never selects an inbox conversation");

        startup = new(); startup.Enable();
        Check(startup.TakeFirst(["early-provider"], true, false, false) is null);
        startup.InitialLoadCompleted();
        Check(startup.TakeFirst(["pinned", "newest"], true, true, false) is null);
        Check(startup.TakeFirst(["pinned", "newest"], false, false, false) is null);
        Check(startup.TakeFirst(["pinned", "newest"], true, false, true) is null);
        Check(startup.TakeFirst(["pinned", "newest"], true, false, false) == "pinned");
        Check(startup.TakeFirst(["later-arrival"], true, false, false) is null);
        Console.WriteLine("PASS startup waits for loaded active inbox and selects its displayed order only once");

        foreach (var readyFirst in new[] { false, true })
        {
            startup = new(); startup.Enable();
            if (readyFirst) startup.InitialLoadCompleted();
            startup.Cancel(); startup.InitialLoadCompleted(); startup.Enable();
            Check(startup.TakeFirst(["first"], true, false, false) is null && !startup.Pending);
        }
        Console.WriteLine("PASS explicit conversation, search, new-chat or notification navigation cancels startup selection permanently");

        startup = new(); startup.Enable(); startup.InitialLoadCompleted();
        Check(startup.TakeFirst([], true, false, false) is null);
        Check(startup.TakeFirst(["signed-in-later"], true, false, false) is null);
        Console.WriteLine("PASS initially empty inbox keeps its empty state instead of opening later sign-in results");
        return Task.CompletedTask;
    }
    private static void Check(bool condition)
    { if (!condition) throw new InvalidOperationException("Startup conversation selection contract failed."); }
}
