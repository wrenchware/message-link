namespace MessageLink.Presentation.Services;

// What is handed to Message Link from outside it. Windows' Share sheet hands over files, a web link, text or a picture
// (the package's Share Target, read by the app's ShareSheet into a SheetContent). Explorer's Send to → Message Link runs
// the shortcut SendToShortcut keeps in the user's SendTo folder, which adds --share before the paths. Files dropped on
// MessageLink.exe or a shortcut to it arrive as the paths alone. Nothing here sends: a share ends staged in the composer
// of a conversation the user picks, and the user presses Send.
public sealed record ShareRequest(IReadOnlyList<string> Paths)
{
    public const string Argument = "--share";
    // More than any share could stage; the rest are counted, not kept, so a huge selection is refused as too many.
    public const int KeptPaths = 64;

    // How many paths arrived, kept or not.
    public int Offered { get; init; }
    // From the Share sheet: web links and typed text, which go into the message box after any files, links first.
    public IReadOnlyList<string> Links { get; init; } = [];
    public string? Text { get; init; }
    // Share sheet items that couldn't be read into a file, and those too large to copy.
    public int Unreadable { get; init; }
    public int Oversized { get; init; }

    // What the Share sheet handed over. Files come as they are; a picture with no file behind it only when no files came
    // with it, since an app that shares both is sharing the same picture twice. Text that only repeats the link is left
    // out, and text that is nothing but a web address counts as the link.
    public static ShareRequest FromSheet(SheetContent content)
    {
        if (content.Failed) return new([]) { Unreadable = 1 };
        IReadOnlyList<string> paths = content.Items.Count > 0
            ? [.. content.Items.Where(item => item.Path is not null).Select(item => item.Path!)]
            : content.Picture is { } picture ? [picture] : [];
        var links = new List<string>();
        if (!string.IsNullOrWhiteSpace(content.WebLink)) links.Add(content.WebLink.Trim());
        var text = content.Text?.Trim();
        if (text is { Length: > 0 } && links.Count == 0 && !text.Any(char.IsWhiteSpace) && ShareInspection.WebAddress(text) is not null)
            (links, text) = ([text], null);
        if (text is { Length: 0 } || text is not null && links.Contains(text)) text = null;
        return new(paths)
        {
            Offered = content.Items.Count > 0 ? content.Items.Count : paths.Count,
            Links = links,
            Text = text,
            Unreadable = content.Items.Count(item => item.Path is null && !item.Oversized),
            Oversized = content.Items.Count(item => item.Oversized),
        };
    }

    // Arguments without the program's own path (Environment.GetCommandLineArgs().Skip(1)). A path naming this program is
    // never a share: a launch passed on to a relaunch carries the program's path at its head (Program.StartAgain).
    public static ShareRequest? Parse(IEnumerable<string> arguments, string programFileName)
    {
        var shared = false;
        var paths = new List<string>();
        var offered = 0;
        foreach (var raw in arguments)
        {
            var argument = raw?.Trim().Trim('"') ?? "";
            if (argument.Length == 0) continue;
            if (argument == Argument) { shared = true; continue; }
            // Every other launch argument is a flag (--open-chat=…, --background, ----AppNotificationActivated:, -Embedding).
            if (argument.StartsWith('-')) continue;
            if (IsProgram(argument, programFileName)) continue;
            // Explorer hands over full paths. Anything else after --share is kept so that it is refused as not found,
            // rather than read relative to whichever folder this process happened to start in.
            if (!shared && !Path.IsPathFullyQualified(argument)) continue;
            offered++;
            if (paths.Count < KeptPaths && !paths.Contains(argument, StringComparer.OrdinalIgnoreCase)) paths.Add(argument);
        }
        return paths.Count == 0 ? null : new ShareRequest(paths) { Offered = offered };
    }

    // A whole command line, as a redirected launch carries it, with or without the program's path at its head.
    public static ShareRequest? ParseCommandLine(string? commandLine, string programFileName)
        => commandLine is null ? null : Parse(Split(commandLine), programFileName);

