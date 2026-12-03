using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Recording a voice message in the composer (VoiceNotes.cs), with a fake microphone. A recording's temporary file is in
// the recordings folder only while it runs and is gone after Stop, Cancel, a refused microphone, a failure or a cancel
// during start; Stop hands back the bytes and the length, capped at five minutes; Windows refusing the microphone says
// where to allow it; only the services that already send an audio file are offered the microphone; and the staged
// recording goes alone, with written text as its own message. Nothing here reaches a service or a real microphone.
internal static class VoiceNoteChecks
{
    public static async Task RunAsync()
    {
        Offered();
        await RecordsAndDeletesAsync();
        await CancelDeletesAsync();
        await LimitAsync();
        await RefusedAsync();
        await FailuresAsync();
        await CancelWhileStartingAsync();
        Sweep();
        Staging();
        await FileAsync();
        Meter();
        HoldsRoute();
        KeptWhenRefused();
    }

    private static string Folder() => Path.Combine(HarnessIsolation.DataRoot, "voice-checks-" + Guid.NewGuid().ToString("N")[..8]);
    private static string[] Leftovers(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder) : [];

    private static void Offered()
    {
        Check(VoiceNoteRules.Offered("Google Messages") && VoiceNoteRules.Offered("Messenger"));
        // Google Voice sends photos only; anything unnamed is unknown, and unknown is unavailable. Instagram has never
        // sent one and has no approved conversation to try it in, so it is not offered until the user has confirmed
        // one.
        foreach (var network in new[] { "Instagram", "Google Voice", null, "", "Merged", "Madeup", "google messages" })
            Check(!VoiceNoteRules.Offered(network));
        // Where it is not offered the shortcut says why instead of doing nothing; Google Voice names what it does send.
        Check(VoiceNoteRules.NotOffered("Google Voice") == VoiceNoteRules.NotOnGoogleVoice && VoiceNoteRules.NotOnGoogleVoice.Contains("photos only", StringComparison.Ordinal));
        Check(VoiceNoteRules.NotOffered("Instagram") == VoiceNoteRules.NotOnInstagram);
        foreach (var network in new[] { "Google Messages", "Messenger", null, "", "Merged", "google voice" })
            Check(VoiceNoteRules.NotOffered(network) is null);
        Console.WriteLine("PASS Voice notes: the microphone is offered for Google Messages and Messenger, and not for Instagram (unverified), Google Voice or an unknown service");
    }

    private static async Task RecordsAndDeletesAsync()
    {
        var folder = Folder(); var clock = new Clock(); var recorder = new FakeRecorder { Written = [1, 2, 3, 4, 5] };
        var session = new VoiceNoteSession(recorder, folder, clock);
        Check(await session.StartAsync() && session.State == VoiceNoteState.Recording && session.Outcome == "recording");
        // The file the microphone writes is in the recordings folder, named so the sweep knows it, and only while it
        // runs.
        Check(recorder.Path == session.FilePath && Path.GetDirectoryName(session.FilePath) == folder &&
            Path.GetFileName(session.FilePath).StartsWith(VoiceNoteRules.FilePrefix, StringComparison.Ordinal) && File.Exists(session.FilePath) && recorder.FileExistedAtStart);
        clock.Advance(TimeSpan.FromSeconds(12.4));
        Check(session.Tick() == VoiceNoteTick.Recording && session.Elapsed == TimeSpan.FromSeconds(12.4));
        recorder.Level = 0.5;
        Check(session.TakeLevel() == 0.5);
        var note = await session.StopAsync();
        Check(note is { } made && made.Bytes.SequenceEqual(new byte[] { 1, 2, 3, 4, 5 }) && made.Duration == TimeSpan.FromSeconds(12.4) &&
            made.Name == "Voice message.m4a" && made.MimeType == "audio/mp4");
        Check(!File.Exists(session.FilePath) && Leftovers(folder).Length == 0 && recorder.Disposed >= 1 && session.State == VoiceNoteState.Idle && session.Outcome == "recorded");
        // Stopping again, or cancelling afterwards, does nothing.
        Check(await session.StopAsync() is null);
        session.Cancel();
        Check(session.Outcome == "recorded");
        Console.WriteLine("PASS Voice notes: Stop hands back the recording and its length, and its temporary file is gone from the recordings folder");
    }

