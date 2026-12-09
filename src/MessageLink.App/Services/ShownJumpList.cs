using System.Security.Cryptography;
using System.Text;

namespace MessageLink.App.Services;

// What a copy does with the taskbar jump list Windows keeps for its program (ShownJumpList.Part): commits its own, has none,
// or removes the one an earlier build committed.
internal enum JumpListPart { Kept, None, Withdrawn }

// The taskbar jump list Windows holds (TaskbarJumpList): this run's last commit, or until one succeeds, the last run's,
// kept across runs for two things. A launch does not commit the same list again: the commit is shell COM on the
// interface thread, 60-90 ms just after every launch, and the list is usually what it was. And the pictures that list
// still shows are kept (JumpListIcons.Keep) while Windows refuses a new one, rather than this run's offer standing in for
// a list Windows never took. Kept as a SHA-256 of what it showed and the pictures' file names, never the words: the
// names in it are contacts' names, and this file is plain text in the data folder; the pictures are named by one-way
// tags. No WinUI types, so the contract harness links this file.
internal sealed class ShownJumpList(string path)
{
    // Line one, so a file of an earlier build (the hash alone, no pictures) reads as no list known and is committed again.
    private const string Format = "jump-list v2";
    // In place of a hash: the pictures were all removed (JumpListIcons.Clear), whatever list Windows holds.
    private const string NoList = "-";
    // The list refreshes on the interface thread; a sign-out or a reset clears the pictures from wherever it runs.
    private readonly object gate = new();
    private Shown? held;
    private bool loaded;

    private sealed record Shown(string? Hash, string[] Pictures);

    public static string Hash(string signature) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)));

    /// <summary>Whether a copy keeps a jump list. Explorer starts a row as the program and its argument alone, in
    /// Explorer's environment, so a row of a copy with a data folder of its own (MESSAGELINK_DATA_ROOT: a development
    /// copy, a probe, the welcome's sample) would start a plain copy on the default folder. Such a copy keeps none, and
    /// withdraws the list its folder records committing (an earlier build's). Windows keeps one list per taskbar
    /// identity: an unpackaged program's is its path, which a development build shares with no installed copy, while a
    /// package's copy shares the installed package's, so that one is never withdrawn. A folder with no record leaves the
    /// list alone: the welcome's sample of an installed program has a new folder and shares that program's list.</summary>
    public static JumpListPart Part(bool ownFolder, bool packaged, bool recorded) =>
        !ownFolder ? JumpListPart.Kept : !packaged && recorded ? JumpListPart.Withdrawn : JumpListPart.None;

    /// <summary>Whether this folder records a list committed, whatever it holds.</summary>
    public bool Recorded => File.Exists(path);

    /// <summary>The list was withdrawn: nothing is recorded or held from here.</summary>
    public void Forget()
    {
        lock (gate)
        {
            loaded = true;
            held = null;
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    /// <summary>Whether the list with this hash is the one Windows holds, so there is nothing to commit.</summary>
    public bool Holds(string hash) { lock (gate) return Held()?.Hash == hash; }

    /// <summary>The file names of the pictures the list Windows holds uses, or null with no list known (none saved, one
    /// of an earlier build, or a record that could not be written): that list may show any of them, so every one is kept
    /// until a commit succeeds.</summary>
    public IReadOnlyCollection<string>? Pictures { get { lock (gate) return Held()?.Pictures; } }

    /// <summary>Windows took the list with this hash, showing these pictures.</summary>
    public void Committed(string hash, IEnumerable<string> pictures) => Hold(new(hash, Names(pictures)));

    /// <summary>Every picture was removed (photos turned off, a sign-out, a reset): none is kept from here, even while
    /// Windows refuses the list drawn without them, and a commit is due whatever list it holds.</summary>
    public void PicturesCleared() => Hold(new(null, []));

    private void Hold(Shown shown)
    {
        lock (gate)
        {
            loaded = true;
            held = shown;
            if (Write(shown)) return;
            // What is on disk still names the list before, which Windows no longer holds: the next run would take its
            // pictures for the ones shown and remove these. With no record, it keeps them all until it commits.
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    private static string[] Names(IEnumerable<string> pictures) =>
        pictures.Select(Path.GetFileName).OfType<string>().Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private Shown? Held()
    {
        if (!loaded) { loaded = true; held = Read(); }
        return held;
    }

    private Shown? Read()
    {
        try
        {
            if (!File.Exists(path)) return null;
            var lines = File.ReadAllLines(path);
            if (lines.Length < 2 || lines[0] != Format || !lines[2..].All(IsPictureName)) return null;
            return lines[1] switch
            {
                NoList when lines.Length == 2 => new(null, []),
                { Length: 64 } hash when hash.All(char.IsAsciiHexDigitUpper) => new(hash, lines[2..]),
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    // JumpListIcons' names: a 24-digit tag of the conversation, a 12-digit one of the picture. Anything else (a path, a
    // name) is not one this wrote.
    private static bool IsPictureName(string name) =>
        name.Length == 41 && name[24] == '-' && name.EndsWith(".ico", StringComparison.Ordinal) &&
        name[..24].All(char.IsAsciiHexDigitLower) && name[25..37].All(char.IsAsciiHexDigitLower);

    // Whole or not at all: a half-written file reads as none, and the next launch commits the list again.
    private bool Write(Shown shown)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllLines(temporary, [Format, shown.Hash ?? NoList, .. shown.Pictures]);
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception) { return false; }
    }
}
