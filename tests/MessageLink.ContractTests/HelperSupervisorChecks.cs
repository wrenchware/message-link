using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.GoogleMessages.Spike;

// The one way a backend's helper comes to be running (HelperSupervisor): started with its scope, greeted, and refused
// in the service's own words when its hello names another protocol, before anything else is asked of it; sealed for a
// restart only while no send is in flight, or past the sends a mark names. Over a stand-in helper (FakeHelper): no
// process, session or account is involved, and the numbers and cookies are synthetic.
internal static class HelperSupervisorChecks
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task RunAsync()
    {
        await GreetsAsync();
        await SealsAsync();
        await VoiceAccountAsync();
        await LineLimitsAsync();
        await FullReadReplyAsync();
        await CutOffErrorAsync();
        await LineCapacityAsync();
        await LineSplitsAsync();
    }

    // A complete reply whose bytes fill whole reads but decode to fewer characters (é is two bytes) arrives while the
    // helper, its output still open, waits for the next request.
    private static async Task FullReadReplyAsync()
    {
        foreach (var size in new[] { 4096, 8192 })
        {
            string? text = null;
            var process = new AnsweringProcess(id =>
            {
                var head = $"{{\"id\":{id},\"result\":\"";
                const string tail = "\"}\n";
                var room = size - head.Length - tail.Length;
                text = (room % 2 == 1 ? "a" : "") + new string('é', room / 2);
                var bytes = Encoding.UTF8.GetBytes(head + text + tail);
                Check(bytes.Length == size, $"a reply of {bytes.Length} bytes, not {size}");
                return bytes;
            });
            await using var connection = HelperConnection.Over(process, "reply-helper");
            var reply = connection.CallAsync("ui.chats", null, None);
            Check(await Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(2))) == reply, $"a {size}-byte reply did not arrive while the helper waited");
            Check((await reply).GetString() == text, "the reply's text came back changed");
        }
        Console.WriteLine("PASS A helper's reply that fills whole reads with multi-byte characters arrives while its output stays open");
    }

    // A last stderr line cut off inside a character keeps the replacement character, as StreamReader.ReadLineAsync gave it.
    private static async Task CutOffErrorAsync()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var said = new LineProcess(new SyntheticStream(0, 0, [], open.Task), new SyntheticStream(0, 0, [.. "boom "u8, 0xC3], open.Task));
        await using var connection = HelperConnection.Over(said, "line-helper");
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Disconnected += () => gone.TrySetResult();
        open.SetResult();
        await gone.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Check(connection.LastError == "the helper closed its output: boom �", "the cut-off character's replacement was lost: " + connection.LastError?.Replace('�', '?'));
        Console.WriteLine("PASS A helper's last stderr line cut off inside a character ends in a replacement character");
    }

    // After one valid line of nearly 8 MB the reader keeps nothing of its size: what it holds goes with the line.
    private static async Task LineCapacityAsync()
    {
        const int Line = 8 * 1024 * 1024 - 1;
        var lines = new HelperLineReader(new SyntheticStream(Line, (byte)'a', "\n"u8.ToArray(), Task.CompletedTask), 8 * 1024 * 1024, skipRest: false);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var length = await LengthOfNextAsync(lines);
        var kept = GC.GetTotalMemory(forceFullCollection: true) - before;
        GC.KeepAlive(lines);
        Check(length == Line && kept < 4L << 20, $"kept {kept} bytes after a line of {length} characters");
        Console.WriteLine("PASS A helper line reader keeps nothing of a long line's size once the line is read");
    }

    private static async Task<int> LengthOfNextAsync(HelperLineReader lines) => (await lines.ReadLineAsync(None))!.Length;

    // Lines end as StreamReader.ReadLineAsync ends them, wherever the pipe's reads fall: \n, \r, or \r\n split across two
    // reads; an empty line; a character split across reads; a last line with no end, then nothing.
    private static async Task LineSplitsAsync()
    {
        var pipe = new FakePipe();
        // é is C3 A9 in UTF-8.
        foreach (var chunk in new[] { "a\r"u8.ToArray(), "\nb\rc\n\nx"u8.ToArray(),[0xC3], [0xA9], "y\r\nlast"u8.ToArray() }) pipe.Send(chunk);
        pipe.End();
        var lines = new HelperLineReader(pipe, 100, skipRest: false);
        var read = new List<string?>();
        for (var i = 0; i < 7; i++) read.Add(await lines.ReadLineAsync(None));
        Check(read.SequenceEqual(["a", "b", "c", "", "xéy", "last", null]), string.Join(" / ", read));
        Console.WriteLine("PASS A helper's lines end at \\n, \\r and \\r\\n wherever its reads fall, and a character split across reads stays whole");
    }

    // A helper whose output is a pipe that stays open: each request is answered on it by reply(id), and it ends only
    // when the connection closes the helper's input.
    private sealed class AnsweringProcess : IHelperProcess
    {
        private readonly FakePipe output = new();
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<long, byte[]> reply;

        public AnsweringProcess(Func<long, byte[]> reply)
        {
            this.reply = reply;
            Input = new Requests(this);
        }

        public TextWriter Input { get; }
        public Stream Output => output;
        public Stream Errors => Stream.Null;
        public bool HasExited => ended.Task.IsCompleted;
        public int Id => 0;
        public DateTime ExitTime => DateTime.Now;
        public int ExitCode => 0;
        public void Kill() => End();
        public Task WaitForExitAsync(CancellationToken cancellationToken) => ended.Task.WaitAsync(cancellationToken);
        public void Dispose() => End();

        private void End()
        {
            output.End();
            ended.TrySetResult();
        }

        private sealed class Requests(AnsweringProcess process) : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
            public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
            {
                using var request = JsonDocument.Parse(buffer.ToString());
                process.output.Send(process.reply(request.RootElement.GetProperty("id").GetInt64()));
                return Task.CompletedTask;
            }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            protected override void Dispose(bool disposing) { if (disposing) process.End(); base.Dispose(disposing); }
        }
    }

    // A helper's line is bounded as it is read, not after: a 64 MB stdout line with no end fails the connection having
    // read little past the 8 MB limit, and a 64 MB stderr line keeps its first 200 characters without holding the rest.
    private static async Task LineLimitsAsync()
    {
        const long Huge = 64L << 20;
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new SyntheticStream(Huge, (byte)'a', [], open.Task);
        var failed = new LineProcess(output, Stream.Null);
        await using (var connection = HelperConnection.Over(failed, "line-helper"))
        {
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Disconnected += () => gone.TrySetResult();
            open.SetResult();
            await gone.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Check(connection.LastError == "the connection to the helper failed (IOException)", connection.LastError);
            // One byte a character: the limit is 8 M characters, so more than 8 MB is read, and not much more.
            Check(output.Given > 8L << 20 && output.Given < 12L << 20, $"read {output.Given} bytes of a line past the 8 MB limit");
        }

        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new SyntheticStream(Huge, (byte)'b', "\nwhy it stopped\n"u8.ToArray(), opened.Task);
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var said = new LineProcess(Stream.Null, errors);
        await using (var connection = HelperConnection.Over(said, "line-helper"))
        {
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Disconnected += () => gone.TrySetResult();
            opened.SetResult();
            await gone.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Check(connection.LastError == "the helper closed its output: " + new string('b', 200) + " | why it stopped", "stderr's lines were not kept as the first 200 characters of each");
        }
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        Check(errors.Given == Huge + 16 && allocated < 16L << 20, $"allocated {allocated} bytes reading a 64 MB stderr line");
        Console.WriteLine("PASS A helper's stdout line past 8 MB fails the connection without reading the rest, and a long stderr line keeps its first 200 characters without being held whole");
    }

    // A helper whose two streams are given and which has already stopped: nothing is waited for on close.
    private sealed class LineProcess(Stream output, Stream errors) : IHelperProcess
    {
        public TextWriter Input { get; } = TextWriter.Null;
        public Stream Output => output;
        public Stream Errors => errors;
        public bool HasExited => true;
        public int Id => 0;
        public DateTime ExitTime => DateTime.Now;
        public int ExitCode => 0;
        public void Kill() { }
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }

    // <paramref name="length"/> bytes of <paramref name="fill"/>, then <paramref name="tail"/>, made as they are read
    // and counted, so a 64 MB line costs nothing until someone holds it.
    private sealed class SyntheticStream(long length, byte fill, byte[] tail, Task open) : Stream
    {
        public long Given { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await open.WaitAsync(cancellationToken);
            return Read(buffer.Span);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var n = 0;
            if (Given < length)
            {
                n = (int)Math.Min(buffer.Length, length - Given);
                buffer[..n].Fill(fill);
            }
            else if (Given - length < tail.Length)
            {
                n = (int)Math.Min(buffer.Length, tail.Length - (Given - length));
                tail.AsSpan((int)(Given - length), n).CopyTo(buffer);
            }
            Given += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static Func<string, JsonElement, CancellationToken, Task<object?>> Hello(object? said) => (method, _, _) =>
        method == "hello" ? Task.FromResult(said) : Task.FromResult<object?>(new { });

    private static async Task GreetsAsync()
    {
        var helpers = new FakeHelper(Hello(new { protocol = 4 }));
        var supervisor = helpers.Supervisor("messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));
        await using (var started = await supervisor.StartAsync("messenger:", null, None))
        {
            Check(started.Scope == "messenger:" && supervisor.Installed);
            await supervisor.GreetAsync(started, None);
            Check(helpers.Started.Single().Asked.SequenceEqual(["hello"]));
        }
        // A renewal's helper is nobody's in Connection health: it has no scope.
        await using (var renewal = await supervisor.StartAsync(null, null, None)) Check(renewal.Scope is null);
        helpers.IsInstalled = false;
        Check(!supervisor.Installed);

        // Another protocol, none, or no hello an object: the service's own refusal, and nothing more is asked.
        foreach (var said in new object?[] { new { protocol = 3 }, new { version = 4 }, new { protocol = "4" }, 4, null })
        {
            var other = new FakeHelper(Hello(said));
            var refusing = other.Supervisor("instagram-helper", 2, () => new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unsupported, "out of date"), "--app");
            await using var started = await refusing.StartAsync("instagram:", null, None);
            try { await refusing.GreetAsync(started, None); Check(false, "a hello naming another protocol was accepted: " + JsonSerializer.Serialize(said)); }
            catch (MessageLink.Core.Backend.BackendException refused) { Check(refused.Message == "out of date"); }
            Check(other.Started.Single().Asked.SequenceEqual(["hello"]));
        }
        Console.WriteLine("PASS A helper starts with its scope and is greeted; one whose hello names another protocol is refused in its service's words before anything else is asked");
    }

    private static async Task SealsAsync()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await gate.Task.WaitAsync(token);
            return method == "hello" ? new { protocol = 4 } : new { };
        });
        var supervisor = helpers.Supervisor("messenger-helper", 4, () => new InvalidOperationException("unsupported_protocol"));
        await using var helper = await supervisor.StartAsync("messenger:", null, None);
        await supervisor.GreetAsync(helper, None);
        HelperConnection? current = helper;
        var target = HelperSupervisor.Target("messenger", () => current, () => null, (_, _) => Task.FromResult<string?>(null));
        Check(target.MutationsInFlight == 0 && target.Mark is not null);

        var first = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        for (var i = 0; i < 200 && target.MutationsInFlight == 0; i++) await Task.Delay(5);
        var mark = target.Mark;
        Check(target.MutationsInFlight == 1 && mark is not null);
        // Unforced, never under a send; and nothing is changed: the helper still takes calls.
        Check(!HelperSupervisor.Seal(helper, force: false, through: null));
        await helper.CallAsync("ui.chats", null, None);
        // A yes covers the sends it was asked about, not one that began after.
        var second = helper.CallAsync("ui.sendText", new { text = "synthetic" }, None);
        for (var i = 0; i < 200 && target.MutationsInFlight < 2; i++) await Task.Delay(5);
        Check(target.Mark != mark && !HelperSupervisor.Seal(helper, force: true, through: mark));
        Check(HelperSupervisor.Seal(helper, force: true, through: target.Mark));
        // Sealed: a call fails before it is written, and the helper is not asked it.
        var asked = helpers.Started.Single().Asked.Count;
        try { await helper.CallAsync("ui.chats", null, None); Check(false, "a sealed helper took a call"); }
        catch (Exception) { }
        Check(helpers.Started.Single().Asked.Count == asked);
        gate.SetResult();
        foreach (var send in new[] { first, second }) try { await send; } catch (Exception) { }
        // No helper, no sends and no mark.
        current = null;
        Check(target.MutationsInFlight == 0 && target.Mark is null);
        Console.WriteLine("PASS A restart seals a helper only with no send in flight, or past exactly the sends its mark names, and reads them from whichever helper is current");
    }

    // A whole Voice account start through its supervisor, as a restore makes it: the account's scope before login, the
    // hello checked, then login and connect; a helper that speaks another protocol is never handed the cookies.
    private static async Task VoiceAccountAsync()
    {
        const string key = "0123456789abcdef";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helpers = new FakeHelper(async (method, _, token) =>
        {
            if (method == "ui.sendText") await gate.Task.WaitAsync(token);
            return method switch
            {
                "hello" => new { protocol = 1 },
                "login" => new { number = "+15550100", attempt = "saved" },
                "ui.chats" => Array.Empty<object>(),
                _ => new { },
            };
        });
        var protector = new TestKit.XorProtector();
        await using (var owner = new GoogleVoiceAccounts(null!, protector) { Helpers = helpers.Supervisor("gvoice-helper", 1, () => new InvalidOperationException("unsupported_protocol")) })
        {
            await using var account = new GoogleVoiceAccount(owner, null);
            await account.StartAsync(new() { ["SID"] = "synthetic" }, key, None);
            var helper = helpers.Started.Single();
            Check(account.IsConnected && helper.Asked.SequenceEqual(["hello", "login", "connect", "ui.chats"]) && account.ConversationCount == 0, string.Join(",", helper.Asked));
            Check(HelperConnection.Snapshot().Any(status => status.Scope == $"gvoice:{key}:" && status.Name == "gvoice-helper"));
            // Connection health's Restart: not while a send is in flight on it, and then the helper is let go.
            var send = account.CallAsync("ui.sendText", new { text = "synthetic" }, None);
            for (var i = 0; i < 200 && account.Helper?.OwnMutationsInFlight == 0; i++) await Task.Delay(5);
            Check(!await account.StopForRestartAsync(force: false) && account.IsConnected);
            gate.SetResult();
            try { await send; } catch (Exception) { }
            // The answer reaches the caller before the count of sends in flight is taken down, on its own continuation.
            for (var i = 0; i < 200 && account.Helper?.OwnMutationsInFlight > 0; i++) await Task.Delay(5);
            Check(await account.StopForRestartAsync(force: false) && !account.IsConnected && account.Helper is null && helper.HasExited);
        }

        var other = new FakeHelper(Hello(new { protocol = 2 }));
        await using (var owner = new GoogleVoiceAccounts(null!, protector) { Helpers = other.Supervisor("gvoice-helper", 1, () => new InvalidOperationException("unsupported_protocol")) })
        {
            await using var account = new GoogleVoiceAccount(owner, null);
            try { await account.StartAsync(new() { ["SID"] = "synthetic" }, key, None); Check(false, "a helper of another protocol was signed in"); }
            catch (InvalidOperationException refused) { Check(refused.Message == "unsupported_protocol"); }
            Check(other.Started.Single().Asked.SequenceEqual(["hello"]) && !account.IsConnected);
        }
        Console.WriteLine("PASS A Voice account starts through its supervisor with its scope before login, and a helper of another protocol is never handed its cookies");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HelperSupervisorChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
