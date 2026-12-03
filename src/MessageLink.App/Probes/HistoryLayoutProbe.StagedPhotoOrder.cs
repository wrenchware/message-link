using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.Core.Services;
using Windows.Graphics.Imaging;

namespace MessageLink.App;

// Staged photos put in another order before they are sent: a drag and Alt+Arrow through the view's own paths (the
// probe cannot move a real pointer here, so it calls what the pointer and key handlers call). The tiles stay where they
// are laid out while their pictures change places, the composer keeps its size, and the order shown is the order the
// generated backend is handed, on the photo-set path and the one-by-one path. Removing after a reorder, and the caption
// with the one photo left, behave as before. Looking at the photos changes nothing. Nothing reaches an account.
internal sealed partial class HistoryLayoutProbe
{
    // Three shapes, so each photo can be told apart by its size wherever it ends up.
    private static readonly (int Width, int Height)[] StagedShapes = [(96, 160), (160, 90), (120, 120)];

    private async Task CheckStagedPhotoOrderAsync(Grid root, System.Text.StringBuilder report)
    {
        var images = new List<byte[]>();
        foreach (var (width, height) in StagedShapes) images.Add(await InstagramCardLayoutProbeChecks.MakeImageAsync(width, height));
        await WithSendSceneAsync(root, new PhotoSendBackend(), scene => CheckStagedDragAsync(scene, images, report));
        await WithSendSceneAsync(root, new PhotoSendBackend { Sequential = true }, scene => CheckStagedSequentialAsync(scene, images, report));
        await WithSendSceneAsync(root, new PhotoSendBackend { AlbumCount = 1, CaptionSupported = true },
            scene => CheckStagedRemoveAndCaptionAsync(scene, images, report));
    }

    private static async Task StageAsync(SendScene scene, IReadOnlyList<byte[]> images)
    {
        foreach (var image in images) await PasteGeneratedPhotoAsync(scene.Transfers, image);
        await Task.Delay(300); scene.View.UpdateLayout();
        Check(scene.Transfers.PhotoPreviews.Count == images.Count && scene.View.ProbeStagedTiles.Count == images.Count,
            $"Staging {images.Count} generated photos left {scene.Transfers.PhotoPreviews.Count} previews and {scene.View.ProbeStagedTiles.Count} tiles.");
    }

    private static string[] Order(SendScene scene) => scene.Transfers.PhotoPreviews.Select(preview => preview.Id).ToArray();
    private static (double?, double?)[] Shapes(SendScene scene) => scene.Transfers.PhotoPreviews.Select(preview => (preview.Width, preview.Height)).ToArray();

    // Where each tile is laid out along the strip, and how tall the composer is: neither may change while photos move.
    private static (double[] Places, double Composer) Measure(SendScene scene)
    {
        scene.View.UpdateLayout();
        var surface = (FrameworkElement)scene.View.FindName("ComposeSurface");
        // TransformToVisual includes the intentional composition slide. Check native layout slots so a frame
        // halfway through Alt+Right's animation is not mistaken for the strip rearranging its tiles.
        return (scene.View.ProbeStagedTiles.Select(tile => Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(tile).X).ToArray(), surface.ActualHeight);
    }

