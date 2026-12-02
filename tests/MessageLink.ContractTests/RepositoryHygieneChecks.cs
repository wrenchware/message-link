using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

// What the repository itself must never carry: a real phone number, in a comment or a test fixture. Every example
// number is a fictional one. A failure names the file and line only, never the number it found.
internal static partial class RepositoryHygieneChecks
{
    public static void Run()
    {
        Phones();
        HelperStampCoversEmbeds();
    }

    // tools\HelperStamp.ps1 hashes the kinds of file a helper compiles in, so a release refuses a helper built from
    // older source. A //go:embed of a kind missing from its list (such as Instagram's captcha .js) goes unnoticed.
    private static void HelperStampCoversEmbeds()
    {
        var root = RepositoryRoot();
        var stamp = File.ReadAllLines(Path.Combine(root, "tools", "HelperStamp.ps1")).Single(line => line.StartsWith("$compiled = ", StringComparison.Ordinal));
        var compiled = Regex.Matches(stamp, @"'(\.[a-z0-9]+)'").Select(match => match.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var folder in new[] { Path.Combine(root, "helpers"), Path.Combine(root, "third_party") })
            foreach (var file in Directory.EnumerateFiles(folder, "*.go", SearchOption.AllDirectories).Where(file => !file.EndsWith("_test.go", StringComparison.Ordinal)))
                foreach (var line in File.ReadLines(file).Where(line => line.StartsWith("//go:embed ", StringComparison.Ordinal)))
                    foreach (var pattern in line["//go:embed ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        if (Path.GetExtension(pattern) is { Length: > 0 } kind && !compiled.Contains(kind)) missing.Add($"{Path.GetRelativePath(root, file)} {kind}");
        Check(compiled.Contains(".go") && missing.Count == 0, "embedded kinds missing from HelperStamp.ps1: " + string.Join(", ", missing.Take(5)));
        Console.WriteLine("PASS Repository: the helper source stamp covers every kind of file the helpers embed");
    }

    private static void Phones()
    {
        // The two fictional forms: a 555 exchange (555-0100 to 555-0199 is reserved for fiction, and the older fakes
        // here use 555 throughout) or 555 as the area code, which no real number has.
        Check(!RealShaped("(202) 555-0147") && !RealShaped("+12025550147") && !RealShaped("+15551230000"), "fictional forms pass");
        // 777 is an unassigned area code, and the pieces are joined at run time so this file passes its own scan.
        Check(RealShaped("(777) 777-" + "7777") && RealShaped("+1777777" + "7777"), "real-shaped numbers are caught");
        // Bare digits too, the form a fixture most likely holds, with or without the country code: a scan that reads
        // only numbers written with +1 or separators misses them.
        foreach (var bare in new[] { "777777" + "7777", "1777777" + "7777" })
            Check(Phone().Matches($"Phone = \"{bare}\";") is [{ } caught] && caught.Value == bare && RealShaped(caught.Value), "a bare real-shaped number was missed");
        // Not a phone number: a run of digits inside a longer one or beside letters (an id, a hex digest), and the
        // numeric constants this source uses (2^31 for ENDSESSION_LOGOFF, the FNV-1a hash seed).
        Check(Phone().Matches("177777" + "7777777 a777777" + "7777 777777" + "7777b").Count == 0, "digits inside a longer run or an id were taken for a number");
        Check(!RealShaped(((long)int.MaxValue + 1).ToString()) && !RealShaped(0x811C9DC5u.ToString()) && !RealShaped(uint.MaxValue.ToString()) &&
            !RealShaped("202555" + "0147"), "a known constant or a fictional bare number was taken for a phone");
        var root = RepositoryRoot();
        var found = new List<string>();
        foreach (var file in TextFiles(root))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                foreach (Match match in Phone().Matches(lines[i]))
                    if (RealShaped(match.Value)) found.Add($"{Path.GetRelativePath(root, file)}:{i + 1}");
        }
        Check(found.Count == 0, "real-shaped phone numbers at " + string.Join(", ", found.Take(5)));
        Console.WriteLine("PASS Repository: no real-shaped phone number in tracked source, tests or docs");
    }

    private static bool RealShaped(string value)
    {
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 11) digits = digits[1..];
        return digits.Length == 10 && digits[..3] != "555" && digits[3..6] != "555" && !Constants.Contains(digits);
    }

    // Ten-digit numbers that are no one's phone: 2^31 and 2^32 either side of one, and the FNV-1a 32-bit seed. Written
    // so that this file holds none of them in decimal.
    private static readonly HashSet<string> Constants = new[] { (long)int.MaxValue, (long)int.MaxValue + 1, uint.MaxValue, (long)uint.MaxValue + 1, 0x811C9DC5L }
        .Select(constant => constant.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> TextFiles(string root)
    {
        // Gradle's outputs (build, .gradle, .kotlin) are Android's bin and obj: never tracked, and R8's mapping file is
        // full of numbers. The app's generated Baseline and Startup Profiles (android/app/src/main/generated, written
        // by android/baselineprofile/Profiles.ps1) are tracked but machine-made method lists, whose Kotlin-mangled
        // names carry ten-digit hashes after "$s-".
        string[] skipped = ["third_party", ".local", "artifacts", ".git", ".vs", "bin", "obj", "node_modules", ".claude", "build", ".gradle", ".kotlin", "generated"];
        string[] kinds = [".cs", ".go", ".md", ".ps1", ".xaml", ".js", ".py", ".sh", ".yml", ".txt", ".iss"];
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(folder))
                if (!skipped.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)) pending.Push(child);
            foreach (var file in Directory.EnumerateFiles(folder))
                if (kinds.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) yield return file;
        }
    }

    // With +1, with separators, or bare: ten digits, or eleven with the country code, standing alone (\b keeps out a
    // run inside a longer number or beside letters, as in an id or a digest).
    [GeneratedRegex(@"\+1[2-9]\d{2}[2-9]\d{6}|\(?\b[2-9]\d{2}\)?[ .-]?[2-9]\d{2}[ .-]\d{4}\b|\b1?[2-9]\d{2}[2-9]\d{6}\b")]
    private static partial Regex Phone();

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RepositoryHygieneChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
