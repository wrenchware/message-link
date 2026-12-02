using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MessageLink.SampleServer;

/// <summary>
/// Hermes's runs API as v0.23.5 serves it under session authority (docs/PROVIDERS.md, Hermes), in this process: the sample's made-up Hermes and the harness's
/// fake both answer turns with it. <c>POST runs</c> admits a run (an <c>Idempotency-Key</c> repeated with the same body answers the same run); its events
/// stream as <c>id: n</c> / <c>data: {...}</c> frames with the name in <c>event</c>, resumed after <c>Last-Event-ID</c>; <c>GET runs/{id}</c> reports its
/// status, output and pending approvals; <c>stop</c>, <c>approval</c> and <c>resolve-unknown</c> act on it; <c>capabilities</c> says whether keys are durable.
/// What a run does is <see cref="Produce"/>'s: it writes events with <see cref="Run.Emit"/> and the helpers beside it.
/// </summary>
internal sealed class FakeHermesRuns
{
    /// <summary>Runs a run's turn: called once a run is admitted, on its own task.</summary>
    public Func<Run, Task> Produce { get; set; } = run => { run.Complete(""); return Task.CompletedTask; };
    /// <summary>What <c>/v1/capabilities</c> says of the idempotency keys.</summary>
    public bool DurableKeys { get; set; } = true;
    /// <summary>When set, a stop waits here before the run ends cancelled, so a check can see it stopping.</summary>
    public TaskCompletionSource? HoldStop { get; set; }
    public ConcurrentDictionary<string, Run> Runs { get; } = new(StringComparer.Ordinal);
    /// <summary>The run admitted last.</summary>
    public Run? Last { get; private set; }
    private readonly ConcurrentDictionary<string, (string RunId, string Body)> keys = new(StringComparer.Ordinal);

    /// <summary>One run: its request, its events, and how it stands.</summary>
    public sealed class Run
    {
        internal Run(string id, string profile, string session, string body, string text, int pictures, object? tag)
        {
            (Id, Profile, Session, Body, Text, Pictures, Tag) = (id, profile, session, body, text, pictures, tag);
        }

        public string Id { get; }
        public string Profile { get; }
        public string Session { get; }
        /// <summary>The start's body as sent.</summary>
        public string Body { get; }
        /// <summary>The turn's text, and how many pictures came with it.</summary>
        public string Text { get; }
        public int Pictures { get; }
        /// <summary>Whatever the host gave the start (the harness's record of the request).</summary>
        public object? Tag { get; }
        public string AdmissionId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        public long Generation { get; } = 1;
        /// <summary><c>running</c>, <c>completed</c>, <c>failed</c>, <c>cancelled</c> or <c>unknown</c>.</summary>
        public string Status { get; private set; } = "running";
        public string Output { get; private set; } = "";
        public bool Ended => Status is "completed" or "failed" or "cancelled";
        /// <summary>Hermes dropped the run's events (its buffer's time ran out, or it restarted): they answer 404.</summary>
        public bool EventsGone { get; private set; }
        /// <summary>Hermes no longer has the run at all: its status answers 404 too.</summary>
        public bool Forgotten { get; set; }
        /// <summary>The events before this one are no longer kept: a reader asking for them is told <c>replay.truncated</c>.</summary>
        public long OldestKept { get; private set; }
        public int StopsAsked;
        /// <summary>The highest event written to a reader, -1 before any.</summary>
        public long Delivered => Interlocked.Read(ref delivered);
        /// <summary>The number of the last event written, -1 before any.</summary>
        public long LastSeq { get { lock (sync) return events.Count - 1; } }
        private long delivered = -1;
        public CancellationToken Stopping => stopping.Token;

        private readonly object sync = new();
        private readonly List<(long Seq, string Json)> events = [];
        private readonly StringBuilder words = new();
        private readonly Dictionary<string, (JsonObject Prompt, TaskCompletionSource<string?> Answer)> pending = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource stopping = new();
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource readers = new();