    private static void CheckStill(SendScene scene, IReadOnlyList<FrameworkElement> tiles, (double[] Places, double Composer) before, string when)
    {
        var now = Measure(scene);
        Check(scene.View.ProbeStagedTiles.SequenceEqual(tiles), $"{when}: the staged tiles were rebuilt rather than kept.");
        Check(now.Places.Length == before.Places.Length && now.Places.Zip(before.Places).All(pair => Math.Abs(pair.First - pair.Second) < 0.5),
            $"{when}: tiles were laid out at {string.Join(",", now.Places.Select(x => x.ToString("0.#")))}, not {string.Join(",", before.Places.Select(x => x.ToString("0.#")))}.");
        Check(Math.Abs(now.Composer - before.Composer) < 0.5, $"{when}: the composer changed from {before.Composer:0.#} to {now.Composer:0.#} px.");
    }

    private static void CheckPictures(SendScene scene, string when)
    {
        var shown = scene.View.ProbeStagedPictures;
        var wanted = scene.Transfers.PhotoPreviews.Select(preview => (ImageSource?)preview.Preview).ToArray();
        Check(shown.Count == wanted.Length && shown.Zip(wanted).All(pair => ReferenceEquals(pair.First, pair.Second)),
            $"{when}: the tiles do not show the staged photos in the draft's order.");
    }

    private static async Task<(double, double)[]> HandedShapesAsync(PhotoSendBackend backend)
    {
        var shapes = new List<(double, double)>();
        foreach (var file in backend.Handed)
        {
            await using var source = await file.OpenRead(CancellationToken.None);
            using var memory = new MemoryStream();
            await source.CopyToAsync(memory);
            memory.Position = 0;
            var decoder = await BitmapDecoder.CreateAsync(memory.AsRandomAccessStream());
            shapes.Add((decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
        }
        return shapes.ToArray();
    }

    private static string Describe(IEnumerable<(double?, double?)> shapes) => string.Join(" ", shapes.Select(shape => $"{shape.Item1}x{shape.Item2}"));

    private async Task CheckStagedDragAsync(SendScene scene, IReadOnlyList<byte[]> images, System.Text.StringBuilder report)
    {
        var (view, history, _, transfers, outbox, backend) = scene;
        await StageAsync(scene, images);
        var tiles = view.ProbeStagedTiles;
        var before = Measure(scene);
        var pitch = before.Places[1] - before.Places[0];
        Check(Math.Abs(pitch - 70) < 0.5, $"Staged tiles are {pitch:0.#} px apart, not one 64-pixel tile and its 6 pixels of spacing.");
        var start = Order(scene);
        CheckPictures(scene, "Before any move");

        // Dragging the first photo two tiles along: while it is held the other two step aside by one tile each, on
        // offsets layout never sees, and the draft keeps its order until the drop.
        Check(view.ProbeBeginStagedDrag(0, 2 * pitch + 5), "A synthetic drag of the first staged photo did not start.");
        Check(view.ProbeStagedDropIndex == 2, $"A drag two tiles along would drop at {view.ProbeStagedDropIndex}, not at the third tile.");
        var held = view.ProbeStagedShifts;
        Check(Math.Abs(held[0] - 2 * pitch) < 0.5 && Math.Abs(held[1] + pitch) < 0.5 && Math.Abs(held[2] + pitch) < 0.5,
            $"Mid-drag offsets were {string.Join(",", held.Select(x => x.ToString("0.#")))}; the held photo stops at the last tile and the others step one tile back.");
        Check(Order(scene).SequenceEqual(start), "The draft changed order before the photo was dropped.");
        CheckStill(scene, tiles, before, "Mid-drag");
        view.ProbeEndStagedDrag(commit: true);
        var dropped = new[] { start[1], start[2], start[0] };
        Check(Order(scene).SequenceEqual(dropped), "Dropping the first photo on the third tile did not put it last.");
        CheckPictures(scene, "Right after the drop");
        CheckStill(scene, tiles, before, "Right after the drop");
        Check(view.ProbeStagedShifts.All(shift => shift == 0), "Offsets were left on the tiles after the drop.");
        await Task.Delay(260);
        CheckStill(scene, tiles, before, "After the drop settled");
        report.AppendLine("PASS staged photos: a synthetic drag steps the others aside on offsets alone, and the drop moves pictures between tiles that keep their places, with the composer unchanged");

        // A drag let go of where it started, or cancelled, leaves the order alone.
        Check(view.ProbeBeginStagedDrag(2, -pitch - 10), "A synthetic drag of the last staged photo did not start.");
        view.ProbeEndStagedDrag(commit: false);
        Check(Order(scene).SequenceEqual(dropped) && view.ProbeStagedShifts.All(shift => shift == 0), "A cancelled drag changed the order or left offsets behind.");
        Check(view.ProbeBeginStagedDrag(1, pitch / 3), "A short synthetic drag did not start.");
        view.ProbeEndStagedDrag(commit: true);
        Check(Order(scene).SequenceEqual(dropped), "A drag of a third of a tile moved the photo.");
        CheckStill(scene, tiles, before, "After drags that moved nothing");

        // Alt+Right on the first tile: it trades places with the second, and focus goes with it when the probe window is in front.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window!);
        view.ProbeStagedButton(0)!.Focus(FocusState.Keyboard);
        await Task.Delay(100);
        Check(view.ProbeMoveStaged(0, 1), "Alt+Right on the first staged photo did not move it.");
        var keyed = new[] { dropped[1], dropped[0], dropped[2] };
        Check(Order(scene).SequenceEqual(keyed), "Alt+Right did not move the first photo one place right.");
        Check(!view.ProbeMoveStaged(2, 1), "Alt+Right on the last staged photo moved it.");
        CheckPictures(scene, "After Alt+Right");
        CheckStill(scene, tiles, before, "After Alt+Right");
        var focusChecked = GetForegroundWindow() == hwnd;
        if (focusChecked)
            Check(ReferenceEquals(FocusManager.GetFocusedElement(view.XamlRoot), view.ProbeStagedButton(1)), "Focus did not follow the photo Alt+Right moved.");
        var name = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(view.ProbeStagedButton(1)!);
        Check(name.EndsWith(", 2 of 3", StringComparison.Ordinal), $"The moved tile is named \"{name}\" rather than ending with its place, 2 of 3.");
        report.AppendLine($"PASS staged photos: Alt+Right moves a photo one place and names its new place{(focusChecked ? ", focus following it" : " (focus not checked: the probe window was not in front)")}");

        // Looking at them: the viewer's set is the staged photos in the order shown, and asking for it changes nothing.
        var viewing = transfers.StagedForViewing(keyed[2]);
        Check(viewing is { } set && set.Photos.Select(photo => photo.Id).SequenceEqual(keyed) && ReferenceEquals(set.Selected, set.Photos[2]) &&
            set.Photos.All(photo => photo.SourceUrl?.StartsWith("draft-media:", StringComparison.Ordinal) == true),
            "The viewer's set was not the staged photos, in the order shown, from their local bytes.");
        Check(Order(scene).SequenceEqual(keyed) && backend.Submissions == 0 && outbox.ForChat(backend.Chat.Id).Count == 0 && transfers.ShowPhotoPreview,
            "Preparing the staged photos for the viewer changed or sent the draft.");

        // Sending: one photo set, handed over in the order shown, and drawn in that order in the pending row.
        var shown = Shapes(scene);
        var sending = view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.SubmissionStarted && history.Messages.LastOrDefault()?.Message.Attachments.Count == images.Count);
        var handed = await HandedShapesAsync(backend);
        Check(handed.Select(shape => ((double?)shape.Item1, (double?)shape.Item2)).SequenceEqual(shown),
            $"The photo set was handed over as {string.Join(" ", handed.Select(shape => $"{shape.Item1}x{shape.Item2}"))}, not in the order shown ({Describe(shown)}).");
        var pending = history.Messages.Last().Message.Attachments.Select(photo => (photo.Width, photo.Height)).ToArray();
        Check(pending.SequenceEqual(shown), $"The pending photo set was drawn as {Describe(pending)}, not in the order shown ({Describe(shown)}).");
        backend.AcceptBatch(images.Count); await sending;
        report.AppendLine($"PASS staged photos: after a drag and Alt+Right the photo set reaches the backend and the pending row in the order shown ({Describe(shown)})");
    }

    // Google Messages, Google Voice, Instagram and GIFs send photo by photo: the order shown is the order they are sent.
    private static async Task CheckStagedSequentialAsync(SendScene scene, IReadOnlyList<byte[]> images, System.Text.StringBuilder report)
    {
        var (view, _, _, _, _, backend) = scene;
        await StageAsync(scene, images);
        var before = Measure(scene);
        var pitch = before.Places[1] - before.Places[0];
        Check(view.ProbeBeginStagedDrag(2, -2 * pitch), "A synthetic drag of the last staged photo did not start.");
        view.ProbeEndStagedDrag(commit: true);
        var shown = Shapes(scene);
        Check(shown.SequenceEqual(new[] { StagedShapes[2], StagedShapes[0], StagedShapes[1] }.Select(shape => ((double?)shape.Width, (double?)shape.Height))),
            $"Dragging the last photo to the front left them as {Describe(shown)}.");
        await view.ProbeSendAsync();
        var handed = await HandedShapesAsync(backend);
        Check(backend.Submissions == images.Count && handed.Select(shape => ((double?)shape.Item1, (double?)shape.Item2)).SequenceEqual(shown),
            $"Photo-by-photo sends went as {string.Join(" ", handed.Select(shape => $"{shape.Item1}x{shape.Item2}"))} in {backend.Submissions} sends, not in the order shown ({Describe(shown)}).");
        report.AppendLine($"PASS staged photos: photo-by-photo sends go in the order shown after a drag ({Describe(shown)})");
    }

    // Removing a photo after a reorder takes that photo and no other, and words written beside them become the one
    // photo's caption, exactly as without a reorder.
    private static async Task CheckStagedRemoveAndCaptionAsync(SendScene scene, IReadOnlyList<byte[]> images, System.Text.StringBuilder report)
    {
        var (view, _, composer, transfers, _, backend) = scene;
        await StageAsync(scene, images.Take(2).ToArray());
        var typed = await TypeAsync(scene, "Generated caption kept through a reorder");
        var start = Order(scene);
        Check(view.ProbeMoveStaged(1, -1), "Alt+Left on the second staged photo did not move it.");
        Check(Order(scene).SequenceEqual(new[] { start[1], start[0] }), "Alt+Left did not swap the two staged photos.");
        transfers.RemovePhoto(start[0]);
        await Task.Delay(100); view.UpdateLayout();
        Check(Order(scene).SequenceEqual(new[] { start[1] }) && view.ProbeStagedTiles.Count == 1 && composer.Text == typed,
            "Removing a photo after a reorder removed the wrong one, left a tile behind or touched the caption.");
        CheckPictures(scene, "After removing a reordered photo");
        var sending = view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.SubmissionStarted);
        var handed = await HandedShapesAsync(backend);
        Check(handed.Length == 1 && handed[0] == ((double)StagedShapes[1].Width, (double)StagedShapes[1].Height) && backend.SentCaption == typed && backend.TextSubmissions == 0,
            "The photo left after a reorder and a removal was not sent once with the composer's words as its caption.");
        backend.Available = 1;
        backend.AcceptReceipt(); await sending;
        report.AppendLine("PASS staged photos: removing after a reorder takes only that photo, and the one left is sent with its caption");
    }
}
