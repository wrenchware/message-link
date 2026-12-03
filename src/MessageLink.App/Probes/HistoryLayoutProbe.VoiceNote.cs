using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Recording a voice message in the production view, with a fake microphone: the button appears where Send does in an
// empty Messenger composer; the recording bar takes the text row's place at its height, with Cancel, the time, the level
// meter and Stop inside the composer and in that order; Stop keeps the recording in the player above the text and sends
// nothing; Send hands it to the generated backend once, as Voice message.m4a, with written text as its own message;
// Cancel and a refused microphone leave no file and no draft, and the refusal offers the microphone's settings.
// Pictures saved beside the exe: voice-recording.png, voice-staged.png. Nothing reaches an account or a real microphone.
internal sealed partial class HistoryLayoutProbe
{
    private async Task ExtraCaseVoiceNoteAsync()
    {
        var factory = ConversationView.VoiceRecorderFactory;
        var fakes = new List<ProbeRecorder>();
        var answer = VoiceRecorderStart.Started;
        ConversationView.VoiceRecorderFactory = () => { var fake = new ProbeRecorder(answer); fakes.Add(fake); return fake; };
        try { await WithSendSceneAsync(ProbeRoot, new PhotoSendBackend { Sequential = true }, scene => CheckVoiceNoteAsync(scene, value => answer = value, fakes)); }
        finally { ConversationView.VoiceRecorderFactory = factory; }
    }

