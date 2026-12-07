using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Up in an empty composer edits your newest message in the composer: the production conversation view over a generated
// Messenger history, a backend that says the message can be edited and refuses every send, and edit and delete calls that
// are only counted. The box takes the message's text under the Editing bar with the bubble tinted; the bar's X puts the
// empty box back and submits nothing; an edit begun over a draft saves with one counted edit call and gives the draft back.
internal sealed partial class HistoryLayoutProbe
{
    private const string UpEditText = "Generated message of mine to edit";

    private async Task ExtraCaseUpEditAsync()
    {
        var root = ProbeRoot;
        var backend = new UpEditBackend(UpEditText);
        var mutations = new UpEditMutations();
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer, mutations);
        actions.SetLive(true);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(backend));
        // Never the active window as far as reading goes; it stands in for one only for the edit's own check.
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580, ProbeTreatAsActive = true };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await history.OpenAsync(backend.Chat);
            await WaitPhotoSendAsync(() => composer.IsReady && composer.ChatId == backend.Chat.Id);
            await Task.Delay(400); view.UpdateLayout();
            var box = (TextBox)view.FindName("ComposeBox");
            Check(box.Text.Length == 0, "The synthetic composer did not open empty.");

            // With words in the composer, Up is left to the text box.
            box.Text = "A draft";
            Check(!await view.ProbeUpAsync() && !composer.IsEditing && FindOpenDialog(root.XamlRoot) is null, "Up with a draft in the composer started something.");
            box.Text = "";
            await Task.Delay(100);

            box.Focus(FocusState.Keyboard);
            await Task.Delay(150);
            // A real key press only when this probe's own window is in front with the composer focused; anywhere else it
            // would reach another program, so the handler the key runs is called instead.
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window!);
            Task? direct = null;
            string how;
            if (GetForegroundWindow() == hwnd && ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), box))
            {
                keybd_event(0x26, 0, 0x1, 0);
                keybd_event(0x26, 0, 0x1 | 0x2, 0);
                how = "a real Up key press";
            }
            else { direct = view.ProbeUpAsync(); how = "the composer's Up handler (the probe window was not in front)"; }

            var clock = Stopwatch.StartNew();
            while (!composer.IsEditing && clock.ElapsedMilliseconds < 3000) await Task.Delay(25);
            if (direct is not null) await direct;
            await Task.Delay(150); view.UpdateLayout();
            var bar = (FrameworkElement)view.FindName("EditingBar");
            var target = history.Messages.Last(row => row.Message.Text == UpEditText);
            Check(composer.IsEditing && box.Text == UpEditText && bar.Visibility == Visibility.Visible, "Up did not put the message's text in the composer under the Editing bar.");
            Check(box.SelectionStart == UpEditText.Length && ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), box), "The caret was not at the end of the edit in a focused composer.");
            Check(view.BubbleFor(target)?.ProbeEditTinted == true, "The message being edited was not picked out in the history.");
            Check(FindOpenDialog(root.XamlRoot) is null && backend.MenuReads == 1 && mutations.Edits == 0, $"Starting the edit through {how} opened a dialog or asked for the wrong things (dialog {FindOpenDialog(root.XamlRoot) is not null}, menu reads {backend.MenuReads} from {string.Join(" | ", backend.MenuCallers)}, edits {mutations.Edits}).");

            // The bar's X, as the user would press it.
            new ButtonAutomationPeer((Button)view.FindName("EditingCancel")).Invoke();
            clock.Restart();
            while ((composer.IsEditing || !ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), box)) && clock.ElapsedMilliseconds < 3000) await Task.Delay(25);
            view.UpdateLayout();
            Check(!composer.IsEditing && bar.Visibility == Visibility.Collapsed && box.Text.Length == 0, "Cancel did not end the edit and give back the empty composer.");
            Check(view.BubbleFor(target)?.ProbeEditTinted != true, "The edited message stayed picked out after Cancel.");
            Check(mutations.Edits == 0 && mutations.Deletes == 0 && backend.Sends == 0 && outbox.ForChat(backend.Chat.Id).Count == 0,
                $"Cancel submitted something: edits={mutations.Edits} deletes={mutations.Deletes} sends={backend.Sends}.");

            // Edit message from the menu over a draft: the draft is set aside, the send button saves the edit with one
            // counted edit call, and the draft comes back.
            box.Text = "A draft";
            await Task.Delay(100);
            var (options, profile) = await actions.GetMenuAsync(target.Message, reuseRecent: true);
            Check(view.BeginComposerEdit(target.Message, profile, options.MaxEditLength, "probe") && box.Text == UpEditText, "Edit message did not take over a composer holding a draft.");
            box.Text = UpEditText + " (edited)";
            await Task.Delay(100);
            await view.ProbeSendAsync();
            Check(mutations.Edits == 1 && backend.Sends == 0 && outbox.ForChat(backend.Chat.Id).Count == 0, $"Saving the edit made {mutations.Edits} edit calls and {backend.Sends} sends.");
            Check(!composer.IsEditing && box.Text == "A draft", "The draft did not come back after the edit was saved.");
            report.AppendLine($"PASS Up in an empty Messenger composer edits the newest message in the composer through {how}, caret at its end and the bubble picked out; the X submits nothing; an edit over a draft saves once and gives the draft back");
        }
        finally { view.Close(); root.Children.Clear(); }
    }

    // The dialog is the open popup's child, or somewhere inside it.
    private static ContentDialog? FindOpenDialog(XamlRoot root)
    {
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is ContentDialog dialog) return dialog;
            if (popup.Child is { } child && FindDialogWithin(child) is { } nested) return nested;
        }
        return null;
        static ContentDialog? FindDialogWithin(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ContentDialog dialog) return dialog;
                if (FindDialogWithin(child) is { } found) return found;
            }
            return null;
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    private sealed class UpEditMutations : IMessageMutations
    {
        public int Edits, Deletes;
        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) { Edits++; return Task.CompletedTask; }
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) { Deletes++; return Task.CompletedTask; }
    }

    // One generated Messenger conversation whose newest message is the user's own text. Says that message can be edited;
    // counts and refuses every send, reply, reaction and typing notice.
    private sealed class UpEditBackend : IChatReader, IMessageSender, IMessageActions, IAttachmentBackend, ITypingService, IChatBackend
    {
        private readonly ChatMessage[] rows;
        public int MenuReads, Sends;
        public ChatSummary Chat { get; } = new("synthetic:up-edit", "synthetic", "Generated edit", "Messenger", "single", DateTimeOffset.UtcNow,
            0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
            [new("synthetic:person", "Generated person"), new("synthetic:me", "You", IsSelf: true)], 2);
        public UpEditBackend(string newest)
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-30);
            rows = [.. Enumerable.Range(0, 12).Select(i => new ChatMessage($"row-{i}", Chat.Id, i % 2 == 0 ? "synthetic:person" : "synthetic:me",
                i % 2 == 0 ? "Generated person" : "You", start.AddMinutes(i), i.ToString("D4"), i == 11 ? newest : "Generated history row " + i, "text",
                i % 2 == 1, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>())))];
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(rows, false, null, null));
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            rows.FirstOrDefault(row => row.Id == messageId) is { } found ? Task.FromResult(found) : throw new BackendException(BackendFailure.NotReady, $"Synthetic row is not known.");
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"Synthetic"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { MenuReads++; MenuCallers.Add(string.Join("<", new System.Diagnostics.StackTrace().GetFrames().Select(f => f.GetMethod()?.DeclaringType?.FullName ?? "").Where(n => n.StartsWith("MessageLink", StringComparison.Ordinal) && !n.Contains("UpEditBackend") && !n.Contains("MessageActionsViewModel")).Distinct().Take(3))); return Task.FromResult(new MessageActionOptions(false, [], [], CanEdit: true, MaxEditLength: 2000)); }
        public readonly List<string> MenuCallers = [];
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(false, $"Synthetic"));
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => GetPermissionAsync(chatId, cancellationToken);
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Task.FromResult(new AttachmentCaptionSupport(false, null));
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null) { Sends++; throw new NotSupportedException(); }
        public bool CanSave(MessageAttachment attachment) => false;
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Synthetic", "1", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>([]);
    }
}
