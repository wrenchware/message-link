using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App;

// Export conversation…: the conversation as the server holds it, written as a web page or a text file where the person picks. Before anything is written a
// dialog says how many messages and which dates that is, and, when the services have older ones, offers to read them first (never Instagram's). Written from what
// the window has loaded alone, an export would come out as a few old messages from a service seldom used beside the last week of the busy one: a
// merged conversation loads its newest page from each service. Nothing is marked read and nothing is sent. The file is plain and says so in its first line;
// it is written only to the place chosen in the picker.
public sealed partial class MainWindow
{
    private bool exporting;

    /// <summary>The longest the read further back runs before it writes what it has.</summary>
    private static readonly TimeSpan ExportReadLimit = TimeSpan.FromMinutes(10);

    private sealed record ExportPart(ChatSummary Member, List<ChatMessage> Messages, bool Complete, bool MayReadOlder);

    private bool CanExport(ChatSummary chat, ConversationWindow? window) =>
        App.Ports.ExportReader is { Available: true }
        || (window?.View.History ?? History) is var shown && shown.ActiveChatId == chat.Id && shown.Messages.Count > 0;

    internal async Task ExportConversationAsync(ChatSummary chat, ConversationWindow? window)
    {
        if (exporting || closed) return;
        var history = window?.View.History ?? History;
        // The window's loaded rows are this conversation's only while it shows it; otherwise the server's copy is all there is.
        var shown = history.ActiveChatId == chat.Id;
        if (!CanExport(chat, window)) { AppLog.Write("export skipped reason=not-shown"); return; }
        exporting = true;
        Window owner = window is null ? this : window;
        var root = owner.Content.XamlRoot;
        try
        {
            // Taken now, on the UI thread: what the window had loaded when the person asked. Written only when the server cannot answer from its copy.
            // A scheduled message has not been sent, so it is not part of the conversation yet.
            var loaded = shown ? history.Messages.Where(row => !row.IsScheduled).Select(row => (row.Message, row.Sender, row.SourceNetwork)).ToArray() : [];
            var merged = shown ? history.IsMerged : MergedConversations.IsMerged(chat.Id);
            var title = string.IsNullOrWhiteSpace(chat.Title) ? "Conversation" : chat.Title.Trim();
            IReadOnlyList<ChatSummary> members = merged ? Merges.Members(chat.Id) : [chat];
            if (members.Count == 0) members = [chat];

            var clock = Stopwatch.StartNew();
            var parts = await ReadHeldAsync(members);
            if (closed) return;
            AppLog.Write($"export held parts={parts?.Count ?? 0} messages={parts?.Sum(part => part.Messages.Count) ?? 0} complete={parts?.Count(part => part.Complete) ?? 0} ms={clock.ElapsedMilliseconds}");

            var choice = await AskExportAsync(root, title, members, parts,loaded.Select(row => row.Message).ToArray());
            if (choice == ExportChoice.Cancel || closed) return;

            var picker = new FileSavePicker(owner.AppWindow.Id)
            {
                SuggestedFileName = $"{FileNameFor(title)} {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            };
            picker.FileTypeChoices.Add("Web page", [".html"]);
            picker.FileTypeChoices.Add("Text", [".txt"]);
            if (await picker.PickSaveFileAsync() is not { } chosen || string.IsNullOrEmpty(chosen.Path) || closed) return;
            var target = chosen.Path;

            var older = 0;
            if (choice == ExportChoice.ReadOlder && parts is not null)
            {
                var read = await ReadOlderAsync(root, parts);
                if (read is null) return;
                older = read.Value;
            }

            (ChatMessage Message, string Sender, string Network)[] rows;
            bool whole;
            if (parts is null) { rows = loaded; whole = false; }
            else
            {
                rows = parts.SelectMany(part => part.Messages.Select(message => (message, Who(message, part.Member, merged ? title : null), part.Member.Network))).ToArray();
                whole = parts.All(part => part.Complete);
            }
            var html = !string.Equals(Path.GetExtension(target), ".txt", StringComparison.OrdinalIgnoreCase);
            var writing = Stopwatch.StartNew();
            var written = await Task.Run(() => WriteExport(rows, merged, title, chat.Network, html, target, whole, loadedOnly: parts is null));
            AppLog.Write($"export written format={(html ? "html" : "txt")} source={(parts is null ? "loaded" : "server")} messages={written.Messages} older={older} " +
                $"days={written.Days} attachments={written.Attachments} bytes={written.Bytes} whole={whole} ms={writing.ElapsedMilliseconds} merged={merged}");
            if (!closed) await ShowExportedAsync(root, written.Messages, target);
        }
        catch (Exception failure)
        {
            AppLog.Write($"export failed reason={failure.GetType().Name}");
            if (!closed) await ShowExportDialogAsync(root, "Couldn't export the conversation", "The conversation couldn't be saved to that location.", null);
        }
        finally { exporting = false; }
    }

    // Each conversation as the server holds it, read from its copy alone (protocol 33). Null when the server cannot answer so (one below 33, the app's own
    // in-process host, a read that failed): the export then writes what the window has loaded, and says so.
    private static async Task<List<ExportPart>?> ReadHeldAsync(IReadOnlyList<ChatSummary> members)
    {
        if (App.Ports.ExportReader is not { Available: true } reader) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var parts = new List<ExportPart>();
            foreach (var member in members)
            {
                var held = await reader.ReadHeldAsync(member.Id, timeout.Token);
                parts.Add(new(member, [.. held.Messages], held.Complete, ConversationExportReader.MayReadOlder(member.Id)));
            }
            return parts;
        }
        catch (Exception failure)
        {
            AppLog.Write($"export held failed reason={failure.GetType().Name}");
            return null;
        }
    }

