using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// A history shorter than the pane sits at its bottom, as in other messaging apps: its newest row
// is as far above the composer as a full history's, the space is above its first row, and a message sent into it pushes
// the earlier rows up. Everything goes to a generated backend. Picture saved beside the exe: short-history.png.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseShortHistoryAsync()
    {
        var full = 0.0;
        await WithSendSceneAsync(ProbeRoot, new PhotoSendBackend(stayInDay: true, historyRows: 25), scene =>
        {
            full = Placement(scene).NewestGap;
            return Task.CompletedTask;
        });
        await WithSendSceneAsync(ProbeRoot, new PhotoSendBackend(stayInDay: true, historyRows: 3), async scene =>
        {
            var (view, history, _, _, _, backend) = scene;
            var before = Placement(scene);
            await SaveRecoveryAsync(view, "short-history.png");
            Check(Math.Abs(before.NewestGap - full) < 1,
                $"A short history's newest row is {before.NewestGap:0.#} px above the composer, a full one's {full:0.#} px.");
            Check(before.FirstTop > 60, $"A short history's first row starts {before.FirstTop:0.#} px from the pane's top, not below the space above it.");

            await TypeAsync(scene, "Generated message into a short history");
            var rows = history.Messages.Count;
            await view.ProbeSendAsync();
            await WaitPhotoSendAsync(() => backend.TextSubmissions == 1 && history.Messages.Count == rows + 1);
            await Task.Delay(600); view.UpdateLayout();
            var after = Placement(scene);
            Check(Math.Abs(after.NewestGap - full) < 1, $"After a send the newest row is {after.NewestGap:0.#} px above the composer, not {full:0.#} px.");
            Check(after.FirstTop < before.FirstTop - 10, $"A send moved the first row from {before.FirstTop:0.#} to {after.FirstTop:0.#} px rather than up.");
        });
        report.AppendLine($"PASS A short history sits at the bottom with the space above it ({full:0.#} px under its newest row, as a full one), and a send pushes it up");
    }

    // Where the first row starts below the history's top, and how far the newest row ends above the history's bottom (the composer).
    private static (double FirstTop, double NewestGap) Placement(SendScene scene)
    {
        var list = (ListView)scene.View.FindName("MessageList");
        list.UpdateLayout();
        FrameworkElement Row(MessageItemViewModel row) => list.ContainerFromItem(row) as FrameworkElement
            ?? throw new InvalidOperationException("A history row has no container.");
        double Top(FrameworkElement row) => row.TransformToVisual(list).TransformPoint(default).Y;
        var newest = Row(scene.History.Messages[^1]);
        var first = list.ContainerFromItem(scene.History.Messages[0]) is FrameworkElement shown ? Top(shown) : double.NaN;
        return (first, list.ActualHeight - Top(newest) - newest.ActualHeight);
    }
}
