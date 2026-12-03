// The window's composition lives in a few files that the harness cannot build (WinUI), so several suites read them as
// text. These are the pieces that are one type in more than one file: the client half of ProtocolSeams, the link it
// makes from this run's choice and the port set it fills, and the port registrations a client of the server shares with
// the rest of App.Protocol.cs. The app has no server half: the server is always another process (or the sample, which
// has none).
internal static class AppSource
{
    private static string Read(string root, string path) => File.ReadAllText(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>ProtocolSeams whole: the client half, then the link made from this run's choice
    /// (ProtocolSeams.Local.cs), and the port set it fills (ClientPorts.Over).</summary>
    public static string Seams(string root) =>
        Read(root, "src/MessageLink.App/Services/ProtocolSeams.cs") + "\n" + Read(root, "src/MessageLink.App/Services/ProtocolSeams.Local.cs") + "\n"
        + Read(root, "src/MessageLink.Client/ClientPorts.cs");

    /// <summary>The client composition: its inputs, and the composed client with every part it makes.</summary>
    public static string Client(string root) =>
        Read(root, "src/MessageLink.Client/ClientComposition.cs") + "\n" + Read(root, "src/MessageLink.Client/ComposedClient.cs");

    /// <summary>App.Protocol.cs with the list of ports a client of the server registers.</summary>
    public static string Protocol(string root) =>
        Read(root, "src/MessageLink.App/App.Protocol.cs") + "\n" + Read(root, "src/MessageLink.App/Services/ClientPortRegistrations.cs");
}
