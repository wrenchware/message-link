using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Undo send in the production view: the held message is drawn at once with Undo beside its status, the row keeps its
// height when the wait ends and Undo goes, and Undo puts the words back in the box. Everything goes to a generated backend.
// Picture saved beside the exe: undo-send-held.png.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseUndoSendAsync()
    {
        var root = ProbeRoot;
        await WithSendSceneAsync(root, new PhotoSendBackend(), async scene =>
        {
            var (view, history, composer, _, outbox, backend) = scene;
            outbox.Hold = TimeSpan.FromMilliseconds(1500);
            await TypeAsync(scene, "Generated message that waits");
            var sending = view.ProbeSendAsync();
            await Task.Delay(400); view.UpdateLayout();
            var row = history.Messages.Last();
            Check(row.IsHeld && backend.TextSubmissions == 0, "The held message was not drawn as held, or reached the provider during its wait.");
            var bubble = view.BubbleFor(row) ?? throw new InvalidOperationException("The held message has no bubble.");
            var undo = (FrameworkElement)bubble.FindName("UndoSend");
            Check(undo.Visibility == Visibility.Visible && undo.ActualHeight is > 0 and <= 20, $"Undo is {undo.Visibility}, {undo.ActualHeight:0.#} px tall.");
            var list = (ListView)view.FindName("MessageList");
            var container = (FrameworkElement)list.ContainerFromItem(row);
            var heldHeight = container.ActualHeight;
            await SaveRecoveryAsync(view, "undo-send-held.png");
            await sending;
            await Task.Delay(300); view.UpdateLayout();
            Check(backend.TextSubmissions == 1 && !row.IsHeld && undo.Visibility == Visibility.Collapsed,
                "The wait ended without one send, or Undo stayed.");
            Check(Math.Abs(container.ActualHeight - heldHeight) < 1, $"The row changed from {heldHeight:0.#} to {container.ActualHeight:0.#} px when the wait ended.");

            await TypeAsync(scene, "Generated message taken back");
            var rows = history.Messages.Count;
            var undoing = view.ProbeSendAsync();
            await Task.Delay(300); view.UpdateLayout();
            Check(history.Messages.Count == rows + 1 && composer.Text == "", "The second held message was not drawn, or its words stayed in the box.");
            // By the outbox, not by position: the generated backend dates the first message's confirmed copy later than this one.
            var held = outbox.ForChat(backend.Chat.Id).Single(item => item.State == OutgoingState.Held);
            Check(history.Messages.Any(message => message.Message.Id == held.LocalId && message.IsHeld) && outbox.TryUndo(held.LocalId),
                "Undo did not take the held message back.");
            await undoing;
            await Task.Delay(300); view.UpdateLayout();
            Check(history.Messages.Count == rows && composer.Text == "Generated message taken back" && backend.TextSubmissions == 1,
                "Undo left the row, did not put the words back, or the message was sent.");
        });
        report.AppendLine("PASS Undo send: a held message shows Undo within its row's footer, keeps its row height when the wait ends and is sent once; Undo puts the words back and sends nothing (undo-send-held.png)");
    }
}
