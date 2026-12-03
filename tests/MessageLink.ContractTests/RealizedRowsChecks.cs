using System.Text.RegularExpressions;

// A list's ItemsPanelRoot.Children also holds recycled cards, parked out of view with the row they last showed. Read as
// the list's rows they count as drawn (the merged probe) and as extra pins in a drag (slot 6 of 4). RealizedRows.Of is
// the one read of a list's cards; this finds any other.
internal static partial class RealizedRowsChecks
{
    [GeneratedRegex(@"Children\s*\.\s*OfType\s*<\s*ListViewItem\s*>")]
    private static partial Regex RawCards();

    public static void Run()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "MessageLink.App");
        var offenders = new[] { app, Path.Combine(RepositoryRoot(), "src", "MessageLink.Client") }.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !path.EndsWith("RealizedRows.cs", StringComparison.Ordinal))
            .SelectMany(path => File.ReadLines(path).Select((text, index) => (path, text, line: index + 1)))
            .Where(entry => RawCards().IsMatch(entry.text))
            .Select(entry => $"{Path.GetRelativePath(app, entry.path)}:{entry.line}").ToArray();
        if (offenders.Length > 0)
            throw new Exception("A list's cards read from ItemsPanelRoot.Children, which includes recycled ones; use RealizedRows.Of: " + string.Join(", ", offenders));
        Console.WriteLine("PASS Lists: every read of a list's cards skips recycled ones (RealizedRows.Of)");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