    private static async Task CancelDeletesAsync()
    {
        var folder = Folder(); var clock = new Clock(); var recorder = new FakeRecorder();
        var session = new VoiceNoteSession(recorder, folder, clock);
        Check(await session.StartAsync());
        clock.Advance(TimeSpan.FromSeconds(30));
        recorder.WritePartial();
        session.Cancel();
        Check(!File.Exists(session.FilePath) && Leftovers(folder).Length == 0 && recorder.Disposed == 1 && recorder.Stops == 0 &&
            session.State == VoiceNoteState.Idle && session.Outcome == "cancelled" && session.Problem == "");
        // Twice, then Stop and Dispose after it, change nothing and keep nothing.
        session.Cancel(); session.Dispose();
        Check(await session.StopAsync() is null && recorder.Stops == 0 && session.Outcome == "cancelled");
        // Cancel while Stop is finishing the file: nothing is kept.
        var finishing = new FakeRecorder { HoldStop = true };
        var second = new VoiceNoteSession(finishing, folder, clock);
        Check(await second.StartAsync());
        clock.Advance(TimeSpan.FromSeconds(5));
        var stopping = second.StopAsync();
        Check(second.State == VoiceNoteState.Finishing);
        second.Cancel();
        finishing.ReleaseStop();
        Check(await stopping is null && !File.Exists(second.FilePath) && Leftovers(folder).Length == 0 && second.Outcome == "cancelled");
        Console.WriteLine("PASS Voice notes: Cancel keeps nothing, at once and at any point, and deletes the temporary file");
    }

    private static async Task LimitAsync()
    {
        var folder = Folder(); var clock = new Clock(); var recorder = new FakeRecorder();
        var session = new VoiceNoteSession(recorder, folder, clock);
        Check(await session.StartAsync());
        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Check(session.Tick() == VoiceNoteTick.Recording);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(session.Tick() == VoiceNoteTick.LimitReached);
        // The tick that stops it may come late; the recording's length never passes the limit.
        clock.Advance(TimeSpan.FromSeconds(30));
        Check(session.Elapsed == VoiceNoteRules.Limit && VoiceNoteRules.Limit == TimeSpan.FromMinutes(5));
        var note = await session.StopAsync();
        Check(note?.Duration == VoiceNoteRules.Limit && Leftovers(folder).Length == 0);

        // Shorter than a second is discarded with a word, not staged.
        var brief = new VoiceNoteSession(new FakeRecorder(), folder, clock);
        Check(await brief.StartAsync());
        clock.Advance(TimeSpan.FromMilliseconds(600));
        Check(await brief.StopAsync() is null && brief.Problem == VoiceNoteRules.TooShort && brief.Outcome == "too_short" && Leftovers(folder).Length == 0);

        // A file far past what five minutes makes is refused, and deleted.
        var huge = new FakeRecorder { Written = new byte[VoiceNoteRules.ByteLimit + 1] };
        var large = new VoiceNoteSession(huge, folder, clock);
        Check(await large.StartAsync());
        clock.Advance(TimeSpan.FromSeconds(10));
        Check(await large.StopAsync() is null && large.Outcome == "too_large" && large.Problem == VoiceNoteRules.CouldNotFinish && Leftovers(folder).Length == 0);
        Console.WriteLine("PASS Voice notes: recording stops at five minutes, a slip under a second is not kept, and an oversized file is refused");
    }

