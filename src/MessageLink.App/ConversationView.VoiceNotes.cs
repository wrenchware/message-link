using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.System;

namespace MessageLink.App;

// Recording a voice message. The microphone button sits where Send appears, while there is nothing to send, for a
// service whose attachment path already sends an audio file (VoiceNoteRules.Offered); Ctrl+Shift+R does the same from
// anywhere in the conversation. While recording, a bar takes the text row's place at that row's height, with the time,
// a level meter, Cancel (Esc) and Stop (Enter); five minutes stops it by itself. Stop puts the recording in the composer
// in the player a received recording uses, to be heard, deleted or sent. Nothing is sent until Send is pressed.
//
// The recording is written to a temporary file in the app's own data folder (recordings\) while it runs, and that file
// is deleted when Stop has read it into memory, on Cancel, on any failure, when the conversation changes, and when the
// window closes; a run that ended mid-recording leaves one for App's start-up sweep.
public sealed partial class ConversationView
{
    // Replaced by the history probe with a fake microphone. Everything else goes to the real one.
    internal static Func<IVoiceRecorder> VoiceRecorderFactory { get; set; } = () => new AudioGraphVoiceRecorder();
    internal static string RecordingsFolder => AppPaths.Combine("recordings");
    private const int MeterBars = 32;
    // One microphone, one recording: a second window asking while another records is told so.
    private static ConversationView? recordingView;
    private VoiceNoteSession? recording;
    // The send route the recording is for, and the conversation shown when it began: leaving either ends it.
    private string? recordingChat, recordingConversation;
    private ProfileEpoch? recordingEpoch;
    // A finished recording the composer could not take just then (another attachment being prepared or waiting). Kept in
    // memory only, until Add recording puts it in the composer or the conversation changes.
    private (string Chat, ProfileEpoch? Epoch, VoiceNote Note)? heldRecording;
    private bool IsHoldingRecording => recording is not null || heldRecording is not null;
    private readonly VoiceNoteMeter meter = new(MeterBars);
    private readonly List<Border> meterBars = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? recordingTimer;
    private readonly object recordingNotice = new();
    private int recordingTicks;
    private AudioAttachment? stagedPlayer;
    private string? stagedPlayerId;

    private void EnsureRecordingBar()
    {
        if (RecordingBar is null) _ = FindName(nameof(RecordingBar));
        if (meterBars.Count > 0) return;
        var accent = ThemeResources.Brush("AccentFillColorDefaultBrush");
        for (var i = 0; i < MeterBars; i++)
        {
            var bar = new Border { Width = 3, Height = 3, CornerRadius = new CornerRadius(1.5), Background = accent, VerticalAlignment = VerticalAlignment.Center };
            meterBars.Add(bar);
            RecordingMeter.Children.Add(bar);
        }
    }