    private enum ExportChoice { Cancel, Held, ReadOlder }

    private static async Task<ExportChoice> AskExportAsync(XamlRoot root, string title, IReadOnlyList<ChatSummary> members, List<ExportPart>? parts,
        IReadOnlyList<ChatMessage> loaded)
    {
        var body = new StackPanel { Spacing = 12, MinWidth = 320, MaxWidth = 460 };
        body.Children.Add(new TextBlock
        {
            Text = $"{title} · {ConversationExportText.Services(parts?.Select(part => part.Member.Network) ?? members.Select(member => member.Network))}",
            Style = ThemeResources.Style("BodyStrongTextBlockStyle"), TextWrapping = TextWrapping.Wrap,
        });
        RadioButtons? options = null;
        if (parts is null)
        {
            var shown = loaded.Where(message => !message.IsHidden).ToArray();
            body.Children.Add(Wrapped(ConversationExportText.LoadedSummary(shown.Length, First(shown), Last(shown))));
        }
        else
        {
            var shown = parts.SelectMany(part => part.Messages).Where(message => !message.IsHidden).ToArray();
            var summary = ConversationExportText.Summary(shown.Length, First(shown), Last(shown));
            var described = parts.Select(part => new ConversationExportText.Part(part.Member.Network, part.Complete, part.MayReadOlder)).ToArray();
            if (ConversationExportText.ReadableServices(described).Count == 0)
            {
                body.Children.Add(Wrapped(ConversationExportText.HeldOnlyNote(described) is { } note ? $"{summary} {note}" : summary));
            }
            else
            {
                options = new RadioButtons { SelectedIndex = 0 };
                options.Items.Add(Option("Messages saved on the server", summary));
                options.Items.Add(Option("All available history", ConversationExportText.ReadOlderDetail(described)));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(options, "What to export");
                body.Children.Add(options);
            }
        }
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Export conversation", Content = body,
            PrimaryButtonText = "Export…", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return ExportChoice.Cancel;
        return options?.SelectedIndex == 1 ? ExportChoice.ReadOlder : ExportChoice.Held;

        static FrameworkElement Option(string heading, string detail)
        {
            var panel = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 8) };
            panel.Children.Add(new TextBlock { Text = heading, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Style = ThemeResources.Style("CaptionTextBlockStyle"),
                Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") });
            return panel;
        }
    }

