using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// A photo sent with words, driven through the conversation view the way Enter drives it. The words leave the composer as
// their message is drawn, and a captioned photo is drawn as it will be confirmed, so neither the composer nor
// the row moves again afterwards. Everything is sent to a generated backend; nothing reaches an account.
internal sealed partial class HistoryLayoutProbe
{
    private sealed record SendScene(ConversationView View, ConversationViewModel History, ComposerViewModel Composer,
        AttachmentTransfers Transfers, Outbox Outbox, PhotoSendBackend Backend);

    private async Task CheckCaptionedSendsAsync(Grid root, byte[] pixels, System.Text.StringBuilder report)
    {
        report.AppendLine($"Captioned sends measured with animation effects {(Motion.Enabled ? "on" : "off")}");
        // Exercise the Messenger capability decision through the real attachment/composer flow before the layout cases.
        var encrypted = new Services.Messenger.MessengerChat("generated", "Generated", [], "", DateTimeOffset.UtcNow,
            false, false, Encrypted: true);
        foreach (var outcome in new[] { "accepted", "rejected", "unknown" })
            await WithSendSceneAsync(root, new PhotoSendBackend { AlbumCount = 1,
                CaptionSupported = Services.Messenger.MessengerModels.SupportsAttachmentCaption(encrypted) },
                scene => CheckEncryptedPhotoTextAsync(scene, pixels, report, outcome));
        foreach (var lines in new[] { 1, 3 })
            await WithSendSceneAsync(root, new PhotoSendBackend { AlbumCount = 1, CaptionSupported = true },
                scene => CheckCaptionedPhotoAsync(scene, pixels, report, lines));
        await WithSendSceneAsync(root, new PhotoSendBackend(), scene => MeasureTextSendAsync(scene, report));
        await WithSendSceneAsync(root, new PhotoSendBackend { AlbumCount = 1 }, scene => CheckSeparateTextAsync(scene, pixels, report));
        foreach (var uncertain in new[] { false, true })
            await WithSendSceneAsync(root, new PhotoSendBackend { AlbumCount = 1, CaptionSupported = true },
                scene => CheckCaptionedFailureAsync(scene, pixels, report, uncertain));
    }

