using MessageLink.Presentation.Services;

namespace MessageLink.App;

// A share (Send to, the Share sheet), from the point the conversation has been picked: a generated photo and a web
// link (.url) in a scratch folder go through ShareHandOff into a real conversation view, as MainWindow.Share hands them
// over. The photo is staged as a drop stages it, the link joins the draft on its own line, and the generated backend is
// handed nothing. The picker itself is the Forward… dialog, which needs the main window, so it is not driven here.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseShareAsync()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messagelink-share-probe-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(folder);
        try
        {
            var photo = System.IO.Path.Combine(folder, "generated photo.png");
            await System.IO.File.WriteAllBytesAsync(photo, await InstagramCardLayoutProbeChecks.MakeImageAsync(120, 90));
            var link = System.IO.Path.Combine(folder, "generated page.url");
            await System.IO.File.WriteAllTextAsync(link, "[InternetShortcut]\r\nURL=https://example.com/shared\r\n");
            var share = ShareInspection.Inspect(ShareRequest.ParseCommandLine($"\"{Environment.ProcessPath}\" --share \"{photo}\" \"{link}\"",
                System.IO.Path.GetFileName(Environment.ProcessPath)!) ?? throw new InvalidOperationException("The generated share was not parsed."));
            Check(share.Refusal is null && share.Photos == 1 && share.Links == 1, $"The generated share was refused ({share.Reason}).");

            await WithSendSceneAsync(ProbeRoot, new PhotoSendBackend(), async scene =>
            {
                var (view, history, composer, transfers, outbox, backend) = scene;
                composer.Text = "A generated draft";
                var target = backend.Chat.Id;
                var outcome = await ShareHandOff.StageAsync(new ConversationView.ShareComposer(view, shown => history.ActiveChatId == shown), target, share, TimeProvider.System);
                await Task.Delay(300); view.UpdateLayout();
                Check(outcome == ShareOutcome.Staged, $"The share ended {outcome}, not staged.");
                Check(transfers.PhotoPreviews.Count == 1 && view.ProbeStagedTiles.Count == 1,
                    $"The shared photo left {transfers.PhotoPreviews.Count} previews and {view.ProbeStagedTiles.Count} tiles, not one.");
                Check(composer.Text == "A generated draft\rhttps://example.com/shared", "The shared link did not join the draft on a line of its own.");
                Check(backend.Submissions == 0 && backend.TextSubmissions == 0 && backend.Handed.Count == 0 && outbox.ForChat(target).Count == 0,
                    "Sharing handed something to the backend or the outbox.");
                report.AppendLine("PASS share: a photo and a link from Send to are staged in the chosen conversation's composer and nothing is sent");

                // A second share while one photo is staged: another photo joins it, as a second drop would.
                var again = await ShareHandOff.StageAsync(new ConversationView.ShareComposer(view, shown => history.ActiveChatId == shown), target,
                    ShareInspection.Inspect(new ShareRequest([photo]) { Offered = 1 }), TimeProvider.System);
                Check(again == ShareOutcome.Staged && transfers.PhotoPreviews.Count == 2 && backend.Submissions == 0,
                    $"A second shared photo ended {again} with {transfers.PhotoPreviews.Count} staged.");
                transfers.ClearPhotos();
                report.AppendLine("PASS share: a second shared photo joins the one already staged, still unsent");

                // From the Share sheet: a web link and text, typed into the message box after the draft, link first.
                composer.Text = "";
                var sheet = ShareInspection.Inspect(ShareRequest.FromSheet(new([], WebLink: "https://example.com/sheet", Text: "Generated words")));
                var typed = await ShareHandOff.StageAsync(new ConversationView.ShareComposer(view, shown => history.ActiveChatId == shown), target, sheet, TimeProvider.System);
                Check(typed == ShareOutcome.Staged && composer.Text == "https://example.com/sheet\rGenerated words" && transfers.PhotoPreviews.Count == 0,
                    $"The Share sheet's link and text ended {typed} with \"{composer.Text}\".");
                Check(backend.Submissions == 0 && backend.TextSubmissions == 0 && outbox.ForChat(target).Count == 0, "The Share sheet's text was sent.");
                composer.Text = "";
                report.AppendLine("PASS share: a link and text from the Share sheet wait in the message box, unsent");
            });
        }
        finally { try { System.IO.Directory.Delete(folder, recursive: true); } catch (Exception) { } }
    }
}
