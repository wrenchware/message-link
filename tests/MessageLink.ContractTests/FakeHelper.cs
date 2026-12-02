using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.GoogleMessages.Spike;

// A helper with no process behind it (HelperSupervisor's launcher seam): the connection is a real HelperConnection,
// with its requests, mutations, seal, registry and close, and the other end of its pipes is a handler here that answers
// each method. A handler that throws answers with the exception's message as the helper's error code. Nothing here
// starts a process.
internal sealed class FakeHelper(Func<string, JsonElement, CancellationToken, Task<object?>> answer) : IHelperLauncher
{
    private readonly List<FakeHelperProcess> started = [];
    public bool IsInstalled { get; set; } = true;
    public IReadOnlyList<FakeHelperProcess> Started { get { lock (started) return [.. started]; } }

    /// <summary>A supervisor whose helpers are these: the service's executable name, protocol and refusal as the
    /// backend has them.</summary>
    public HelperSupervisor Supervisor(string executable, int protocol, Func<Exception> outOfDate, string? arguments = null) =>
        new(executable, protocol, outOfDate, arguments, this);

    public bool Installed(string executable) => IsInstalled;

    public Task<HelperConnection> StartAsync(string executable, string? arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var process = new FakeHelperProcess(answer);
        lock (started) started.Add(process);
        return Task.FromResult(HelperConnection.Over(process, executable));
    }
}

internal sealed class FakeHelperProcess : IHelperProcess
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly Channel<string> output = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<string, JsonElement, CancellationToken, Task<object?>> answer;
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> asked = [];

    public FakeHelperProcess(Func<string, JsonElement, CancellationToken, Task<object?>> answer)
    {
        this.answer = answer;
        Input = new Lines(this);
        Output = new Reader(output.Reader);
    }

    public TextWriter Input { get; }
    public TextReader Output { get; }
    public TextReader Errors { get; } = new StringReader("");
    public bool HasExited => ended.Task.IsCompleted;
    public int Id => 0;
    public DateTime ExitTime => DateTime.Now;
    public int ExitCode => 0;
    /// <summary>Every method asked of this helper, in order.</summary>
    public IReadOnlyList<string> Asked { get { lock (asked) return [.. asked]; } }

    public void Kill() => End();
    public Task WaitForExitAsync(CancellationToken cancellationToken) => ended.Task.WaitAsync(cancellationToken);
    public void Dispose() => End();

    /// <summary>An event the helper sends of its own accord.</summary>
    public void Emit(string kind, object? data) => output.Writer.TryWrite(JsonSerializer.Serialize(new { @event = kind, result = data }, Web));

    // As a helper does when its input ends: it stops, and its output with it.
    private void End()
    {
        stop.Cancel();
        output.Writer.TryComplete();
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
        _ = Task.Run(async () =>
        {
            string reply;
            try { reply = JsonSerializer.Serialize(new { id = number, result = await answer(name, parameters, stop.Token) }, Web); }
            catch (Exception failure) { reply = JsonSerializer.Serialize(new { id = number, error = failure.Message }, Web); }
            output.Writer.TryWrite(reply);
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

    private sealed class Reader(ChannelReader<string> lines) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (await lines.WaitToReadAsync(cancellationToken)) if (lines.TryRead(out var line)) return line;
            return null;
        }
    }
}
