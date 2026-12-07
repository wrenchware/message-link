using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Send later in the production view: a scheduled message is drawn after everything sent, with its time and Send now, Edit
// and Cancel inside its footer; Send now sends it once and the row keeps its height; Edit puts the words back in the box.
// Everything goes to a generated backend. Picture saved beside the exe: scheduled-send.png.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseScheduledSendAsync()
    {
        await ScheduledSendSceneAsync(25, 0, 0);
        await ScheduledSendSceneAsync(25, -1, 0);
        await ScheduledSendSceneAsync(0, 0, 0);
        await ScheduledSendSceneAsync(25, 0, 30);
        report.AppendLine("PASS Send later: Send now keeps the row's height with recent, older, empty and long-gap history; Edit returns its words without sending");
    }

    private async Task ScheduledSendSceneAsync(int historyRows, int historyDays, int extraGapMinutes)
    {
        var root = ProbeRoot;
        // Keep the recent-history scene within today even just after midnight; the older/empty scenes separately
        // require date and time headers to stay in place when the schedule becomes a send of now.
        var backend = new PhotoSendBackend(stayInDay: true, historyRows: historyRows, historyDays: historyDays, extraGapMinutes: extraGapMinutes);
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        // Made as the window's composed client makes Send later (SendLater), with no store or server: everything lives only in this scene.
        using var sendLater = new MessageLink.Client.SendLater(outbox, backend, backend, dispatcher: new UiDispatcher());
        var scheduled = sendLater.Scheduled;
        using var composer = new ComposerViewModel(backend, outbox, backend, scheduledSends: scheduled) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers).AddSingleton(scheduled)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        history.AttachScheduled(scheduled);
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens) { Width = 620, Height = 580 };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await history.OpenAsync(backend.Chat);
            await transfers.SelectAsync(backend.Chat.Id); transfers.SetLive(true);
            await WaitPhotoSendAsync(() => composer.IsReady && composer.ChatId == backend.Chat.Id);
            await Task.Delay(450); view.UpdateLayout();
            var scene = new SendScene(view, history, composer, transfers, outbox, backend);

            await TypeAsync(scene, "Generated message for later");
            Check(composer.CanSchedule && await composer.ScheduleAsync(new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(12))), "The composer did not schedule its text.");
            await Task.Delay(400); view.UpdateLayout();
            var row = history.Messages.Last();
            var dateBefore = row.ShowDate;
            var headerBefore = row.ShowHeader;
            Check(row.IsScheduled && composer.Text == "" && backend.TextSubmissions == 0,
                "The scheduled message was not drawn last, stayed in the box, or was sent.");
            var bubble = view.BubbleFor(row) ?? throw new InvalidOperationException("The scheduled message has no bubble.");
            var links = (FrameworkElement)bubble.FindName("ScheduledActions");
            Check(links.Visibility == Visibility.Visible && links.ActualHeight is > 0 and <= 20, $"Send now, Edit and Cancel are {links.Visibility}, {links.ActualHeight:0.#} px tall.");
            var list = (ListView)view.FindName("MessageList");
            var container = (FrameworkElement)list.ContainerFromItem(row);
            var scheduledHeight = container.ActualHeight;
            var beforeParts = bubble.ProbeSlackParts;
            await SaveRecoveryAsync(view, "scheduled-send.png");

            Check(await scheduled.SendNowAsync(row.Message.Id), "Send now was refused.");
            await Task.Delay(500); view.UpdateLayout();
            var sentBubble = view.BubbleFor(row) ?? throw new InvalidOperationException("The sent message has no bubble.");
            var sentContainer = (FrameworkElement)list.ContainerFromItem(row);
            var sentLinks = (FrameworkElement)sentBubble.FindName("ScheduledActions");
            Check(backend.TextSubmissions == 1 && !row.IsScheduled && row.ShowDate == dateBefore && row.ShowHeader == headerBefore && sentLinks.Visibility == Visibility.Collapsed,
                "Send now did not send once with the same headers, or the row stayed scheduled.");
            Check(ReferenceEquals(sentBubble.DataContext, row), "The sent bubble draws a different row.");
            Check(Math.Abs(sentContainer.ActualHeight - scheduledHeight) < 1,
                $"The row changed from {scheduledHeight:0.#} to {sentContainer.ActualHeight:0.#} px as it started sending (rows={historyRows}, days={historyDays}, gap={extraGapMinutes}). Before: {beforeParts}; after: {sentBubble.ProbeSlackParts}");

            await TypeAsync(scene, "Generated message edited back");
            Check(await composer.ScheduleAsync(DateTimeOffset.Now.AddHours(2)), "The second message was not scheduled.");
            await Task.Delay(300); view.UpdateLayout();
            var second = history.Messages.Last();
            Check(second.IsScheduled && await composer.EditScheduledAsync(second.Message.Id) is not null, "Edit did not take the scheduled message back.");
            await Task.Delay(300); view.UpdateLayout();
            Check(composer.Text == "Generated message edited back" && history.Messages.All(message => message.Message.Id != second.Message.Id) &&
                backend.TextSubmissions == 1, "Edit left the row, did not put the words back, or the message was sent.");
        }
        finally { view.Close(); root.Children.Clear(); }
    }
}