    private static bool IsProgram(string argument, string programFileName)
    {
        try { return programFileName.Length > 0 && string.Equals(Path.GetFileName(argument), programFileName, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    // Windows' own rules for splitting a command line into arguments (those GetCommandLineArgs uses): whitespace separates
    // arguments outside quotes; 2n backslashes before a quote are n backslashes and the quote opens or closes; 2n+1 are n
    // backslashes and a literal quote; backslashes anywhere else are themselves; a doubled quote inside quotes is one quote.
    public static IReadOnlyList<string> Split(string commandLine)
    {
        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var started = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var run = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { run++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', run / 2);
                    if (run % 2 == 1) current.Append('"');
                    else { quoted = !quoted; }
                }
                else { current.Append('\\', run); i--; }
                started = true;
                continue;
            }
            if (c == '"')
            {
                if (quoted && i + 1 < commandLine.Length && commandLine[i + 1] == '"') { current.Append('"'); i++; }
                else quoted = !quoted;
                started = true;
                continue;
            }
            if (!quoted && (c == ' ' || c == '\t' || c == '\r' || c == '\n'))
            {
                if (started) { arguments.Add(current.ToString()); current.Clear(); started = false; }
                continue;
            }
            current.Append(c);
            started = true;
        }
        if (started) arguments.Add(current.ToString());
        return arguments;
    }
}

// What Windows' Share sheet handed over, as the app read it (ShareSheet): each storage item's file path (its own, or a
// copy under ShareStaging when it had none; null when that failed or it was too large to copy), the web link, the text,
// and the path a picture with no file behind it was saved to. Failed: the read itself failed or ran out of time.
public sealed record SheetContent(IReadOnlyList<SheetItem> Items, string? WebLink = null, string? Text = null, string? Picture = null)
{
    public bool Failed { get; init; }
    public static SheetContent Unread { get; } = new([]) { Failed = true };

    // A shared picture with no file behind it (a Snipping Tool capture) is attached under this name, in local time. The
    // other person may see it.
    public static string PictureName(DateTime local) =>
        "Screenshot " + local.ToString("yyyy-MM-dd HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".png";
}

public sealed record SheetItem(string? Path, bool Oversized = false);

// Where the Share sheet's items without a path, and its pictures, are copied: a new folder for each share under the data
// root's Shared folder. Folders older than a day are removed as each share from the sheet is read (Sweep), whether or not it
// needs a folder; nothing is written anywhere else.
public static class ShareStaging
{
    public const string FolderName = "Shared";
    public static readonly TimeSpan Kept = TimeSpan.FromDays(1);

    public static void Sweep(string dataRoot, DateTime utcNow)
    {
        var root = Path.Combine(dataRoot, FolderName);
        if (!Directory.Exists(root)) return;
        foreach (var old in Directory.EnumerateDirectories(root))
        {
            try { if (Directory.GetCreationTimeUtc(old) < utcNow - Kept) Directory.Delete(old, recursive: true); }
            catch (Exception) { }
        }
    }

    public static string Prepare(string dataRoot) =>
        Directory.CreateDirectory(Path.Combine(dataRoot, FolderName, Guid.NewGuid().ToString("N"))).FullName;
}

public enum SharedKind { Photo, File, Link, Text }

// One part of a share as it will be staged: a photo or other file attached as it is, a web address (from an internet
// shortcut (.url) or the Share sheet), or the Share sheet's text. Links and text go into the composer as typed words.
public sealed record SharedItem(SharedKind Kind, string? Path, string? Text = null);

// What a share holds once looked at, or why it cannot be staged at all. Refusal is shown to the user as it is; Reason is a
// fixed word for the log. A share is staged whole or not at all.
public sealed record ShareCheck(IReadOnlyList<SharedItem> Items, string? Refusal = null, string Reason = "")
{
    public int Photos => Items.Count(item => item.Kind == SharedKind.Photo);
    public int Files => Items.Count(item => item.Kind == SharedKind.File);
    public int Links => Items.Count(item => item.Kind == SharedKind.Link);
    public int Texts => Items.Count(item => item.Kind == SharedKind.Text);
    public IReadOnlyList<string> AttachmentPaths => [.. Items.Where(item => item.Kind is SharedKind.Photo or SharedKind.File).Select(item => item.Path!)];
    // The links, each on a line of its own, then the text (Inspect adds it last).
    public string? Text => Links + Texts == 0 ? null
        : string.Join("\r", Items.Where(item => item.Kind is SharedKind.Link or SharedKind.Text).Select(item => item.Text));

    // "2 photos and 1 link", "1 link and the text", "The text", for the conversation picker.
    public string Describe()
    {
        var parts = new List<string>();
        if (Photos > 0) parts.Add(Photos == 1 ? "1 photo" : $"{Photos} photos");
        if (Files > 0) parts.Add(Files == 1 ? "1 file" : $"{Files} files");
        if (Links > 0) parts.Add(Links == 1 ? "1 link" : $"{Links} links");
        if (Texts > 0) parts.Add("the text");
        var described = parts.Count switch { 0 => "", 1 => parts[0], _ => string.Join(", ", parts[..^1]) + " and " + parts[^1] };
        return described.Length == 0 ? "" : char.ToUpperInvariant(described[0]) + described[1..];
    }