    // Older messages from each service that has them and may be asked, one conversation after another, while a dialog counts them. Stop and export writes
    // what was read; Cancel writes nothing (null). The services keep what was read, so the next export has it at once.
    private async Task<int?> ReadOlderAsync(XamlRoot root, List<ExportPart> parts)
    {
        if (App.Ports.ExportReader is not { } reader) return 0;
        var count = new TextBlock { Text = $"{ConversationExportText.Count(0)} read.", TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 12, MinWidth = 320 };
        body.Children.Add(new ProgressBar { IsIndeterminate = true });
        body.Children.Add(count);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Reading earlier messages", Content = body,
            PrimaryButtonText = "Stop and export", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.None,
        };
        using var stop = new CancellationTokenSource(ExportReadLimit);
        using var cancel = new CancellationTokenSource();
        var before = 0;
        var progress = new Progress<int>(read => count.Text = $"{ConversationExportText.Count(before + read)} read.");
        var finished = false;
        var clock = Stopwatch.StartNew();
        async Task<int> ReadAll()
        {
            foreach (var part in parts.Where(part => !part.Complete && part.MayReadOlder).ToArray())
            {
                if (stop.IsCancellationRequested) break;
                if (part.Messages.FirstOrDefault() is not { } oldest) continue;
                var (older, complete) = await reader.ReadOlderAsync(part.Member.Id, oldest, progress, stop.Token, cancel.Token);
                var known = part.Messages.Select(message => message.Id).ToHashSet(StringComparer.Ordinal);
                part.Messages.InsertRange(0, older.Where(message => !known.Contains(message.Id)));
                parts[parts.IndexOf(part)] = part with { Complete = complete };
                before += older.Count;
            }
            return before;
        }
        var reading = ReadAll();
        _ = reading.ContinueWith(_ => DispatcherQueue.TryEnqueue(() => { finished = true; dialog.Hide(); }), TaskScheduler.Default);
        var answer = await dialog.ShowAsync();
        if (!finished && answer != ContentDialogResult.Primary)
        {
            cancel.Cancel();
            try { await reading; } catch (Exception) { }
            AppLog.Write($"export older canceled ms={clock.ElapsedMilliseconds}");
            return null;
        }
        stop.Cancel();
        try
        {
            var read = await reading;
            AppLog.Write($"export older read={read} stopped={(!finished ? 1 : 0)} ms={clock.ElapsedMilliseconds}");
            return read;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // What was read before the failure is in the parts already; the file says earlier messages aren't included.
            AppLog.Write($"export older failed reason={failure.GetType().Name} ms={clock.ElapsedMilliseconds}");
            return before;
        }
    }

    private async Task ShowExportedAsync(XamlRoot root, int messages, string target)
    {
        if (await ShowExportDialogAsync(root, "Conversation exported", $"{ConversationExportText.Count(messages)} saved to {Path.GetFileName(target)}.", "Open")
            != ContentDialogResult.Primary) return;
        // Opened by Windows with the file's own app, as Explorer would; nothing is started by this process.
        try { await Windows.System.Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(target)); }
        catch (Exception failure) { AppLog.Write($"export open failed reason={failure.GetType().Name}"); }
    }

    private static async Task<ContentDialogResult> ShowExportDialogAsync(XamlRoot root, string title, string text, string? primary)
    {
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = Wrapped(text), CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
        if (primary is not null) { dialog.PrimaryButtonText = primary; dialog.DefaultButton = ContentDialogButton.Primary; }
        try { return await dialog.ShowAsync(); }
        catch (Exception) { return ContentDialogResult.None; }
    }

    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static DateTimeOffset? First(IReadOnlyList<ChatMessage> messages) => messages.Count == 0 ? null : messages.Min(message => message.Timestamp);
    private static DateTimeOffset? Last(IReadOnlyList<ChatMessage> messages) => messages.Count == 0 ? null : messages.Max(message => message.Timestamp);

    // The name a message read from the server is written under: the person's saved name before a number. A Google Voice message carries the number it came
    // from, which would otherwise stand where the conversation shows the person's name.
    private static string Who(ChatMessage message, ChatSummary member, string? mergedTitle)
    {
        if (message.IsOutgoing) return "You";
        var participant = member.Participants.FirstOrDefault(person => person.Id == message.SenderId);
        if (Named(participant?.DisplayName)) return participant!.DisplayName;
        if (Named(message.SenderName)) return message.SenderName!;
        if (member.Type == "single")
        {
            if (Named(member.Title)) return member.Title;
            if (Named(mergedTitle)) return mergedTitle!;
        }
        return message.SenderName ?? participant?.DisplayName ?? "Unknown sender";

        static bool Named(string? name) => !string.IsNullOrWhiteSpace(name) && name.Any(char.IsLetter);
    }

    private static (int Messages, int Days, int Attachments, long Bytes) WriteExport(
        (ChatMessage Message, string Sender, string Network)[] rows, bool merged, string title, string network, bool html, string target, bool whole, bool loadedOnly)
    {
        // A photo set is drawn from one row per photo; each message is still written once.
        var byMessage = new Dictionary<ChatMessage, (string Sender, string Network)>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows) byMessage.TryAdd(row.Message, (row.Sender, row.Network));
        var zone = TimeZoneInfo.Local;
        var lines = ConversationTranscript.Lines(byMessage.Keys, message => byMessage[message].Network, merged, zone, message => byMessage[message].Sender);
        var services = merged
            ? ConversationExportText.Services(byMessage.Values.Select(value => value.Network))
            : network;
        if (string.IsNullOrWhiteSpace(services)) services = network;
        var header = ExportHeader(title, services, lines, zone, whole, loadedOnly);
        var content = html ? ConversationTranscript.ToHtml(title, header, lines, zone) : ConversationTranscript.ToText(header, lines, zone);
        // A web page names its own charset; a text file is read as UTF-8 reliably only with the byte-order mark.
        var bytes = WriteReplacing(target, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: !html));
        var shown = byMessage.Keys.Where(message => !message.IsHidden).ToArray();
        var days = shown.Select(message => TimeZoneInfo.ConvertTime(message.Timestamp, zone).Date).Distinct().Count();
        var attachments = shown.Where(message => !message.IsDeleted).Sum(message => message.Attachments.Count);
        return (lines.Count, days, attachments, bytes);
    }

    private static string ExportHeader(string title, string services, IReadOnlyList<TranscriptLine> lines, TimeZoneInfo zone, bool whole, bool loadedOnly)
    {
        var exported = ConversationExportText.Day(DateTimeOffset.Now);
        var contains = lines.Count == 0
            ? ConversationExportText.Contains(0, null, null, whole, loadedOnly)
            : ConversationExportText.Contains(lines.Count, TimeZoneInfo.ConvertTime(lines[0].At, zone), TimeZoneInfo.ConvertTime(lines[^1].At, zone), whole, loadedOnly);
        return $"{title} — {services}. Exported from Message Link on {exported}. {contains} This file is not encrypted.";
    }

    // Written beside the target under a temporary name and moved over it, so a failed write never leaves half a file in
    // the place the person chose, nor removes one that was there.
    private static long WriteReplacing(string target, string content, Encoding encoding)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(target) ?? throw new IOException("No folder."),
            ".messages-" + Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, encoding)) writer.Write(content);
            File.Move(temporary, target, overwrite: true);
            temporary = null;
            return new FileInfo(target).Length;
        }
        finally
        {
            if (temporary is not null) { try { File.Delete(temporary); } catch (Exception) { } }
        }
    }

    private static string FileNameFor(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(title.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().Trim('.');
        if (name.Length > 80) name = name[..(char.IsHighSurrogate(name[79]) ? 79 : 80)].TrimEnd();
        return name.Length == 0 ? "Conversation" : name;
    }
}