    private static async Task RefusedAsync()
    {
        var folder = Folder();
        foreach (var (answer, words, outcome) in new[]
        {
            (VoiceRecorderStart.AccessDenied, VoiceNoteRules.AccessDenied, "denied"),
            (VoiceRecorderStart.NoMicrophone, VoiceNoteRules.NoMicrophone, "no_microphone"),
            (VoiceRecorderStart.Failed, VoiceNoteRules.CouldNotStart, "start_failed"),
        })
        {
            var recorder = new FakeRecorder { Answer = answer };
            var session = new VoiceNoteSession(recorder, folder, new Clock());
            Check(!await session.StartAsync() && session.State == VoiceNoteState.Idle && session.Problem == words && session.Outcome == outcome &&
                !File.Exists(session.FilePath) && Leftovers(folder).Length == 0 && recorder.Disposed >= 1);
            Check(session.Tick() == VoiceNoteTick.Idle && await session.StopAsync() is null);
        }
        // Windows may refuse by throwing rather than answering; that is the same refusal.
        var throwing = new VoiceNoteSession(new FakeRecorder { ThrowDenied = true }, folder, new Clock());
        Check(!await throwing.StartAsync() && throwing.Problem == VoiceNoteRules.AccessDenied && Leftovers(folder).Length == 0);
        // The words say where the person allows it; nothing here changes the setting.
        Check(VoiceNoteRules.AccessDenied.Contains("Settings > Privacy & security > Microphone", StringComparison.Ordinal) &&
            VoiceNoteRules.AccessDenied.Contains("desktop apps", StringComparison.Ordinal));
        Console.WriteLine("PASS Voice notes: a refused or missing microphone says so, pointing to Settings > Privacy & security > Microphone, and keeps no file");
    }

    private static async Task FailuresAsync()
    {
        var folder = Folder(); var clock = new Clock();
        var unplugged = new FakeRecorder();
        var session = new VoiceNoteSession(unplugged, folder, clock);
        Check(await session.StartAsync());
        clock.Advance(TimeSpan.FromSeconds(8));
        unplugged.WritePartial();
        unplugged.Failing = true;
        Check(session.Tick() == VoiceNoteTick.Failed);
        Check(await session.StopAsync() is null && session.Problem == VoiceNoteRules.DeviceLost && session.Outcome == "device_lost" &&
            unplugged.Stops == 0 && Leftovers(folder).Length == 0);

        var unfinished = new FakeRecorder { FinishOk = false };
        var second = new VoiceNoteSession(unfinished, folder, clock);
        Check(await second.StartAsync());
        clock.Advance(TimeSpan.FromSeconds(8));
        unfinished.WritePartial();
        Check(await second.StopAsync() is null && second.Problem == VoiceNoteRules.CouldNotFinish && second.Outcome == "finish_failed" && Leftovers(folder).Length == 0);
        Console.WriteLine("PASS Voice notes: a microphone lost mid-way or a file that cannot be finished keeps nothing and says so");
    }

    private static async Task CancelWhileStartingAsync()
    {
        var folder = Folder();
        var slow = new FakeRecorder { HoldStart = true };
        var session = new VoiceNoteSession(slow, folder, new Clock());
        var starting = session.StartAsync();
        Check(session.State == VoiceNoteState.Starting && File.Exists(session.FilePath));
        session.Cancel();
        Check(!File.Exists(session.FilePath));
        // The microphone opens after the window closed: it is let go of again and nothing is left.
        slow.ReleaseStart(VoiceRecorderStart.Started);
        Check(!await starting && session.State == VoiceNoteState.Idle && slow.Disposed >= 2 && Leftovers(folder).Length == 0 && session.Outcome == "cancelled");
        Console.WriteLine("PASS Voice notes: closing while the microphone opens keeps nothing and lets it go");
    }