    // "photos=2 files=0 links=1 text=0" and the refusal's word: counts and kinds only, never a name or a path.
    public string LogFields => $"photos={Photos} files={Files} links={Links} text={Texts}" + (Refusal is null ? "" : $" refused={Reason}");
}

// Looks at each shared path on disk, off the interface thread. The limits are the composer's own (AttachmentBatchRules):
// up to ten photos together, or one other file, each under 50 MB (Hermes, which takes 100 MB, is
// never a share's target: ForwardContent.IsTarget). Kinds are told here by extension so that a share which cannot be
// staged is refused before a conversation is picked for it; staging still reads each file's real type and applies the
// same rules again, and the service's own check after that.
public static class ShareInspection
{
    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".webp", ".heic", ".heif", ".avif", ".bmp" };
    // A .url is a few lines; anything this long is not one Message Link will read.
    private const long ShortcutLimit = 64 * 1024;

    public static ShareCheck Inspect(ShareRequest request)
    {
        if (request.Offered > AttachmentBatchRules.ItemLimit || request.Paths.Count > AttachmentBatchRules.ItemLimit)
            return Refuse($"Share up to {AttachmentBatchRules.ItemLimit} photos at a time.", "too_many");
        if (request.Oversized > 0) return TooLarge();
        if (request.Unreadable > 0) return Refuse("Message Link couldn't read what was shared.", "unreadable");
        var items = new List<SharedItem>();
        var sizes = new List<long>();
        foreach (var path in request.Paths)
        {
            if (!Path.IsPathFullyQualified(path)) return Missing(request);
            if (Directory.Exists(path)) return Refuse("Message Link can attach files, not folders.", "folder");
            FileInfo file;
            try { file = new FileInfo(path); } catch (Exception) { return Missing(request); }
            if (!file.Exists) return Missing(request);
            var extension = file.Extension;
            if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                return Refuse("Share the file itself rather than a shortcut to it.", "shortcut");
            if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
            {
                if (ReadLink(file) is not { } link) return Refuse("That shortcut doesn't hold a web link Message Link can add.", "link");
                items.Add(new(SharedKind.Link, path, link));
                continue;
            }
            items.Add(new(PhotoExtensions.Contains(extension) ? SharedKind.Photo : SharedKind.File, path));
            sizes.Add(file.Length);
        }
        foreach (var link in request.Links)
        {
            if (WebAddress(link) is not { } address) return Refuse("Message Link can add web links only.", "link");
            items.Add(new(SharedKind.Link, null, address));
        }
        if (request.Text is { Length: > 0 } text) items.Add(new(SharedKind.Text, null, text));
        if (items.Count == 0) return Refuse("There was nothing Message Link can add.", "empty");
        var check = new ShareCheck(items);
        if (check.Files > 1 || check.Files == 1 && check.Photos > 0)
            return Refuse("Share photos together, or one other file at a time.", "mixed");
        if (sizes.Any(size => size > AttachmentBatchRules.ServiceFileBytes)) return TooLarge();
        if (sizes.Sum() > AttachmentBatchRules.BatchBytesLimit) return Refuse("Keep the photos under 100 MB together.", "too_large");
        return check;
    }

    private static ShareCheck Missing(ShareRequest request) => Refuse(request.Paths.Count == 1
        ? "Message Link couldn't find the shared file." : "Message Link couldn't find one of the shared files.", "missing");
    private static ShareCheck TooLarge() =>
        Refuse($"Share files under {AttachmentBatchRules.Megabytes(AttachmentBatchRules.ServiceFileBytes)} each.", "too_large");
    private static ShareCheck Refuse(string text, string reason) => new([], text, reason);

    // A web address Message Link adds to a message: http or https, absolute, at most 2,048 characters. Anything else a link
    // can point at (file:, a program's own scheme, script) is not added.
    public static string? WebAddress(string value)
    {
        value = value.Trim();
        return value.Length is > 0 and <= 2048 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? value : null;
    }

    private static string? ReadLink(FileInfo file)
    {
        try { return file.Length <= ShortcutLimit ? LinkFromShortcut(File.ReadAllText(file.FullName)) : null; }
        catch (Exception) { return null; }
    }

    // The URL= line of an internet shortcut's [InternetShortcut] section, when it is a web address.
    public static string? LinkFromShortcut(string content)
    {
        var inSection = false;
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inSection = line.Equals("[InternetShortcut]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSection || !line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) continue;
            return WebAddress(line[4..]);
        }
        return null;
    }
}