    private void InitializeVoiceNotes()
    {
        var shortcut = new KeyboardAccelerator { Key = VirtualKey.R, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
        void Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (closed || IsObscured() || dialogOpen || !History.HasConversation) return;
            args.Handled = true;
            // Recorded where the conversation is written: its own window comes forward instead.
            if (composerElsewhere) { ComposeElsewhere_Click(this, new RoutedEventArgs()); return; }
            _ = ToggleRecordingSafelyAsync("shortcut");
        }
        shortcut.Invoked += Invoked;
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        KeyboardAccelerators.Add(shortcut);
        void TransfersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (closed) return;
            if (e.PropertyName == nameof(AttachmentTransfers.StagedRecording)) ShowStagedRecording();
        }
        Transfers.PropertyChanged += TransfersChanged;
        void HistoryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (!closed && e.PropertyName is nameof(History.SendChat) or nameof(History.HasConversation)) UpdateMicButton();
        }
        History.PropertyChanged += HistoryChanged;
        OnClose(() =>
        {
            shortcut.Invoked -= Invoked;
            Transfers.PropertyChanged -= TransfersChanged;
            History.PropertyChanged -= HistoryChanged;
            // Synchronous: the file is deleted before the window finishes closing, and nothing is left running. A recording
            // waiting to be added was only ever in memory, and goes with the window.
            EndRecording("closed");
            heldRecording = null;
            recordingTimer?.Stop();
            stagedPlayer = null; StagedRecordingPlayer.Content = null;
        });
        ShowStagedRecording();
        UpdateMicButton();
    }

    // Offered for the send route's service, while nothing else is waiting to be sent and nothing is being recorded.
    private void UpdateMicButton()
    {
        var offered = History.HasConversation && VoiceNoteRules.Offered(History.SendChat?.Network);
        var empty = !Transfers.HasPhoto && string.IsNullOrWhiteSpace(Composer.Text);
        ComposerMic.Visibility = offered && empty && recording is null && !Composer.IsEditing ? Visibility.Visible : Visibility.Collapsed;
        ComposerMic.IsEnabled = Transfers.CanSend && Composer.IsReady;
    }

    private async void ComposerMic_Click(object sender, RoutedEventArgs e)
    {
        try { await ToggleRecordingAsync("button"); }
        catch (Exception failure) { AppLog.Write($"voice note start failed type={failure.GetType().Name}"); }
    }

    private async void RecordingStop_Click(object sender, RoutedEventArgs e)
    {
        try { await StopRecordingAsync("button"); }
        catch (Exception failure) { AppLog.Write($"voice note stop failed type={failure.GetType().Name}"); }
    }

    private void RecordingCancel_Click(object sender, RoutedEventArgs e) => CancelRecording("button");

    private void RecordingBar_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || recording is null) return;
        e.Handled = true;
        CancelRecording("escape");
    }

    private void StagedRecordingRemove_Click(object sender, RoutedEventArgs e)
    {
        if (stagedPlayerId is { } id) Transfers.RemovePhoto(id);
        AppLog.Write("voice note removed");
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    // A held shortcut repeats; one press is one toggle.
    private long lastToggle;
    private Task ToggleRecordingAsync(string how)
    {
        if (lastToggle != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastToggle) < TimeSpan.FromMilliseconds(400)) return Task.CompletedTask;
        lastToggle = System.Diagnostics.Stopwatch.GetTimestamp();
        return recording is null ? StartRecordingAsync(how) : StopRecordingAsync(how);
    }

    private async Task ToggleRecordingSafelyAsync(string how)
    {
        try { await ToggleRecordingAsync(how); }
        catch (Exception failure) { AppLog.Write($"voice note toggle failed type={failure.GetType().Name}"); }
    }

    private async Task StopRecordingSafelyAsync(string how)
    {
        try { await StopRecordingAsync(how); }
        catch (Exception failure) { AppLog.Write($"voice note stop failed type={failure.GetType().Name}"); }
    }

    private async Task StartRecordingAsync(string how)
    {
        if (closed || recording is not null || Composer.IsEditing) return;
        // One waiting to be added comes first: a second would otherwise have nowhere to go.
        if (heldRecording is not null) { ShowHeldRecording(VoiceNoteRules.Waiting); return; }
        if (!History.HasConversation) return;
        // The button is not shown there; the shortcut says why rather than doing nothing.
        if (!VoiceNoteRules.Offered(History.SendChat?.Network))
        {
            if (VoiceNoteRules.NotOffered(History.SendChat?.Network) is { } why) ShowRecordingNotice(why, false);
            return;
        }
        if (!Composer.IsReady || !Transfers.CanSend || History.SendChatId is not { } chat)
        { ShowRecordingNotice("This conversation can't take a voice message right now.", false); return; }
        if (VoiceNoteRules.StartProblem(Transfers.HasPhoto ? 1 : 0, Composer.HasReply) is { } problem) { ShowRecordingNotice(problem, false); return; }
        if (recordingView is { } other && !ReferenceEquals(other, this) && other.recording is not null) { ShowRecordingNotice(VoiceNoteRules.Busy, false); return; }
        IVoiceRecorder made;
        try { made = VoiceRecorderFactory(); }
        catch (Exception failure) { AppLog.Write($"voice note start outcome=start_failed detail=create_{failure.GetType().Name}"); ShowRecordingNotice(VoiceNoteRules.CouldNotStart, false); return; }
        var session = new VoiceNoteSession(made, RecordingsFolder);
        recording = session; recordingView = this;
        recordingChat = chat; recordingConversation = History.ActiveChatId;
        Transfers.StagingHeld = VoiceNoteRules.Recording;
        recordingEpoch = await ProfileEpochs.ReadAsync(accessTokens);
        if (closed || !ReferenceEquals(recording, session)) return;
        CloseRecordingNotice();
        ShowRecordingBar(true);
        var started = await session.StartAsync();
        var detail = made is AudioGraphVoiceRecorder real ? real.StartDetail : "fake";
        AppLog.Write($"voice note start how={how} outcome={session.Outcome} detail={detail}");
        if (!ReferenceEquals(recording, session)) return; // Cancelled, or the window closed, while the microphone opened.
        if (!started)
        {
            ReleaseRecording();
            ShowRecordingBar(false);
            ShowRecordingNotice(session.Problem, session.Outcome == "denied");
            ComposeBox.Focus(FocusState.Programmatic);
            return;
        }
        recordingTicks = 0;
        recordingTimer ??= OwnTimer((_, _) => RecordingTick(), TimeSpan.FromMilliseconds(100), repeating: true);
        recordingTimer.Start();
    }

    private void RecordingTick()
    {
        if (closed || recording is not { } session) { recordingTimer?.Stop(); return; }
        switch (session.Tick())
        {
            case VoiceNoteTick.Failed:
                EndRecording("failed");
                ShowRecordingNotice(VoiceNoteRules.DeviceLost, false);
                return;
            case VoiceNoteTick.LimitReached:
                _ = StopRecordingSafelyAsync("limit");
                return;
            case VoiceNoteTick.Idle:
                return;
        }
        recordingTicks++;
        meter.Push(session.TakeLevel());
        DrawMeter();
        RecordingTime.Text = VoiceNoteRules.Clock(session.Elapsed) + " / " + VoiceNoteRules.Clock(VoiceNoteRules.Limit);
        // A slow blink says it is live without moving anything.
        RecordingDot.Opacity = recordingTicks / 5 % 2 == 0 ? 1 : 0.35;
    }

    private void DrawMeter()
    {
        var levels = meter.Levels;
        for (var i = 0; i < meterBars.Count && i < levels.Count; i++)
            meterBars[i].Height = 3 + Math.Round(levels[i] * 21);
    }

    private async Task StopRecordingAsync(string how)
    {
        if (recording is not { } session || session.State != VoiceNoteState.Recording) return;
        recordingTimer?.Stop();
        RecordingStop.IsEnabled = false;
        var note = await session.StopAsync();
        var chat = recordingChat; var epoch = recordingEpoch;
        AppLog.Write($"voice note stop how={how} outcome={session.Outcome} seconds={(int)(note?.Duration.TotalSeconds ?? 0)} kb={(note?.Bytes.Length ?? 0) / 1024}");
        if (!ReferenceEquals(recording, session)) return; // The window closed or the conversation changed meanwhile.
        ReleaseRecording();
        ShowRecordingBar(false);
        if (closed) return;
        if (note is null) { ShowRecordingNotice(session.Problem, false); return; }
        if (chat is null) return;
        await AddRecordingAsync(chat, epoch, note, how);
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    // Hands a finished recording to the composer. One it cannot take just then is kept here, in memory, with a way to add
    // it again; only one whose conversation or connection changed is let go, and that is said.
    private async Task AddRecordingAsync(string chat, ProfileEpoch? epoch, VoiceNote note, string how)
    {
        var (outcome, problem) = await Transfers.StageRecordingAsync(chat, epoch, note);
        AppLog.Write($"voice note staged={outcome.ToString().ToLowerInvariant()} how={how}");
        if (closed) return;
        if (outcome == RecordingStaged.Kept)
        {
            heldRecording = (chat, epoch, note);
            ShowHeldRecording(problem ?? VoiceNoteRules.Waiting);
            return;
        }
        heldRecording = null;
        if (outcome == RecordingStaged.Lost) ShowRecordingNotice(problem ?? VoiceNoteRules.LeftConversation, false);
        else if (how == "limit") ShowRecordingNotice(VoiceNoteRules.LimitReached, false);
        else CloseRecordingNotice();
    }

    private async void AddHeldRecording_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (closed || heldRecording is not { } held || recording is not null) return;
            await AddRecordingAsync(held.Chat, held.Epoch, held.Note, "again");
            if (!closed) ComposeBox.Focus(FocusState.Programmatic);
        }
        catch (Exception failure) { AppLog.Write($"voice note add failed type={failure.GetType().Name}"); }
    }

    private void ShowHeldRecording(string text)
    {
        if (closed) return;
        var add = new Button { Content = "Add recording" };
        add.Click += AddHeldRecording_Click;
        ShowRecordingNotice(text, false, add);
    }

    // The conversation the recording was for has gone from this view (another one opened, or none): the recording and
    // any one waiting to be added go, and the notice says so.
    private void ActiveChatChangedForRecording(string? id)
    {
        if (recording is not null && id != recordingConversation)
        {
            EndRecording("left");
            SayDiscarded(VoiceNoteRules.LeftConversation);
        }
        if (heldRecording is { } held && History.SendChatId != held.Chat)
        {
            heldRecording = null;
            AppLog.Write("voice note waiting discarded how=left");
            SayDiscarded(VoiceNoteRules.HeldDiscarded);
        }
    }

    // The send route moved. To nowhere, for a moment (a merged conversation read again), changes nothing; anywhere else ends
    // the recording, which belongs to the route it was started on, and says so. Automatic moves do not happen while one is
    // being recorded (CanChangeAutomaticRoute), so this is the user's own choice, or the route's service leaving.
    private void SendRouteChangedForRecording(string? id)
    {
        if (recording is not null && VoiceNoteRules.RouteEndsRecording(recordingChat, id))
        {
            EndRecording("switched");
            SayDiscarded(VoiceNoteRules.RouteChanged);
        }
        if (heldRecording is { } held && VoiceNoteRules.RouteEndsRecording(held.Chat, id))
        {
            heldRecording = null;
            AppLog.Write("voice note waiting discarded how=switched");
            SayDiscarded(VoiceNoteRules.HeldDiscarded);
        }
    }

    // Said once the change that caused it has finished: opening another conversation closes the notice bar as it goes
    // (ActiveChat_Changed), after the route has already moved, and would otherwise take this straight down again.
    private void SayDiscarded(string text) => DispatcherQueue.TryEnqueue(() => ShowRecordingNotice(text, false));

    private void CancelRecording(string how)
    {
        if (recording is null) return;
        EndRecording(how);
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    // Stops at once and keeps nothing: the recorder is let go of and its file deleted before this returns.
    private void EndRecording(string how)
    {
        if (recording is not { } session) return;
        recordingTimer?.Stop();
        session.Cancel();
        AppLog.Write($"voice note cancelled how={how}");
        ReleaseRecording();
        if (closed) return;
        ShowRecordingBar(false);
        // Nothing is held for the route any more: an incoming message that came while recording may move it now.
        ScheduleRouteRefresh();
    }

    private void ReleaseRecording()
    {
        recording = null; recordingChat = null; recordingEpoch = null; recordingConversation = null;
        Transfers.StagingHeld = null;
        if (ReferenceEquals(recordingView, this)) recordingView = null;
        meter.Clear();
    }

    // The bar takes the text row's place at the height the row has now, so the composer keeps its size; the text
    // written so far stays in the box, hidden, and comes back when the bar goes.
    private void ShowRecordingBar(bool show)
    {
        if (show)
        {
            EnsureRecordingBar();
            RecordingBar.MinHeight = Math.Max(32, ComposeRow.ActualHeight);
            RecordingTime.Text = VoiceNoteRules.Clock(TimeSpan.Zero) + " / " + VoiceNoteRules.Clock(VoiceNoteRules.Limit);
            RecordingDot.Opacity = 1;
            RecordingStop.IsEnabled = true;
            DrawMeter();
            ComposeRow.Visibility = Visibility.Collapsed;
            RecordingBar.Visibility = Visibility.Visible;
            RecordingStop.Focus(FocusState.Programmatic);
        }
        else
        {
            if (RecordingBar is not null)
            {
                RecordingBar.Visibility = Visibility.Collapsed;
                RecordingStop.IsEnabled = true;
            }
            ComposeRow.Visibility = Visibility.Visible;
            meter.Clear(); DrawMeter();
        }
        UpdateMicButton();
    }

    // The staged recording's player, made once per recording so reviewing it keeps its place when anything else in the
    // composer changes.
    private void ShowStagedRecording()
    {
        var staged = Transfers.StagedRecording;
        if (staged is null)
        {
            if (stagedPlayer is not null) { stagedPlayer = null; stagedPlayerId = null; StagedRecordingPlayer.Content = null; }
            StagedRecordingHost.Visibility = Visibility.Collapsed;
            return;
        }
        if (stagedPlayerId != staged.Id || stagedPlayer is null)
        {
            stagedPlayer = new AudioAttachment(staged);
            stagedPlayerId = staged.Id;
            StagedRecordingPlayer.Content = stagedPlayer;
        }
        else stagedPlayer.UpdateAttachment(staged);
        StagedRecordingHost.Visibility = Visibility.Visible;
    }

    // A recording's problems take the conversation's notice like any other, with a way to the microphone's privacy page
    // when Windows refused it. Opening that page changes nothing; the choice there is the person's.
    private void ShowRecordingNotice(string text, bool offerSettings, Button? action = null)
    {
        if (closed || string.IsNullOrWhiteSpace(text)) return;
        ComposerNotice.Message = text;
        composerNoticeOwner = recordingNotice;
        ComposerNotice.Severity = InfoBarSeverity.Informational;
        if (action is not null) ComposerNotice.ActionButton = action;
        else if (offerSettings)
        {
            var open = new Button { Content = "Open microphone settings" };
            open.Click += async (_, _) =>
            {
                try { await Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-microphone")); }
                catch (Exception) { /* Settings could not be opened; the words above still say where to go. */ }
            };
            ComposerNotice.ActionButton = open;
        }
        else ComposerNotice.ActionButton = null;
        ComposerNotice.IsOpen = true;
        NoteNotice();
    }

    private void CloseRecordingNotice()
    {
        if (!ReferenceEquals(composerNoticeOwner, recordingNotice)) return;
        ComposerNotice.IsOpen = false; ComposerNotice.ActionButton = null; composerNoticeOwner = null;
    }

#if DEBUG
    // For the history probe: the recording bar, driven the way its buttons drive it.
    internal Task ProbeStartRecordingAsync() => StartRecordingAsync("probe");
    internal Task ProbeStopRecordingAsync() => StopRecordingAsync("probe");
    internal void ProbeCancelRecording() => CancelRecording("probe");
    internal void ProbeRecordingTick() => RecordingTick();
    internal bool ProbeIsRecording => recording is not null;
    internal string? ProbeRecordingFile => recording?.FilePath;
    internal IReadOnlyList<double> ProbeMeterHeights => meterBars.Select(bar => bar.Height).ToArray();
#endif
}
