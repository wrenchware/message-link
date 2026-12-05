using System.Text.RegularExpressions;

// OperationVerdict.Failed is the server saying an operation was not done, but a few refusals that are not sends say the
// thing WAS done ("Your message was sent...", "The group was created..."), raised as SendException(false, ...) because
// the app must not offer to do it again. The outbox settles a send as refused from a Failed answer, so those sentences
// must never be reachable from a message send, reply or attachment send. This lists them and holds them to the
// directory and group files. Each must also be marked Done, which is what keeps New chat from offering the first
// message or the group again; without it the sentence would tell the person it happened while the pane let them do it
// twice.
internal static class SendExceptionSentenceChecks
{
    private static readonly Regex Refusal = new(@"SendException\(\s*false\s*,\s*(?:\$|Sentence\.Of\()?""(?<words>[^""]*)""", RegexOptions.Compiled);
    private static readonly Regex SaysDone = new(@"\b(was|were)\s+(sent|created)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static void Run()
    {
        var root = RepositoryRoot();
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", "MessageLink.Backends"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            var lines = File.ReadAllLines(file);
            for (var index = 0; index < lines.Length; index++)
                if (Refusal.Match(lines[index]) is { Success: true } match && SaysDone.IsMatch(match.Groups["words"].Value))
                {
                    found.Add(Path.GetFileName(file));
                    Check(lines[index].Contains("Done = true", StringComparison.Ordinal), Path.GetFileName(file) + " says a thing was done without marking the exception Done");
                }
        }
        // The scan must be finding something, or a changed layout would turn this into a check of nothing.
        Check(found.Count >= 3, "the scan found " + found.Count + " refusals that say a thing was done");
        var wrong = found.Where(name => !name.Contains(".Directory.", StringComparison.Ordinal) && !name.Contains(".Groups.", StringComparison.Ordinal)).ToArray();
        Check(wrong.Length == 0, "a refusal that says the thing was done is outside the directory and group files: " + string.Join(", ", wrong));

        // And the outbox, which acts on Failed, never submits through them.
        var outbox = File.ReadAllText(Path.Combine(root, "src", "MessageLink.Presentation", "Services", "Outbox.cs"));
        Check(!outbox.Contains("StartDirectWithMessageAsync", StringComparison.Ordinal) && !outbox.Contains("CreateGroupAsync", StringComparison.Ordinal),
            "the outbox reaches a directory or group operation");
        Console.WriteLine("PASS Refusals that say a first message was sent or a group was created live only in the directory and group methods, which the outbox never calls (" + found.Count + " found)");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Failed-means-not-done regression at SendExceptionSentenceChecks.cs:{line}: {what}");
    }
}