    private static void Sweep()
    {
        var folder = Folder();
        Check(VoiceNoteRules.Sweep(folder) == 0);
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "voice-a.m4a", "voice-b.m4a", "notes.txt", "voice-c.wav" }) File.WriteAllBytes(Path.Combine(folder, name), [1]);
        Check(VoiceNoteRules.Sweep(folder) == 2);
        Check(Leftovers(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["notes.txt", "voice-c.wav"]));
        Console.WriteLine("PASS Voice notes: the start-up sweep deletes a recording's leftover files and nothing else in the folder");
    }

    private static void Staging()
    {
        Check(VoiceNoteRules.StartProblem(0, false) is null);
        Check(VoiceNoteRules.StartProblem(1, false) == VoiceNoteRules.SomethingStaged && VoiceNoteRules.StartProblem(0, true) == VoiceNoteRules.Reply);
        // The attachment rules take one recording, alone, and refuse it beside a staged photo.
        var recording = new AttachmentBatchItem(VoiceNoteRules.MimeType, 3_600_000);
        Check(AttachmentBatchRules.Validate("google:1", 0, 0, 0, [recording]) is null);
        Check(AttachmentBatchRules.Validate("google:1", 1, 200_000, 200_000, [recording]) is not null);
        // Written text goes as its own message after the recording, whatever the service says of captions.
        var plan = SendPlan.Make([VoiceNoteRules.File([1, 2, 3], TimeSpan.FromSeconds(2))], "Synthetic words", false, new(true, null), false);
        Check(!plan.Captioned && plan.WordsApart);
        Check(VoiceNoteRules.Clock(TimeSpan.Zero) == "0:00" && VoiceNoteRules.Clock(TimeSpan.FromSeconds(299.9)) == "4:59" &&
            VoiceNoteRules.Clock(VoiceNoteRules.Limit) == "5:00" && VoiceNoteRules.Clock(TimeSpan.FromSeconds(-3)) == "0:00");
        Console.WriteLine("PASS Voice notes: a recording is staged alone, never beside another attachment or as a reply, and text written with it goes separately");
    }

    private static async Task FileAsync()
    {
        var bytes = new byte[] { 9, 8, 7 };
        var file = VoiceNoteRules.File(bytes, TimeSpan.FromSeconds(7.6));
        Check(file.Name == "Voice message.m4a" && file.MimeType == "audio/mp4" && file.Length == 3 && file.IsVoiceNote);
        // Its length goes with it (Messenger's encrypted conversations carry it); a length not known is not made up.
        Check(file.DurationSeconds == 7.6 && VoiceNoteRules.File(bytes, TimeSpan.Zero).DurationSeconds is null);
        // A file the person chose is not marked, so it never goes as a voice message, and carries no length.
        var chosen = new AttachmentFile("song.m4a", "audio/mp4", 3, _ => Task.FromResult<Stream>(new MemoryStream()));
        Check(!chosen.IsVoiceNote && chosen.DurationSeconds is null);
        await using var stream = await file.OpenRead(CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Check(copy.ToArray().SequenceEqual(bytes) && !stream.CanWrite);
        Console.WriteLine("PASS Voice notes: the provider is handed the recording as Voice message.m4a, audio/mp4, from memory, marked as a voice message with its length (a chosen file is not)");
    }

    // A recording in progress holds its route: nothing automatic moves it, a route that is briefly none (the merged
    // conversation read again) does not end it, and only a move to another route does — which then says so.
    private static void HoldsRoute()
    {
        Check(ConversationViewModel.AutomaticRouteMayMove(true, false, false, false, false));
        Check(!ConversationViewModel.AutomaticRouteMayMove(true, false, false, false, hasRecording: true));
        Check(!ConversationViewModel.AutomaticRouteMayMove(true, true, false, false, false) && !ConversationViewModel.AutomaticRouteMayMove(false, false, false, false, false) &&
            !ConversationViewModel.AutomaticRouteMayMove(true, false, true, false, false) && !ConversationViewModel.AutomaticRouteMayMove(true, false, false, true, false));
        Check(!VoiceNoteRules.RouteEndsRecording("messenger:a", null) && !VoiceNoteRules.RouteEndsRecording("messenger:a", "messenger:a"));
        Check(VoiceNoteRules.RouteEndsRecording("messenger:a", "google-direct:a"));
        Check(VoiceNoteRules.RouteChanged.Contains("discarded", StringComparison.Ordinal) && VoiceNoteRules.LeftConversation.Contains("discarded", StringComparison.Ordinal));
        Console.WriteLine("PASS Voice notes: a recording holds its route against automatic moves, survives the route being briefly none, and a real move says it was discarded");
    }

    // A finished recording the composer cannot take just then is kept to be added again; only a changed conversation
    // loses it. And while recording, every other way of staging is refused with a word, so Stop finds the composer as
    // it was.
    private static void KeptWhenRefused()
    {
        Check(VoiceNoteRules.StageRefusal(false, false, false, false) is null);
        Check(VoiceNoteRules.StageRefusal(false, busy: true, false, false) is { Keep: true, Text: VoiceNoteRules.KeptWhileBusy });
        Check(VoiceNoteRules.StageRefusal(false, false, attachmentWaiting: true, false) is { Keep: true, Text: VoiceNoteRules.KeptBesideAttachment });
        Check(VoiceNoteRules.StageRefusal(false, false, false, draftLimit: true) is { Keep: true, Text: VoiceNoteRules.KeptDraftLimit });
        // Busy is not "the conversation changed": that message was the old one, and the recording was thrown away with
        // it.
        Check(VoiceNoteRules.StageRefusal(conversationChanged: true, true, true, true) is { Keep: false, Text: VoiceNoteRules.LeftConversation });
        Check(VoiceNoteRules.Recording.Length > 0 && VoiceNoteRules.KeptWhileBusy.Contains("kept", StringComparison.Ordinal));
        Console.WriteLine("PASS Voice notes: a recording the composer cannot take yet is kept to add again with an accurate reason; only a changed conversation loses it");
    }

    private static void Meter()
    {
        Check(VoiceNoteMeter.Scale(0) == 0 && VoiceNoteMeter.Scale(double.NaN) == 0 && VoiceNoteMeter.Scale(-1) == 0 && VoiceNoteMeter.Scale(1) == 1 && VoiceNoteMeter.Scale(4) == 1);
        Check(Math.Abs(VoiceNoteMeter.Scale(0.1) - 0.6) < 1e-9 && VoiceNoteMeter.Scale(0.003) == 0);
        var meter = new VoiceNoteMeter(4);
        meter.Push(1);
        Check(meter.Levels.SequenceEqual([0, 0, 0, 1]));
        // Rises at once, falls gently, and the older levels slide left.
        meter.Push(0);
        Check(meter.Levels[2] == 1 && Math.Abs(meter.Levels[3] - 0.66) < 1e-9);
        meter.Clear();
        Check(meter.Levels.All(level => level == 0));
        Console.WriteLine("PASS Voice notes: the level meter reads speech on a decibel scale, rises at once and falls gently");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Voice note assertion failed at line {line}"); }

    // Time moves only when a check moves it.
    private sealed class Clock : TimeProvider
    {
        private long ticks = 1_000_000;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }

    // A microphone that writes what it is told, when it is told.
    private sealed class FakeRecorder : IVoiceRecorder
    {
        public VoiceRecorderStart Answer = VoiceRecorderStart.Started;
        public bool ThrowDenied, FinishOk = true, Failing, HoldStart, HoldStop, FileExistedAtStart;
        public byte[] Written = [0x66, 0x74, 0x79, 0x70];
        public double Level;
        public string? Path;
        public int Disposed, Stops;
        private readonly TaskCompletionSource<VoiceRecorderStart> start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseStart(VoiceRecorderStart answer) => start.TrySetResult(answer);
        public void ReleaseStop() => stop.TrySetResult();
        public void WritePartial() { if (Path is not null && File.Exists(Path)) File.WriteAllBytes(Path, [1, 2]); }

        public async Task<VoiceRecorderStart> StartAsync(string path, CancellationToken cancellationToken = default)
        {
            Path = path;
            FileExistedAtStart = File.Exists(path);
            if (ThrowDenied) throw new UnauthorizedAccessException();
            var answer = HoldStart ? await start.Task : Answer;
            if (answer == VoiceRecorderStart.Started) File.WriteAllBytes(path, [0]);
            return answer;
        }
        public double TakeLevel() { var level = Level; Level = 0; return level; }
        public async Task<bool> StopAsync()
        {
            Stops++;
            if (HoldStop) await stop.Task;
            if (!FinishOk || Path is null || !File.Exists(Path)) return false;
            File.WriteAllBytes(Path, Written);
            return true;
        }
        public bool HasFailed => Failing;
        public void Dispose() => Disposed++;
    }
}