        /// <summary>Writes one event; nothing once the run ended. A terminal one settles the run (run.completed without an output takes the words so far).</summary>
        public void Emit(JsonObject payload)
        {
            lock (sync)
            {
                if (Ended || Status == "unknown") return;
                var name = payload["event"]?.GetValue<string>();
                if (name == "message.delta") words.Append(payload["delta"]?.GetValue<string>());
                if (name is "run.completed" or "run.failed" && payload["output"] is null) payload["output"] = words.ToString();
                payload["run_id"] = Id;
                payload["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                payload["seq"] = events.Count;
                events.Add((events.Count, payload.ToJsonString()));
                switch (name)
                {
                    case "run.completed": (Status, Output) = ("completed", payload["output"]!.GetValue<string>()); break;
                    case "run.failed": (Status, Output) = ("failed", payload["output"]!.GetValue<string>()); break;
                    case "run.cancelled" or "run.interrupted": Status = "cancelled"; break;
                }
                if (Ended) foreach (var (_, (_, answer)) in pending) answer.TrySetResult(null);
                if (Ended) pending.Clear();
                Pulse();
            }
        }

        public void Delta(string text) => Emit(new JsonObject { ["event"] = "message.delta", ["delta"] = text });
        public void Tool(string tool, string preview) => Emit(new JsonObject { ["event"] = "tool.started", ["tool"] = tool, ["preview"] = preview, ["tool_call_id"] = "call_" + tool });
        public void ToolDone(string tool) => Emit(new JsonObject { ["event"] = "tool.completed", ["tool"] = tool, ["duration"] = 0, ["error"] = false, ["tool_call_id"] = "call_" + tool, ["preview"] = "" });
        public void Complete(string? output = null) => Emit(new JsonObject
        {
            ["event"] = "run.completed", ["completed"] = true, ["partial"] = false, ["interrupted"] = false, ["output"] = output, ["session_id"] = Session,
        });

        /// <summary>
        /// Holds a command for approval as Hermes does (<c>approval.request</c>, listed in the status's <c>pending_controls</c>) and waits for its answer:
        /// <c>once</c> or <c>deny</c>, or null when the run ended, was stopped or <paramref name="wait"/> ran out.
        /// </summary>
        public async Task<string?> AskAsync(string promptId, string command, string description, TimeSpan? wait)
        {
            var prompt = new JsonObject
            {
                ["kind"] = "approval", ["prompt_id"] = promptId, ["execution_generation"] = Generation, ["command"] = command, ["description"] = description,
                ["choices"] = new JsonArray("once", "session", "always", "deny"),
            };
            if (wait is { } w) prompt["timeout_s"] = w.TotalSeconds;
            var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (sync)
            {
                if (Ended) return null;
                pending[promptId] = (prompt, answer);
            }
            var request = (JsonObject)prompt.DeepClone();
            request["event"] = "approval.request";
            Emit(request);
            using var stopped = Stopping.Register(() => answer.TrySetResult(null));
            var said = wait is { } limit ? await Task.WhenAny(answer.Task, Task.Delay(limit)).ConfigureAwait(false) == answer.Task ? answer.Task.Result : null : await answer.Task.ConfigureAwait(false);
            Settle(promptId);
            return said;
        }

        /// <summary>Lists a command as held without waiting for it (the harness's scripts go on past their approval requests).</summary>
        public void Hold(JsonObject request)
        {
            var prompt = (JsonObject)request.DeepClone();
            prompt.Remove("event");
            prompt["kind"] = "approval";
            lock (sync)
            {
                if (Ended) return;
                var id = prompt["prompt_id"]?.GetValue<string>() ?? "";
                pending[id] = (prompt, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            Emit(request);
        }

        /// <summary>Hermes stops holding the command, and says so (<c>approval.settled</c>).</summary>
        public void Settle(string promptId)
        {
            lock (sync) { if (!pending.Remove(promptId)) return; }
            Emit(new JsonObject { ["event"] = "approval.settled", ["prompt_id"] = promptId, ["execution_generation"] = Generation });
        }

        internal (bool Found, string? Choice) Answer(string promptId, long generation, string choice)
        {
            TaskCompletionSource<string?> answer;
            lock (sync)
            {
                if (!pending.TryGetValue(promptId, out var held) || generation != Generation) return (false, null);
                pending.Remove(promptId);
                answer = held.Answer;
            }
            answer.TrySetResult(choice);
            Emit(new JsonObject { ["event"] = "approval.settled", ["prompt_id"] = promptId, ["execution_generation"] = Generation });
            return (true, choice);
        }

        /// <summary>The connections reading the run's events break now; the run goes on.</summary>
        public void Cut()
        {
            lock (sync)
            {
                readers.Cancel();
                readers = new();
            }
        }

        /// <summary>The events are dropped, as Hermes drops them 300 s after a run started with nobody reading, or when it restarts.</summary>
        public void Drop()
        {
            lock (sync) EventsGone = true;
            Cut();
        }

        /// <summary>Only the events from <paramref name="seq"/> on are kept.</summary>
        public void Truncate(long seq) { lock (sync) OldestKept = seq; }

        /// <summary>Hermes crashed under the run: it is left <c>unknown</c> until resolved, and its events are gone.</summary>
        public void Crash()
        {
            lock (sync)
            {
                if (Ended) return;
                Status = "unknown";
                foreach (var (_, (_, answer)) in pending) answer.TrySetResult(null);
                pending.Clear();
            }
            Drop();
            stopping.Cancel();
        }

        internal bool Resolve()
        {
            lock (sync)
            {
                if (Status != "unknown") return false;
                Status = "cancelled";
                Pulse();
                return true;
            }
        }

        internal void Stop()
        {
            Interlocked.Increment(ref StopsAsked);
            stopping.Cancel();
        }

        internal void Cancelled() => Emit(new JsonObject { ["event"] = "run.cancelled", ["completed"] = false, ["partial"] = false, ["interrupted"] = true, ["turn_exit_reason"] = "interrupted", ["session_id"] = Session });

        internal JsonObject Projection()
        {
            lock (sync)
            {
                var status = Status == "running" && pending.Count > 0 ? "waiting_for_approval" : Status;
                return new JsonObject
                {
                    ["object"] = "hermes.run", ["run_id"] = Id, ["status"] = status, ["session_id"] = Session, ["admission_id"] = AdmissionId,
                    ["execution_generation"] = Generation, ["output"] = Ended ? Output : "", ["usage"] = new JsonObject(),
                    ["pending_controls"] = new JsonArray([.. pending.Values.Select(p => (JsonNode)p.Prompt.DeepClone())]),
                };
            }
        }

        private void Pulse() => Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        internal async Task WriteAsync(PipeWriter writer, long after)
        {
            async Task Write(string text)
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            CancellationToken cut;
            lock (sync) cut = readers.Token;
            try
            {
                await Write(": open\n\n").ConfigureAwait(false);
                var next = after + 1;
                if (next < OldestKept)
                {
                    await Write("data: " + new JsonObject { ["event"] = "replay.truncated", ["run_id"] = Id, ["oldest_retained_seq"] = OldestKept }.ToJsonString() + "\n\n").ConfigureAwait(false);
                    next = OldestKept;
                }
                while (!cut.IsCancellationRequested)
                {
                    Task wait;
                    List<(long Seq, string Json)> fresh;
                    bool done;
                    lock (sync)
                    {
                        wait = changed.Task;
                        fresh = [.. events.Where(e => e.Seq >= next)];
                        done = Ended || Status == "unknown";
                    }
                    foreach (var (seq, json) in fresh)
                    {
                        if (cut.IsCancellationRequested) return;
                        await Write($"id: {seq}\ndata: {json}\n\n").ConfigureAwait(false);
                        if (seq > Interlocked.Read(ref delivered)) Interlocked.Exchange(ref delivered, seq);
                        next = seq + 1;
                    }
                    if (done) { await Write(": stream closed\n\n").ConfigureAwait(false); return; }
                    await Task.WhenAny(wait, Task.Delay(Timeout.Infinite, cut)).ConfigureAwait(false);
                }
            }
            catch (Exception failure) when (failure is IOException or InvalidOperationException or OperationCanceledException) { }
            finally { await writer.CompleteAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>
    /// Answers a request under <c>/v1/</c> (<paramref name="route"/>, the path after it) when it is one of the runs API's; null when it isn't. The caller has
    /// checked the profile's key. <paramref name="tag"/> goes with a started run.
    /// </summary>
    public async Task<HttpResponseMessage?> AnswerAsync(HttpRequestMessage request, string profile, string route, string body, object? tag = null,
        Action? lose = null)
    {
        var parts = route.Split('/');
        var post = request.Method == HttpMethod.Post;
        if (route == "capabilities" && !post)
            return Json(HttpStatusCode.OK, new JsonObject { ["object"] = "hermes.capabilities", ["features"] = new JsonObject { ["runs_idempotency"] = new JsonObject { ["durable"] = DurableKeys } } });
        if (route == "runs" && post) return Start(request, profile, body, tag, lose);
        if (parts is not ["runs", var id, ..] || !Runs.TryGetValue(id, out var run) || run.Profile != profile || run.Forgotten)
            return parts is ["runs", ..] ? Json(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["message"] = "Run not found", ["code"] = "run_not_found" } }) : null;
        switch (parts.Length == 2 ? "" : parts[2], post)
        {
            case ("", false):
                return Json(HttpStatusCode.OK, run.Projection());
            case ("events", false):
            {
                if (run.EventsGone) return Json(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["message"] = "Run not found", ["code"] = "run_not_found" } });
                var after = request.Headers.TryGetValues("Last-Event-ID", out var values) && long.TryParse(values.FirstOrDefault(), out var seq) ? seq : -1;
                var pipe = new Pipe();
                _ = Task.Run(() => run.WriteAsync(pipe.Writer, after));
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) };
                response.Content.Headers.ContentType = new("text/event-stream");
                return response;
            }
            case ("stop", true):
            {
                if (run.Status == "unknown") return Error(HttpStatusCode.Conflict, "unknown_execution");
                if (run.Ended) return Json(HttpStatusCode.OK, run.Projection());
                run.Stop();
                var hold = HoldStop;
                _ = Task.Run(async () => { if (hold is not null) await hold.Task.ConfigureAwait(false); run.Cancelled(); });
                return Json(HttpStatusCode.OK, new JsonObject { ["run_id"] = run.Id, ["status"] = "stopping", ["admission_id"] = run.AdmissionId });
            }
            case ("approval", true):
            {
                JsonObject? answer = null;
                try { answer = JsonNode.Parse(body) as JsonObject; } catch (System.Text.Json.JsonException) { }
                if (answer is null || answer.Count != 3 || answer["request_id"]?.GetValue<string>() is not { } prompt
                    || answer["execution_generation"] is not JsonValue g || !g.TryGetValue<long>(out var generation)
                    || answer["choice"]?.GetValue<string>() is not { } choice || choice is not ("once" or "deny"))
                    return Error(HttpStatusCode.BadRequest, "invalid_params");
                var (found, _) = run.Answer(prompt, generation, choice);
                return Json(HttpStatusCode.OK, new JsonObject { ["run_id"] = run.Id, ["status"] = found ? "resolved" : "already_resolved", ["prompt_id"] = prompt });
            }
            case ("resolve-unknown", true):
            {
                JsonObject? said = null;
                try { said = JsonNode.Parse(body) as JsonObject; } catch (System.Text.Json.JsonException) { }
                if (said is null || said.Count != 2 || said["admission_id"]?.GetValue<string>() != run.AdmissionId
                    || said["execution_generation"] is not JsonValue g2 || !g2.TryGetValue<long>(out var at) || at != run.Generation)
                    return Error(HttpStatusCode.BadRequest, "invalid_params");
                return run.Resolve() ? Json(HttpStatusCode.OK, new JsonObject { ["run_id"] = run.Id, ["status"] = "interrupted" }) : Error(HttpStatusCode.Conflict, "admission_conflict");
            }
        }
        return null;
    }

