using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

// The windows and their views reach the application through its ports alone: the parts of its container through
// App.Ports (WindowPorts), what the application itself does through App.Current, and App.xaml's resources through
// ThemeResources. Application.Current, cast to App at each use, is read in App.xaml.cs and ThemeResources.cs and
// nowhere else, so a part the windows need is added to the ports, where its absence in the sample and the probes is
// said. The sign-in windows are the exception the other way: they run for the server page in a process of its own
// (ServerAuthenticationApp), where there is no App, so they reach neither App.Ports nor App.Current.
internal static class WindowPortChecks
{
    private static readonly string[] Reaching = ["App.xaml.cs", "ThemeResources.cs"];
    private static readonly string[] SignIn = ["ServerAuthenticationApp.cs", "GoogleSignInWindow.cs", "GoogleVoiceSignInWindow.cs", "MessengerSignInWindow.cs", "InstagramSignInWindow.cs"];

    public static void Run()
    {
        var app = Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.App");
        var built = new[] { Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar };
        var sources = Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories)
            .Where(path => !built.Any(folder => path.Contains(folder, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(path => path, path => Regex.Replace(File.ReadAllText(path), "//[^\\r\\n]*", ""));
        var found = sources.Where(source => !Reaching.Contains(Path.GetFileName(source.Key)) && Regex.IsMatch(source.Value, @"\bApplication\s*\.\s*Current\b"))
            .Select(source => Path.GetFileName(source.Key)).ToList();
        Check(found.Count == 0, "reached through Application.Current: " + string.Join(", ", found));
        var signIn = sources.Where(source => SignIn.Contains(Path.GetFileName(source.Key))).ToList();
        Check(signIn.Count == SignIn.Length, "a sign-in window's file is not where the check looks");
        var reaching = signIn.Where(source => Regex.IsMatch(source.Value, @"\bApp\s*\.\s*(Ports|Current)\b")).Select(source => Path.GetFileName(source.Key)).ToList();
        Check(reaching.Count == 0, "a sign-in window reaches App, which its process does not have: " + string.Join(", ", reaching));
        Console.WriteLine("PASS The windows reach the application through its ports (App.Ports, App.Current) and its resources through ThemeResources; the sign-in windows reach neither");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at WindowPortChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