    private async Task CheckVoiceNoteAsync(SendScene scene, Action<VoiceRecorderStart> answerNext, List<ProbeRecorder> fakes)
    {
        var (view, _, composer, transfers, outbox, backend) = scene;
        T Named<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
        var surface = Named<Border>("ComposeSurface");
        var row = Named<Grid>("ComposeRow");
        var bar = Named<Grid>("RecordingBar");
        var mic = Named<Button>("ComposerMic");
        var send = Named<Button>("ComposerSend");
        var host = Named<Grid>("StagedRecordingHost");
        var notice = Named<InfoBar>("ComposerNotice");
        VoiceBox Bounds(FrameworkElement element) { var at = element.TransformToVisual(surface).TransformPoint(default); return new VoiceBox(at.X, at.Y, element.ActualWidth, element.ActualHeight); }
        async Task Settle() { await Task.Delay(200); view.UpdateLayout(); }

        await Settle();
        Check(mic.Visibility == Visibility.Visible && mic.IsEnabled && send.Visibility == Visibility.Collapsed,
            "The microphone was not offered in place of Send in an empty Messenger composer.");
        var empty = surface.ActualHeight;
        var micPlace = Bounds(mic);

        // Recording: the bar replaces the text row at its height, everything inside the composer, in reading order.
        await view.ProbeStartRecordingAsync();
        await Settle();
        var file = view.ProbeRecordingFile;
        Check(view.ProbeIsRecording && bar.Visibility == Visibility.Visible && row.Visibility == Visibility.Collapsed && mic.Visibility == Visibility.Collapsed,
            "Starting a recording did not put the recording bar in the text row's place.");
        Check(file is not null && File.Exists(file) && Path.GetDirectoryName(file) == ConversationView.RecordingsFolder,
            "The recording is not being written to the app's recordings folder.");
        Check(Math.Abs(surface.ActualHeight - empty) < 0.5, $"The composer changed from {empty:0.#} to {surface.ActualHeight:0.#} px when recording began.");
        var parts = new[] { "RecordingCancel", "RecordingDot", "RecordingTime", "RecordingMeter", "RecordingStop" }.Select(name => (Name: name, Box: Bounds(Named<FrameworkElement>(name)))).ToArray();
        foreach (var (name, box) in parts)
            Check(box.X >= -0.5 && box.Y >= -0.5 && box.X + box.Width <= surface.ActualWidth + 0.5 && box.Y + box.Height <= surface.ActualHeight + 0.5 && box.Width > 0,
                $"{name} is drawn at {box.X:0.#},{box.Y:0.#} {box.Width:0.#}x{box.Height:0.#}, outside the {surface.ActualWidth:0.#}x{surface.ActualHeight:0.#} composer.");
        for (var i = 1; i < parts.Length; i++)
            Check(parts[i].Box.X >= parts[i - 1].Box.X + parts[i - 1].Box.Width - 0.5, $"{parts[i].Name} overlaps {parts[i - 1].Name} in the recording bar.");
        var stop = parts[^1].Box;
        Check(Math.Abs(stop.X + stop.Width - (micPlace.X + micPlace.Width)) < 1, "Stop is not where Send and the microphone are.");

        // The time and the meter move.
        fakes[^1].Level = 0.4;
        await Task.Delay(1100);
        view.ProbeRecordingTick();
        var time = Named<TextBlock>("RecordingTime").Text;
        Check(time.StartsWith("0:01", StringComparison.Ordinal) && time.EndsWith("/ 5:00", StringComparison.Ordinal), $"The recording bar read \"{time}\" after a second.");
        Check(view.ProbeMeterHeights[^1] > 10, $"The level meter's newest bar is {view.ProbeMeterHeights[^1]:0.#} px for a loud level.");
        await SaveRecoveryAsync(view, "voice-recording.png");
        report.AppendLine($"PASS voice notes: the recording bar takes the text row's place at its height ({empty:0.#} px), with Cancel, the time, the meter and Stop inside the composer, Stop where Send is (voice-recording.png)");

        // Stop: kept in the composer for review, the file gone, nothing sent.
        await view.ProbeStopRecordingAsync();
        await Settle();
        Check(!view.ProbeIsRecording && bar.Visibility == Visibility.Collapsed && row.Visibility == Visibility.Visible && !File.Exists(file),
            "Stop left the bar up or the temporary file behind.");
        var staged = transfers.StagedRecording;
        Check(staged is { Type: "audio", MimeType: "audio/mp4" } && staged.SourceUrl?.StartsWith("draft-media:", StringComparison.Ordinal) == true &&
            host.Visibility == Visibility.Visible && !transfers.ShowPhotoPreview, "The stopped recording is not waiting in the composer's player.");
        Check(send.Visibility == Visibility.Visible && mic.Visibility == Visibility.Collapsed, "With a recording waiting, Send did not take the microphone's place.");
        Check(backend.Submissions == 0 && outbox.ForChat(backend.Chat.Id).Count == 0, "Stopping a recording sent something.");
        var player = Bounds(host);
        Check(player.Y >= -0.5 && player.Y + player.Height <= Bounds(row).Y + 0.5 && surface.ActualHeight > empty,
            "The recording's player is not above the text row inside the composer.");
        await SaveRecoveryAsync(view, "voice-staged.png");

        // Send: the recording once, as a file, and the words written beside it as their own message.
        var typed = await TypeAsync(scene, "Generated words with a voice message");
        await view.ProbeSendAsync();
        await WaitPhotoSendAsync(() => backend.Submissions == 1 && backend.TextSubmissions == 1);
        Check(backend.Handed is [{ Name: "Voice message.m4a", MimeType: "audio/mp4" } handed] && handed.Length > 0 && backend.SentCaption is null && backend.SentText == typed,
            "Send did not hand over the recording once as Voice message.m4a with the words as a message of their own.");
        await Settle();
        Check(transfers.StagedRecording is null && host.Visibility == Visibility.Collapsed && Math.Abs(surface.ActualHeight - empty) < 0.5,
            "The sent recording stayed in the composer, or the composer did not return to its size.");
        report.AppendLine("PASS voice notes: Stop keeps the recording in the player above the text and sends nothing; Send hands it over once as Voice message.m4a with the words separately (voice-staged.png)");

        // Cancel: nothing kept, no file.
        await view.ProbeStartRecordingAsync();
        await Settle();
        var cancelled = view.ProbeRecordingFile;
        view.ProbeCancelRecording();
        await Settle();
        Check(cancelled is not null && !File.Exists(cancelled) && transfers.StagedRecording is null && bar.Visibility == Visibility.Collapsed &&
            Math.Abs(surface.ActualHeight - empty) < 0.5 && fakes[^1].Disposed, "Cancel kept something, left the file, or left the composer changed.");

        // Windows refusing the microphone: said, with the way to its settings, and nothing left behind.
        answerNext(VoiceRecorderStart.AccessDenied);
        await view.ProbeStartRecordingAsync();
        await Settle();
        Check(!view.ProbeIsRecording && bar.Visibility == Visibility.Collapsed && notice.IsOpen && notice.Message == VoiceNoteRules.AccessDenied &&
            notice.ActionButton is Button, "A refused microphone did not say so with a way to the microphone settings.");
        Check(!Directory.Exists(ConversationView.RecordingsFolder) || Directory.GetFiles(ConversationView.RecordingsFolder).Length == 0,
            "A recording's temporary file was left in the recordings folder.");
        report.AppendLine("PASS voice notes: Cancel and a refused microphone keep nothing and leave no file; the refusal offers the microphone's settings");
    }

    private readonly record struct VoiceBox(double X, double Y, double Width, double Height);

    // Writes a few bytes where the real one would write AAC, and answers as it is told.
    private sealed class ProbeRecorder(VoiceRecorderStart answer) : IVoiceRecorder
    {
        private string? path;
        public double Level;
        public bool Disposed;
        public Task<VoiceRecorderStart> StartAsync(string file, CancellationToken cancellationToken = default)
        { path = file; return Task.FromResult(answer); }
        public double TakeLevel() => Level;
        public Task<bool> StopAsync()
        {
            if (path is null || !File.Exists(path)) return Task.FromResult(false);
            File.WriteAllBytes(path, [0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x4D, 0x34, 0x41, 0x20]);
            return Task.FromResult(true);
        }
        public bool HasFailed => false;
        public void Dispose() => Disposed = true;
    }
}
