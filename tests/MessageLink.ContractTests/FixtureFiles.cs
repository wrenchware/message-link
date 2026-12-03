using System.Runtime.CompilerServices;

// The recorded fixtures of the client composition: what the window's container, the client's paths, the server view and
// mlink's output are, recorded from the code (Fixtures/Composition). A change whose code answers otherwise is fixed in
// its code; a file changes only for a deliberate difference.
internal static class FixtureFiles
{
    public static string Folder => Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "Composition");

    public static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    /// <summary> Holds <paramref name="actual"/> to the recorded file <paramref name="name"/>, line for line. A
    /// difference names the first lines that differ each way, and the whole of what was found when there is no file
    /// yet.
    /// </summary>
    public static void Same(string name, IReadOnlyList<string> actual, [CallerFilePath] string caller = "", [CallerLineNumber] int line = 0)
    {
        var path = Path.Combine(Folder, name);
        var where = $"{Path.GetFileName(caller)}:{line}";
        if (!File.Exists(path)) throw new Exception($"Assertion failed at {where} no fixture {name}; found:\n" + string.Join("\n", actual));
        var expected = File.ReadAllLines(path).Where(text => text.Length > 0).ToList();
        if (expected.SequenceEqual(actual, StringComparer.Ordinal)) return;
        var missing = expected.Except(actual, StringComparer.Ordinal).Take(8).ToList();
        var added = actual.Except(expected, StringComparer.Ordinal).Take(8).ToList();
        var order = missing.Count == 0 && added.Count == 0 ? " (the same lines in another order)" : "";
        throw new Exception($"Assertion failed at {where} {name} differs{order}; recorded but not found: [{string.Join(" ; ", missing)}]; found but not recorded: [{string.Join(" ; ", added)}]");
    }

    /// <summary>How a written fixture's JSON is laid out: indented, with apostrophes and accents as they are, so a
    /// person can read it.</summary>
    public static readonly System.Text.Json.JsonSerializerOptions Json =
        new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary> Holds a file the harness writes for the phone's checks to read (Fixtures/<paramref name="name"/>):
    /// written when missing or with
    /// <paramref name="writeVariable"/>=1, after a deliberate change; otherwise the PC must still write exactly what it
    /// holds, so a change on one side fails until the other has been held to it (android\Test-Protocol.ps1).
    /// </summary>
    public static void Written(string name, string text, string writeVariable, string what, [CallerFilePath] string caller = "", [CallerLineNumber] int line = 0)
    {
        text += text.EndsWith('\n') ? "" : "\n";
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", name);
        text = text.ReplaceLineEndings("\n");
        if (!File.Exists(path) || Environment.GetEnvironmentVariable(writeVariable) == "1") File.WriteAllText(path, text);
        if (File.ReadAllText(path).ReplaceLineEndings("\n") != text)
            throw new Exception($"Assertion failed at {Path.GetFileName(caller)}:{line} {what} changed: if on purpose, run with {writeVariable}=1, then android\\Test-Protocol.ps1");
    }
}