    private static async Task CheckEncryptedPhotoTextAsync(SendScene scene, byte[] pixels, System.Text.StringBuilder report, string outcome)
    {
        var (view, _, composer, transfers, _, backend) = scene;
        await PasteGeneratedPhotoAsync(transfers, pixels);
        var typed = await TypeAsync(scene, "Generated text for an encrypted photo");
        var sending = view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.SubmissionStarted);
        // Out of the composer as the photo is drawn, but not submitted until the photo is accepted.
        Check(backend.SentCaption is null && composer.Text == "" && backend.TextSubmissions == 0,
            "Encrypted photo: the text was hidden in a caption, stayed in the composer, or was submitted before the attachment was accepted.");
        if (outcome == "accepted") { backend.Available = 1; backend.AcceptReceipt(); }
        else backend.FailReceipt(outcome == "unknown");
        await sending;
        Check(backend.Submissions == 1, "Encrypted photo: the attachment was retried.");
        if (outcome == "accepted")
        {
            // The drawn text is let go when the photo is accepted and submits on its own turn after that.
            await WaitPhotoSendAsync(() => backend.TextSubmissions > 0);
            Check(composer.Text == "" && backend.SentText == typed && backend.TextSubmissions == 1 && !transfers.HasPhotoDrafts,
                $"Encrypted photo: accepted attachment did not submit exactly one separate text message: box={composer.Text.Length} chars, " +
                $"sent={backend.SentText == typed}, texts={backend.TextSubmissions}, photo drafts={transfers.HasPhotoDrafts}.");
        }
        else
        {
            await WaitPhotoSendAsync(() => !scene.Outbox.ForChat(backend.Chat.Id).Any(message => message.Text == typed));
            // The separate words were never submitted, so they go back in the box; the photo leaves the draft either way,
            // and only a refused one keeps its row with Retry.
            var photoRow = scene.Outbox.ForChat(backend.Chat.Id).LastOrDefault();
            var retry = photoRow is not null && scene.Outbox.CanRetry(photoRow.LocalId);
            Check(composer.Text == typed && backend.TextSubmissions == 0 && !transfers.HasPhotoDrafts && retry == (outcome == "rejected"),
                $"Encrypted photo: {outcome} attachment sent its text, lost the unsent text, went back to the draft or got the wrong Retry: " +
                $"box={(composer.Text == typed ? "words" : $"{composer.Text.Length} chars")}, texts={backend.TextSubmissions}, " +
                $"photo drafts={transfers.HasPhotoDrafts}, row={photoRow is not null}, retry={retry}.");
        }
        report.AppendLine($"PASS Messenger encrypted photo text outcome={outcome}: no caption, one attachment, separate text only after acceptance" +
            (outcome == "rejected" ? "; refused photo on its row with Retry, words back in the box" : ""));
    }

    private async Task WithSendSceneAsync(Grid root, PhotoSendBackend backend, Func<SendScene, Task> body)
    {
        var tokens = new ColdTokens();
        using var outbox = new Outbox(backend, []);
        using var composer = new ComposerViewModel(backend, outbox, backend) { IsLive = true };
        var actions = new MessageActionsViewModel(backend, tokens, composer);
        var transfers = new AttachmentTransfers(backend, tokens, outbox, backend);
        var provider = new ServiceCollection().AddSingleton(actions).AddSingleton(transfers)
            .AddSingleton<IMediaReader>(new PhotoSendMedia()).AddSingleton<ITypingService>(backend).BuildServiceProvider();
        syntheticProviders.Add(provider); SetSyntheticServices(provider);
        using var history = new ConversationViewModel(backend, new ConversationCache()) { LinkPreviewsEnabled = false };
        history.AttachOutbox(outbox);
        using var chats = new ChatListViewModel(new InboxState(backend));
        var view = new ConversationView(history, composer, transfers, new ConnectionViewModel(backend), chats, tokens)
            { Width = 620, Height = 580 };
        root.Children.Clear(); root.Children.Add(view);
        try
        {
            await history.OpenAsync(backend.Chat);
            await transfers.SelectAsync(backend.Chat.Id); transfers.SetLive(true);
            await WaitPhotoSendAsync(() => composer.IsReady && composer.ChatId == backend.Chat.Id);
            await Task.Delay(450); view.UpdateLayout();
            await body(new(view, history, composer, transfers, outbox, backend));
        }
        finally { view.Close(); root.Children.Clear(); }
    }

    // The words as the composer holds them: a TextBox keeps its own line breaks, so the value is read back from it.
    private static async Task<string> TypeAsync(SendScene scene, string text)
    {
        scene.Composer.Text = text;
        await Task.Delay(250); scene.View.UpdateLayout();
        return scene.Composer.Text;
    }

    private static async Task CheckCaptionedPhotoAsync(SendScene scene, byte[] pixels, System.Text.StringBuilder report, int lines)
    {
        var (view, history, composer, transfers, outbox, backend) = scene;
        await PasteGeneratedPhotoAsync(transfers, pixels);
        var typed = await TypeAsync(scene, string.Join("\r", Enumerable.Range(1, lines).Select(line => $"Generated caption line {line}")));
        var rowsBefore = history.Messages.Count;
        using var watch = new SendWatch(view, history, composer, history.Messages.Last(),
            () => history.Messages.Count > rowsBefore ? history.Messages.Last() : null);
        var since = Stopwatch.GetTimestamp();
        var sending = view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.SubmissionStarted);
        await Task.Delay(600); view.UpdateLayout();
        var pending = history.Messages.Last();
        var list = (ListView)view.FindName("MessageList");
        var container = (FrameworkElement)list.ContainerFromItem(pending);
        await WaitPhotoSendAsync(() => ColdChildren<AttachmentImage>(container).Any() && ColdChildren<AttachmentImage>(container).All(ColdDecoded));
        view.UpdateLayout();
        // The reference is where the row settles. The last layout pass may have come while the pending row was still rising
        // into place (its 10 px entrance), and UpdateLayout with nothing dirty adds no pass, so read it once more now.
        watch.SampleNow();
        var baseline = watch.Layouts.Count;

        backend.Available = 1;
        backend.AcceptReceipt(); await sending;
        await WaitPhotoSendAsync(() => outbox.ForChat(backend.Chat.Id).Count == 0);
        await Task.Delay(200); view.UpdateLayout();
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, backend.Chat.Id, [backend.Ids[0]])], false, default);
        await Task.Delay(260); view.UpdateLayout();

        // (1) The composer is settled in the very layout that first holds the photo, and nothing in it moves after.
        var settled = watch.Layouts[^1];
        var first = watch.Layouts.FirstOrDefault(sample => sample.Rows > rowsBefore);
        Check(first is { Empty: true, Strip: false } && Math.Abs(first.Composer - settled.Composer) < 1,
            $"{lines}-line caption: the photo's first layout had the composer at {first?.Composer:0.#} px (settles at {settled.Composer:0.#}), empty={first?.Empty}, photo strip={first?.Strip}.");
        var after = watch.Layouts.SkipWhile(sample => sample.Rows <= rowsBefore).ToArray();
        var changes = after.Count(sample => Math.Abs(sample.Composer - settled.Composer) >= 1 || sample.SendButton != settled.SendButton ||
            Math.Abs(sample.BoxWidth - settled.BoxWidth) >= 1);
        Check(changes == 0, $"{lines}-line caption: the composer's height, send button or text width changed in {changes} layouts after the photo appeared.");
        // (2) The pending row already has the confirmed layout: caption in the bubble above, nothing moving on confirmation.
        var drawn = watch.Layouts.Where(sample => sample.RowHeight > 0 && sample.ImagesTop is not null).ToArray();
        Check(drawn.Length > 0 && drawn.All(sample => sample.Caption == "body"),
            $"{lines}-line caption: the caption was drawn as {string.Join(",", drawn.Select(sample => sample.Caption).Distinct())} rather than in the bubble above the photo.");
        var reference = watch.Layouts.Take(baseline).LastOrDefault(sample => sample.RowHeight > 0 && sample.ImagesTop is not null)
            ?? throw new InvalidOperationException($"{lines}-line caption: the pending photo row was never measured before its receipt.");
        var confirming = watch.Layouts.Skip(baseline).Where(sample => sample.RowHeight > 0 && sample.ImagesTop is not null).ToArray();
        double Drift(Func<SendWatch.Layout, double?> value) =>
            confirming.Select(sample => Math.Abs((value(sample) ?? double.NaN) - (value(reference) ?? double.NaN))).DefaultIfEmpty(0).Max();
        double row = Drift(sample => sample.RowHeight), photo = Drift(sample => sample.ImagesTop), caption = Drift(sample => sample.CaptionTop);
        Check(row < 1 && photo < 1 && caption < 1,
            $"{lines}-line caption: receipt, confirmation and echo moved the row by {row:0.#} px, the photo by {photo:0.#} px and the caption by {caption:0.#} px.");
        Check(ReferenceEquals(history.Messages.Last(), pending) && backend.SentCaption == typed && backend.Submissions == 1 && backend.TextSubmissions == 0,
            $"{lines}-line caption: confirmation replaced the row, or the caption was not sent once with its photo.");
        // (3) The row above rises once: no back and forth from the moment the photo enters until it has settled, and no frame
        // shows it already moved up before the list's glide has begun.
        var unglided = watch.UnglidedFrames(since);
        Check(unglided == 0, $"{lines}-line caption: {unglided} frames showed the rows already moved up before the list's glide began." + watch.Trace(since));
        var (reversals, frames, travel) = watch.Reversals(since);
        Check(reversals == 0, $"{lines}-line caption: the row above the photo changed direction {reversals} times over {frames} frames ({travel:0} px of travel)." + watch.Trace(since));
        report.AppendLine($"PASS {lines}-line captioned photo: composer settles at {settled.Composer:0} px in the photo's first layout; row/photo/caption drift " +
            $"{row:0.#}/{photo:0.#}/{caption:0.#} px through receipt, confirmation and echo; caption in the bubble; prior row reversals {reversals} over {frames} frames ({travel:0} px)");
    }

    // Google Messages and Instagram take no caption: the text follows as its own message once the photo has a receipt. It
    // leaves the composer and is drawn under the photo when Send is pressed; left in the box through the upload, it would
    // be typed onto and kept as a draft of words already sent.
    private static async Task CheckSeparateTextAsync(SendScene scene, byte[] pixels, System.Text.StringBuilder report)
    {
        var (view, history, composer, transfers, _, backend) = scene;
        await PasteGeneratedPhotoAsync(transfers, pixels);
        var typed = await TypeAsync(scene, "Generated text sent after its photo");
        var rowsBefore = history.Messages.Count;
        using var watch = new SendWatch(view, history, composer, history.Messages.Last(), () => null);
        var sending = view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.SubmissionStarted);
        await Task.Delay(450); view.UpdateLayout();
        Check(composer.Text == "" && backend.TextSubmissions == 0 && history.Messages.Count == rowsBefore + 2 && history.Messages[^1].Message.Text == typed,
            "Separate text: the words stayed in the composer, were not drawn under the photo, or were sent before the photo had a receipt.");
        // An ordinary text send empties the composer one layout before its bubble is drawn (the CONTROL line reports it),
        // and the text's fly covers that. This path must match it: never the words in both places, and a hand-off no
        // longer than that. A strict same-layout rule would be stricter than any text send.
        var first = watch.Layouts.FirstOrDefault(sample => sample.Rows > rowsBefore + 1);
        var gap = watch.Layouts.Count(sample => sample.Rows == rowsBefore + 1 && sample.Empty);
        Check(first is { Empty: true } && !watch.Layouts.Any(sample => sample.Rows > rowsBefore + 1 && !sample.Empty) && gap <= 2,
            $"Separate text: the words were in the composer and the bubble at once, or left the composer {gap} layouts before their bubble.");
        // The user's next words, typed while the photo is still going: theirs to keep, and never sent with the first.
        var next = await TypeAsync(scene, "Generated words typed while the photo uploads");
        watch.Follow(history.Messages[^2]);
        var since = Stopwatch.GetTimestamp();
        backend.Available = 1;
        backend.AcceptReceipt(); await sending;
        await Task.Delay(700); view.UpdateLayout();
        Check(composer.Text == next, "Separate text: words typed while the photo went were lost or joined by the words already sent.");
        Check(backend.SentCaption is null && backend.SentText == typed && backend.TextSubmissions == 1 && backend.Submissions == 1,
            "Separate text: the encrypted photo carried a hidden caption, or the photo and its text were not each sent once.");
        var (reversals, frames, travel) = watch.Reversals(since);
        Check(reversals == 0, $"Separate text: the photo above the text changed direction {reversals} times over {frames} frames ({travel:0} px of travel)." + watch.Trace(since));
        report.AppendLine($"PASS photo then separate text: out of the composer and under the photo when Send is pressed, never in both; hand-off {gap} layout(s); words typed meanwhile kept; photo row reversals {reversals} over {frames} frames ({travel:0} px)");
    }

    // Neither a definite rejection nor an uncertain send gives back the photo or its caption: a refused one stays on its row,
    // caption and all, for Retry, and an uncertain one may already have arrived. Neither is sent again by itself.
    private static async Task CheckCaptionedFailureAsync(SendScene scene, byte[] pixels, System.Text.StringBuilder report, bool uncertain)
    {
        var (view, _, composer, transfers, _, backend) = scene;
        await PasteGeneratedPhotoAsync(transfers, pixels);
        await TypeAsync(scene, "Generated caption whose photo fails");
        var sending = view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.SubmissionStarted);
        Check(composer.Text == "" && !transfers.ShowPhotoPreview, "The caption stayed in the composer after its photo was handed to the history.");
        backend.FailReceipt(uncertain); await sending;
        await Task.Delay(100); view.UpdateLayout();
        Check(composer.Text == "" && !transfers.ShowPhotoPreview && !transfers.HasPhotoDrafts && backend.Submissions == 1,
            uncertain ? "An uncertain captioned photo put its caption or its photo back in the composer, or was sent again."
                : "A rejected captioned photo put its caption or its photo back in the composer, or was sent again.");
        report.AppendLine(uncertain ? "PASS uncertain captioned photo keeps both its caption and its photo out of the composer and never resends"
            : "PASS rejected captioned photo stays on its row with its caption, out of the composer, and never resends by itself");
    }

    // The ordinary multi-line text send, measured the same way as a control. Its composer still eases back to one line;
    // the count is reported for comparison and deliberately not asserted.
    private static async Task MeasureTextSendAsync(SendScene scene, System.Text.StringBuilder report)
    {
        var (view, history, composer, _, _, backend) = scene;
        await TypeAsync(scene, "Generated control line one\rGenerated control line two\rGenerated control line three");
        var rowsBefore = history.Messages.Count;
        using var watch = new SendWatch(view, history, composer, history.Messages.Last(), () => null);
        var since = Stopwatch.GetTimestamp();
        await view.ProbeSendAsync();
        await Task.Delay(700); view.UpdateLayout();
        Check(backend.TextSubmissions == 1 && history.Messages.Count == rowsBefore + 1, "The control text send did not draw exactly one row.");
        var (reversals, frames, travel) = watch.Reversals(since);
        var gap = watch.Layouts.Count(sample => sample.Rows == rowsBefore && sample.Empty);
        report.AppendLine($"CONTROL multi-line text send (not asserted): hand-off {gap} layout(s) between the composer emptying and the bubble; prior row reversals {reversals} over {frames} frames ({travel:0} px)");
    }

    // Samples the conversation on every layout (composer and the new row's parts) and every frame (where the row above
    // the new one is drawn). Composition translation never reaches layout, so a drawn position is where layout put the
    // row plus what remains of the list's arrival glide, rebuilt from Motion's own curve.
    private sealed class SendWatch : IDisposable
    {
        public sealed record Layout(int Rows, double Composer, bool Empty, bool Strip, bool SendButton, double BoxWidth,
            double? RowHeight, double? ImagesTop, string Caption, double? CaptionTop);
        public readonly List<Layout> Layouts = [];
        private readonly List<(long At, double Top)> frames = [];
        // What a failure prints: each frame's layout position beside the drawn one, the list's scroll, and each layout
        // pass's time and row count, so a reversal can be read back to what moved.
        private readonly List<(long At, double Raw, double Offset, double Extent)> raw = [];
        private readonly List<(long At, int Rows, double? Height)> passes = [];
        private readonly List<(long At, UIElement Element, float Offset, double Duration)> glides = [];
        private readonly ConversationView view;
        private readonly ConversationViewModel history;
        private readonly ComposerViewModel composer;
        private readonly FrameworkElement surface, strip, send;
        private readonly TextBox box;
        private readonly ListView list;
        private readonly Func<MessageItemViewModel?> pending;
        private MessageItemViewModel prior;

        public SendWatch(ConversationView view, ConversationViewModel history, ComposerViewModel composer, MessageItemViewModel prior,
            Func<MessageItemViewModel?> pending)
        {
            this.view = view; this.history = history; this.composer = composer; this.prior = prior; this.pending = pending;
            surface = (FrameworkElement)view.FindName("ComposeSurface");
            strip = (FrameworkElement)view.FindName("AttachmentPreview");
            send = (FrameworkElement)view.FindName("ComposerSend");
            box = (TextBox)view.FindName("ComposeBox");
            list = (ListView)view.FindName("MessageList");
            view.LayoutUpdated += Laid;
            CompositionTarget.Rendering += Rendered;
            Motion.ProbeGlide += Glided;
        }
        // Measure against another row from here on: the photo, once a separate text is drawn under it.
        public void Follow(MessageItemViewModel row) { prior = row; frames.Clear(); raw.Clear(); }
        public void Dispose()
        {
            view.LayoutUpdated -= Laid;
            CompositionTarget.Rendering -= Rendered;
            Motion.ProbeGlide -= Glided;
        }

        private void Glided(UIElement element, float offset, double duration) => glides.Add((Stopwatch.GetTimestamp(), element, offset, duration));

        public void SampleNow() => Laid(null, EventArgs.Empty);

        private void Laid(object? sender, object args)
        {
            double? rowHeight = null, imagesTop = null, captionTop = null;
            var caption = "none";
            try
            {
                if (pending() is { } item && list.ContainerFromItem(item) is FrameworkElement { ActualHeight: > 0 } row &&
                    ColdChildren<MessageBubble>(row).FirstOrDefault(bubble => ReferenceEquals(bubble.DataContext, item)) is { } bubble &&
                    bubble.FindName("Images") is FrameworkElement { ActualHeight: > 0 } images &&
                    bubble.FindName("Bubble") is FrameworkElement body && bubble.FindName("MediaCaption") is FrameworkElement below)
                {
                    rowHeight = row.ActualHeight;
                    imagesTop = images.TransformToVisual(row).TransformPoint(default).Y;
                    var shown = below.Visibility == Visibility.Visible ? below : body.Visibility == Visibility.Visible ? body : null;
                    caption = shown is null ? "none" : ReferenceEquals(shown, below) ? "below" : "body";
                    captionTop = shown?.TransformToVisual(row).TransformPoint(default).Y;
                }
            }
            catch (ArgumentException) { rowHeight = imagesTop = captionTop = null; caption = "none"; }
            Layouts.Add(new(history.Messages.Count, surface.ActualHeight, composer.Text.Length == 0,
                strip.Visibility == Visibility.Visible && strip.ActualHeight > 0, send.Visibility == Visibility.Visible, box.ActualWidth,
                rowHeight, imagesTop, caption, captionTop));
            passes.Add((Stopwatch.GetTimestamp(), history.Messages.Count,
                list.ContainerFromItem(prior) is FrameworkElement { ActualHeight: > 0 } priorRow ? priorRow.ActualHeight : null));
        }

        private void Rendered(object? sender, object args)
        {
            if (list.ContainerFromItem(prior) is not FrameworkElement { IsLoaded: true } row || list.ItemsPanelRoot is not UIElement rows) return;
            var viewer = ColdChildren<ScrollViewer>(list).FirstOrDefault();
            double top;
            // Where layout puts the row: its place in the panel less the scroll offset. Read through the panel, not the list,
            // because the panel's glide is a composition translation that the transform to the list picks up a frame or two
            // after it starts, which would count it twice once added below and show as false reversals.
            try { top = row.TransformToVisual(rows).TransformPoint(default).Y - (viewer?.VerticalOffset ?? 0); }
            catch (ArgumentException) { return; }
            var now = Stopwatch.GetTimestamp();
            var laid = top;
            // A new glide replaces the one still running on the same element, so only the latest one counts.
            if (list.ItemsPanelRoot is { } panel && glides.LastOrDefault(glide => ReferenceEquals(glide.Element, panel)) is { Element: not null } latest)
                top += latest.Offset * (1 - Motion.ProbeGlideProgress(Stopwatch.GetElapsedTime(latest.At, now).TotalMilliseconds, latest.Duration));
            frames.Add((now, top));
            raw.Add((now, laid, viewer?.VerticalOffset ?? double.NaN, viewer?.ExtentHeight ?? double.NaN));
        }

        // Frames drawn after `since` with the row already moved by layout (more than a pixel from where it rested) while no
        // glide of the list had started yet: the rows shown in their new place before the glide that should carry them
        // there, which a later glide then throws back. Counted only when a glide of the list does follow.
        public int UnglidedFrames(long since)
        {
            if (list.ItemsPanelRoot is not { } panel) return 0;
            var glideAt = glides.Where(glide => glide.At >= since && ReferenceEquals(glide.Element, panel)).Select(glide => glide.At).DefaultIfEmpty(0).Min();
            if (glideAt == 0) return 0;
            var rest = raw.LastOrDefault(frame => frame.At < since);
            if (rest.At == 0) return 0;
            return raw.Count(frame => frame.At >= since && frame.At < glideAt && Math.Abs(frame.Raw - rest.Raw) > 1);
        }

        // The motion from `since` as text: frames (ms, drawn top, laid-out top, scroll offset, extent), glides (ms, which
        // element, offset) and layout passes (ms, rows, the prior row's height).
        public string Trace(long since)
        {
            double Ms(long at) => Stopwatch.GetElapsedTime(since, at).TotalMilliseconds;
            var from = since - Stopwatch.Frequency / 10;
            var text = new System.Text.StringBuilder();
            text.Append(" frames:");
            for (var i = 0; i < frames.Count; i++)
                if (frames[i].At >= from)
                    text.Append($" [{Ms(frames[i].At):0} {frames[i].Top:0.#} {raw[i].Raw:0.#} {raw[i].Offset:0.#} {raw[i].Extent:0.#}]");
            text.Append(" glides:");
            foreach (var glide in glides.Where(glide => glide.At >= from))
                text.Append($" [{Ms(glide.At):0} {(ReferenceEquals(glide.Element, list.ItemsPanelRoot) ? "panel" : glide.Element.GetType().Name)} {glide.Offset:0.#}]");
            text.Append(" passes:");
            foreach (var pass in passes.Where(pass => pass.At >= from))
                text.Append($" [{Ms(pass.At):0} {pass.Rows} {pass.Height:0.#}]");
            return text.ToString();
        }

        // Changes of direction of more than a pixel in the prior row's drawn top, from the first glide or entrance after
        // `since` (or `since` itself with animation effects off) until the motion has had time to settle.
        public (int Reversals, int Frames, double Travel) Reversals(long since, double settleMilliseconds = 700)
        {
            var start = glides.Where(glide => glide.At >= since).Select(glide => glide.At).DefaultIfEmpty(since).Min();
            var end = start + (long)(settleMilliseconds * Stopwatch.Frequency / 1000);
            // The last frame before the motion began is where the row was at rest.
            var rest = frames.LastOrDefault(frame => frame.At < start);
            var window = frames.Where(frame => frame.At >= start && frame.At <= end).Select(frame => frame.Top).ToList();
            if (rest.At != 0) window.Insert(0, rest.Top);
            if (window.Count == 0) return (0, 0, 0);
            int reversals = 0, direction = 0;
            var pivot = window[0];
            foreach (var top in window.Skip(1))
            {
                if (Math.Abs(top - pivot) < 1) continue;
                var sign = Math.Sign(top - pivot);
                if (direction != 0 && sign != direction) reversals++;
                direction = sign; pivot = top;
            }
            return (reversals, window.Count, window.Max() - window.Min());
        }
    }
}