    private HttpResponseMessage Start(HttpRequestMessage request, string profile, string body, object? tag, Action? lose)
    {
        JsonObject? json = null;
        try { json = JsonNode.Parse(body) as JsonObject; } catch (System.Text.Json.JsonException) { }
        if (json is null || json["input"] is null) return Error(HttpStatusCode.BadRequest, "invalid_params");
        // Any model but Hermes's own asks it to switch; this side never names one.
        if (json["model"] is not null) return Error(HttpStatusCode.BadRequest, "invalid_params");
        var key = request.Headers.TryGetValues("Idempotency-Key", out var given) ? given.FirstOrDefault() : null;
        lock (keys)
        {
            if (key is not null && keys.TryGetValue(profile + "\n" + key, out var earlier))
            {
                if (earlier.Body != body) return Error(HttpStatusCode.Conflict, "idempotency_key_conflict");
                var replayed = Json(HttpStatusCode.Accepted, new JsonObject { ["run_id"] = earlier.RunId, ["status"] = "started", ["replayed"] = true });
                replayed.Headers.Add("Idempotency-Replayed", "true");
                return replayed;
            }
            var (text, pictures) = Input(json["input"]!);
            var session = json["session_id"]?.GetValue<string>() ?? "";
            var run = new Run("run_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), profile, session, body, text, pictures, tag);
            Runs[run.Id] = run;
            Last = run;
            if (key is not null) keys[profile + "\n" + key] = (run.Id, body);
            _ = Task.Run(async () =>
            {
                try { await Produce(run).ConfigureAwait(false); }
                catch (Exception failure) when (failure is OperationCanceledException or IOException or InvalidOperationException) { }
            });
            // Admitted, then the connection broke before the answer arrived.
            lose?.Invoke();
            return Json(HttpStatusCode.Accepted, new JsonObject { ["run_id"] = run.Id, ["status"] = "started", ["replayed"] = false });
        }
    }

    // The turn's text and pictures: a string, or one user message whose content is text and image_url parts.
    private static (string Text, int Pictures) Input(JsonNode input)
    {
        if (input is JsonValue value) return (value.GetValue<string>().Trim(), 0);
        var content = (input as JsonArray)?.LastOrDefault()?["content"];
        if (content is JsonValue said) return (said.GetValue<string>().Trim(), 0);
        if (content is JsonArray items)
            return (string.Join(' ', items.Where(p => p?["type"]?.GetValue<string>() == "text").Select(p => p!["text"]?.GetValue<string>() ?? "")).Trim(),
                items.Count(p => p?["type"]?.GetValue<string>() == "image_url"));
        return ("", 0);
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        Json(status, new JsonObject { ["error"] = new JsonObject { ["message"] = code, ["type"] = "invalid_request_error", ["code"] = code } });

    internal static HttpResponseMessage Json(HttpStatusCode status, JsonObject json) =>
        new(status) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
}
