using MessageLink.Presentation.Services;

// What a start of MessageLink.exe asks for (LaunchPlan): one list of cases that a first launch (Program.Main,
// App.OnLaunched) and a launch redirected to the running copy (App.Redirected) both read, so the two can't disagree
// (an extra argument beside --background, a jump list Quit with nothing running). A launch can reopen and mark read
// the last conversation, so what opens it is pinned here; what the window then does is Probe-Shell.ps1's.
internal static class LaunchPlanChecks
{
    private const string Program = "MessageLink.exe";
    private const string Exe = @"C:\Users\Jo Smith\AppData\Local\Programs\Message Link\MessageLink.exe";

    public static void Run()
    {
        ToolWords();
        WindowsKinds();
        SharesAndCommands();
        BothRead();
    }

    private static LaunchPlan First(params string[] arguments) => LaunchPlan.For(arguments, Program);
    private static LaunchPlan Redirected(string? commandLine) => LaunchPlan.ForCommandLine(commandLine, Program);

    // Every tool's word, read the same by both: alone, quoted or not, with or without the program's path at its head (a
    // relaunch's, and an unquoted path with a space in it); never beside anything else, never a near spelling, never
    // inside a shared file's name.
    private static void ToolWords()
    {
        var words = new (string Word, LaunchPlan Plan)[]
        {
            (LaunchCommand.QuitArgument, new LaunchPlan.Quit()),
            (LaunchCommand.QuitFromMenuArgument, new LaunchPlan.QuitFromMenu()),
            (LaunchCommand.ManageServerArgument, new LaunchPlan.ManageServer()),
            (LaunchCommand.BackgroundArgument, new LaunchPlan.Background(BackgroundReveal.None)),
            (LaunchCommand.RestoredArgument, new LaunchPlan.Background(BackgroundReveal.Restored)),
            (LaunchCommand.RestoredFrontArgument, new LaunchPlan.Background(BackgroundReveal.RestoredFront)),
        };
        Check(words.Select(word => word.Word).SequenceEqual(["--quit", "--quit-from-menu", "--manage-server", "--background", "--restored", "--restored-front"]));
        foreach (var (word, plan) in words)
        {
            Check(First(word) == plan && First("\"" + word + "\"") == plan && First(Exe, word) == plan, word);
            Check(Redirected(word) == plan && Redirected($"\"{Exe}\" {word}") == plan && Redirected($"{Exe} {word}") == plan &&
                Redirected($"\"{Exe}\" \"{word}\"") == plan, word);
            Check(First(word, LaunchCommand.NewChatArgument) is LaunchPlan.Open { Command.Action: LaunchAction.NewChat } &&
                Redirected($"\"{Exe}\" {word} --background") is LaunchPlan.Open { Command: null }, word);
            Check(First(word + "=1") is LaunchPlan.Open { Command: null } && First(word + "x") is LaunchPlan.Open { Command: null } &&
                First(word.ToUpperInvariant()) is LaunchPlan.Open { Command: null }, word);
            var named = $@"C:\Files\a {word} b.txt";
            Check(Redirected($"\"{Exe}\" --share \"{named}\"") is LaunchPlan.Share { Request.Paths: [var path] } && path == named, word);
            Check(LaunchCommand.Parse([word]) is null && ShareRequest.Parse([word], Program) is null, word);
            // A shared file that happens to share the program's name, ahead of the word, is not the program's path.
            Check(First(ShareRequest.Argument, @"C:\Files\photo.jpg", @"C:\Files\MessageLink.exe", word) is LaunchPlan.Share { Request.Paths: [@"C:\Files\photo.jpg", ..] } &&
                First(@"C:\Files\photo.jpg", @"C:\Files\MessageLink.exe", word) is LaunchPlan.Share &&
                Redirected($"\"{Exe}\" --share C:\\Files\\photo.jpg C:\\Files\\MessageLink.exe {word}") is LaunchPlan.Share, word);
        }
        Check(Redirected($"\"{Exe}\" --quit --background") is LaunchPlan.Open { Command: null } && First(LaunchCommand.QuitServerArgument) is LaunchPlan.Open { Command: null });
        Console.WriteLine("PASS A tool's launch word is read the same at a first launch and a redirect, only as the whole command line");
    }

    private static void WindowsKinds()
    {
        // The Store package's startup task starts it with no arguments at all (PackagedStartup).
        Check(LaunchPlan.For([], Program, startupTask: true) == new LaunchPlan.Background(BackgroundReveal.None));
        Check(LaunchPlan.ForCommandLine(null, Program, startupTask: true) == new LaunchPlan.Background(BackgroundReveal.None));
        // A notification's payload comes with Windows' activation, whatever the arguments say.
        Check(LaunchPlan.For([LaunchCommand.NewChatArgument], Program, notification: true) is LaunchPlan.Notification &&
            LaunchPlan.ForCommandLine(null, Program, notification: true) is LaunchPlan.Notification);
        // Windows starting the notifications' COM server: no window, first launch or redirect.
        Check(First("----AppNotificationActivated:") is LaunchPlan.NotificationServer && First("-Embedding") is LaunchPlan.NotificationServer &&
            First("-embedding") is LaunchPlan.NotificationServer && Redirected($"\"{Exe}\" -Embedding") is LaunchPlan.NotificationServer);
        Console.WriteLine("PASS Windows' own starts (the startup task, a notification, its COM server) open no conversation");
    }

