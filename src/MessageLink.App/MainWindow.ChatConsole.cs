using MessageLink.App.Services;

namespace MessageLink.App;

// The chat console is mlink, a terminal program of its own that talks to the server directly. Ctrl+`, the palette and the
// tray open it in Windows Terminal on its "Message Link" profile, or in a console window of its own where Windows Terminal or that profile is missing.
// The window holds nothing of the console: the terminal is a separate program, and closing Message Link leaves it open.
public sealed partial class MainWindow
{
    partial void InitializeChatConsole()
    {
        // The tray menu offers "Open console" only where mlink is there to open (a development build of the window alone has none beside it).
        if (TerminalLauncher.Locate(AppContext.BaseDirectory, TerminalLauncher.OverridePath()) is not null) ConsoleOpener = from => OpenChatConsole(from);
    }

    // via: shortcut | palette | tray, as the log line says it.
    internal Task OpenChatConsole(string via)
    {
        if (closed) return Task.CompletedTask;
        if (TerminalLauncher.Locate(AppContext.BaseDirectory, TerminalLauncher.OverridePath()) is not { } mlink)
        {
            AppLog.Write($"console unavailable via={via} reason=missing");
            return Task.CompletedTask;
        }
        var outcome = TerminalLauncher.Launch(mlink, AppPaths.IsIsolated);
        AppLog.Write($"console opened via={via} how={outcome}");
        return Task.CompletedTask;
    }
}
