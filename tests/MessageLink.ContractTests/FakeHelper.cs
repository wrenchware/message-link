using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.App.Services.Helpers;

// A helper with no process behind it (HelperSlot's launcher seam): the connection is a real HelperConnection,
// with its requests, mutations, seal, registry and close, and the other end of its pipes is a handler here that answers
// each method. A handler that throws answers with the exception's message as the helper's error code. Nothing here
// starts a process.
internal sealed class FakeHelper(Func<string, JsonElement, CancellationToken, Task<object?>> answer) : IHelperLauncher
{
    private readonly List<FakeHelperProcess> started = [];
    public bool IsInstalled { get; set; } = true;
    public IReadOnlyList<FakeHelperProcess> Started { get { lock (started) return [.. started]; } }

    /// <summary>A helper slot whose helpers are these: the service's name, executable, protocol and refusal as the
    /// backend has them.</summary>
    public HelperSlot Slot(string name, string executable, int protocol, Func<Exception> outOfDate, string? arguments = null) =>
        new(name, executable, protocol, outOfDate, (code, _) => new InvalidOperationException(code), arguments) { Launcher = this };

    public bool Installed(string executable) => IsInstalled;

    /// <summary>Run as each helper starts, before its process exists: a check's moment inside a launch, or the refusal
    /// a system gives (a Win32Exception thrown here).</summary>
    public Func<Task>? Starting { get; set; }

    public async Task<HelperConnection> StartAsync(string executable, string? arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Starting is { } starting) await starting();
        var process = new FakeHelperProcess(answer);
        lock (started) started.Add(process);
        return HelperConnection.Over(process, executable);
    }
}

internal sealed class FakeHelperProcess : IHelperProcess
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly FakePipe output = new();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<string, JsonElement, CancellationToken, Task<object?>> answer;
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> asked = [];

    public FakeHelperProcess(Func<string, JsonElement, CancellationToken, Task<object?>> answer)
    {
        this.answer = answer;
        Input = new Lines(this);
    }

    public TextWriter Input { get; }
    public Stream Output => output;
    public Stream Errors => Stream.Null;
    public bool HasExited => ended.Task.IsCompleted;
    public int Id => 0;
    public DateTime ExitTime => DateTime.Now;
    public int ExitCode => 0;
    /// <summary>Every method asked of this helper, in order.</summary>
    public IReadOnlyList<string> Asked { get { lock (asked) return [.. asked]; } }
    /// <summary>Each call as its frame is written, with its parameters, on the caller's thread: a check that keeps its
    /// own clock reads it at the moment the call went.</summary>
    public event Action<string, JsonElement>? Heard;

    public void Kill() => End();
    public Task WaitForExitAsync(CancellationToken cancellationToken) => ended.Task.WaitAsync(cancellationToken);
    public void Dispose() => End();

    /// <summary>An event the helper sends of its own accord.</summary>
    public void Emit(string kind, object? data) => Say(JsonSerializer.Serialize(new { @event = kind, result = data }, Web));

    // One frame, a line of UTF-8 written to the pipe at once, as a helper writes it.
    private void Say(string frame) => output.Send(Encoding.UTF8.GetBytes(frame + "\n"));

    // As a helper does when its input ends: it stops, and its output with it.
    private void End()
    {
        stop.Cancel();
        output.End();
        ended.TrySetResult();
    }

    private void Received(string frame)
    {
        using var document = JsonDocument.Parse(frame);
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id) || !root.TryGetProperty("method", out var method)) return;
        var number = id.GetInt32();
        var name = method.GetString() ?? "";
        var parameters = root.TryGetProperty("params", out var given) ? given.Clone() : default;
        lock (asked) asked.Add(name);
        Heard?.Invoke(name, parameters);
        _ = Task.Run(async () =>
        {
            string reply;
            try { reply = JsonSerializer.Serialize(new { id = number, result = await answer(name, parameters, stop.Token) }, Web); }
            catch (Exception failure) { reply = JsonSerializer.Serialize(new { id = number, error = failure.Message }, Web); }
            Say(reply);
        });
    }

    private sealed class Lines(FakeHelperProcess process) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            process.Received(buffer.ToString());
            return Task.CompletedTask;
        }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        protected override void Dispose(bool disposing) { if (disposing) process.End(); base.Dispose(disposing); }
    }
}

// The reading end of a pipe, as a helper's output is: a read returns what has been sent and not yet read, up to the
// buffer's size, and waits only while there is nothing; the stream ends once the writer has ended it.
internal sealed class FakePipe : Stream
{
    private readonly Channel<byte[]> sent = Channel.CreateUnbounded<byte[]>();
    private ReadOnlyMemory<byte> pending;

    public void Send(ReadOnlySpan<byte> bytes) => sent.Writer.TryWrite(bytes.ToArray());
    public void End() => sent.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (pending.IsEmpty)
        {
            if (!await sent.Reader.WaitToReadAsync(cancellationToken)) return 0;
            if (sent.Reader.TryRead(out var chunk)) pending = chunk;
        }
        var n = Math.Min(buffer.Length, pending.Length);
        pending.Span[..n].CopyTo(buffer.Span);
        pending = pending[n..];
        return n;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

// A stand-in put in place unready, as a check's fixture: started, adopted with its events and greeted, with none of a
// connect attempt's rules (HelperSlot.AttemptAsync); the checks of those rules go through the attempt.
internal static class HelperStandIns
{
    public static async Task<HelperConnection> StandInAsync(this HelperSlot slot, string? scope, HelperEvents events, CancellationToken cancellationToken)
    {
        var started = await slot.LaunchAsync(scope, null, cancellationToken);
        slot.Adopt(started, events);
        await started.CallAsync("hello", null, cancellationToken);
        return started;
    }
}