    private static void SharesAndCommands()
    {
        // Files from Send to, or dropped on the program: no first conversation opens.
        Check(First(ShareRequest.Argument, @"C:\Files\a.jpg") is LaunchPlan.Share { Request.Paths: [@"C:\Files\a.jpg"] });
        Check(First(@"C:\Files\a.jpg") is LaunchPlan.Share && Redirected($"\"{Exe}\" \"D:\\Photos from May\\b c.png\"") is LaunchPlan.Share { Request.Paths: [@"D:\Photos from May\b c.png"] });
        // The Share sheet starts it with no arguments, or reaches the running copy with none: what it handed over is the share,
        // cold or redirected, even unreadable (refused once the window shows, rather than opening the last conversation).
        var sheet = ShareRequest.FromSheet(new([], Text: "See you at 6"));
        Check(LaunchPlan.For([], Program, shareSheet: sheet) is LaunchPlan.Share { Request.Text: "See you at 6" } &&
            LaunchPlan.ForCommandLine(null, Program, shareSheet: sheet) is LaunchPlan.Share { Request: var redirected } && redirected == sheet);
        var unread = ShareRequest.FromSheet(SheetContent.Unread);
        Check(LaunchPlan.For([], Program, shareSheet: unread) is LaunchPlan.Share { Request.Unreadable: 1 } &&
            LaunchPlan.ForCommandLine($"\"{Exe}\"", Program, shareSheet: unread) is LaunchPlan.Share);
        // The jump list's commands, and nothing at all: the window, which with no command opens the last conversation.
        Check(Redirected($"\"{Exe}\" --open-chat=google-direct:42") is LaunchPlan.Open { Command: { Action: LaunchAction.OpenChat, ChatId: "google-direct:42" } });
        Check(First(LaunchCommand.OpenChatArgument("messenger:5")) is LaunchPlan.Open { Command: { Action: LaunchAction.OpenChat, ChatId: "messenger:5" } });
        Check(First(LaunchCommand.SearchArgument) is LaunchPlan.Open { Command.Action: LaunchAction.Search });
        Check(First(LaunchCommand.SignInArgument("messenger")) is LaunchPlan.Open { Command: { Action: LaunchAction.SignIn, Service: "messenger" } });
        Check(First() is LaunchPlan.Open { Command: null } && Redirected(null) is LaunchPlan.Open { Command: null } &&
            Redirected($"\"{Exe}\"") is LaunchPlan.Open { Command: null } && First("--open-chat=") is LaunchPlan.Open { Command: null });
        // A launch reaching a copy that was closing is started again with its command line, the program's path first
        // (Program.StartAgain): the same plan as the redirect it came from.
        foreach (var line in new[] { "--open-chat=messenger:5", "--background", "--manage-server", "--quit-from-menu", "" })
            Check(First([Exe, .. ShareRequest.Split(line)]) == Redirected($"\"{Exe}\" {line}"), line);
        Console.WriteLine("PASS A share opens no first conversation, a jump list command opens its own, and a relaunch reads as the redirect it was");
    }

    // The three readers read this, and keep no list of their own.
    private static void BothRead()
    {
        var program = Source("Program.cs");
        var app = Source("App.xaml.cs");
        var updates = Source("App.StoreUpdates.cs");
        Check(program.Contains("Launch = MessageLink.Presentation.Services.LaunchPlan.For(Environment.GetCommandLineArgs()[1..], ProgramFileName,", StringComparison.Ordinal) &&
            program.Contains("if (Launch is MessageLink.Presentation.Services.LaunchPlan.Quit or MessageLink.Presentation.Services.LaunchPlan.QuitFromMenu)", StringComparison.Ordinal));
        var launched = app.IndexOf("protected override void OnLaunched(", StringComparison.Ordinal);
        var redirected = app.IndexOf("private void Redirected(", StringComparison.Ordinal);
        Check(launched > 0 && app.IndexOf("switch (FirstLaunch)", launched, StringComparison.Ordinal) is var first && first > launched && first < redirected &&
            app.IndexOf("switch (LaunchPlan.ForCommandLine(arguments, Program.ProgramFileName,", redirected, StringComparison.Ordinal) > redirected);
        foreach (var source in new[] { app, updates })
            Check(!source.Contains("LaunchCommand.Parse(", StringComparison.Ordinal) && !source.Contains("ShareRequest.Parse", StringComparison.Ordinal) &&
                !source.Contains("Argument, ProgramFileName", StringComparison.Ordinal) && !source.Contains("arguments.Split(' ')", StringComparison.Ordinal));
        Check(updates.Contains("LaunchWord(Program.Launch)", StringComparison.Ordinal));
        Console.WriteLine("PASS The first launch, the redirect and the update's restart word read one launch plan");
    }

    private static string Source(string file) => File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", file));

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Launch plan assertion failed at line {line}{(what is null ? "" : " for " + what)}");
    }
}
