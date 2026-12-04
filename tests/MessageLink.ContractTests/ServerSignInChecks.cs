using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Server.Windows;
using MessageLink.WindowsPlatform;

// Google's sign-in renewal inside MessageLinkServer.exe. The browser itself is WebView2 and the thread is Windows',
// which the harness cannot start, so what is checked here is what is plain C#: the queue contract the browser runs
// through (the same file the app and the server compile), the server's answers to the keeper, and, in the files, that
// the keeper starts only with --restore, that the Windows library names no WinUI or App SDK, and that the app's adapter
// is the pass-through it must be. The thread, the context and the browser themselves are checked by
// `MessageLinkServer.exe --browser-selftest`.
internal static class ServerSignInChecks
{
    public static async Task RunAsync()
    {
        await QueueAsync();
        await ContextAsync();
        await HostAnswersAsync();
        await ReconnectAsync();
        KeeperStartsWithRestore();
        BrowserLibrary();
        AppAdapter();
        SelfTest();
    }

    // A thread that runs what is put on it, one at a time, as a dispatcher queue does. With the context, its awaits
    // come back to it, as the server's do.
    private sealed class PumpQueue : IStaQueue, IDisposable
    {
        private readonly BlockingCollection<Action> work = [];
        private readonly Thread thread;
        public volatile bool Refuse;

        public PumpQueue(bool withContext = true)
        {
            thread = new Thread(() =>
            {
                if (withContext) SynchronizationContext.SetSynchronizationContext(new StaSynchronizationContext(this));
                foreach (var item in work.GetConsumingEnumerable()) item();
            }) { IsBackground = true, Name = "harness-sta" };
            thread.Start();
        }

        public int ThreadId => thread.ManagedThreadId;
        public bool OnThread => Environment.CurrentManagedThreadId == thread.ManagedThreadId;
        public bool TryEnqueue(Action action)
        {
            if (Refuse) return false;
            work.Add(action);
            return true;
        }

        public void Dispose() { work.CompleteAdding(); thread.Join(TimeSpan.FromSeconds(5)); }
    }

    // What the browser asks of the thread it runs on, which the app's adapter and the server's queue both supply
    // (IStaQueue.RunAsync).
    private static async Task QueueAsync()
    {
        using var queue = new PumpQueue();
        // Already on the thread: it runs as it is, before the call returns, as Google Messages' renewals in the window
        // run. The task is the work's own.
        var ranBeforeReturn = false;
        Task<int>? inline = null;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TryEnqueue(() =>
        {
            inline = queue.RunAsync(() => { ranBeforeReturn = true; return Task.FromResult(7); });
            finished.SetResult();
        });
        await finished.Task;
        Check(ranBeforeReturn && inline!.IsCompletedSuccessfully && inline.Result == 7, "on the thread, the work does not run before the call returns");

        // From anywhere else it is queued: it runs on the thread, in order after what is already there.
        Check(!queue.OnThread);
        Check(await queue.RunAsync(() => Task.FromResult(Environment.CurrentManagedThreadId)) == queue.ThreadId, "off the thread, the work does not run on it");
        var order = new List<int>();
        var gate = new ManualResetEventSlim();
        queue.TryEnqueue(() => { gate.Wait(Patience); order.Add(1); });
        var queued = queue.RunAsync(() => { order.Add(2); return Task.FromResult(0); });
        Check(!queued.IsCompleted);
        gate.Set();
        await queued;
        Check(order.SequenceEqual([1, 2]));

        // A failure comes back as the work's own, not as a lost task.
        var failed = queue.RunAsync<int>(() => throw new InvalidOperationException("boom"));
        await Expect.ThrowsAsync<InvalidOperationException>(() => failed);

        // The awaits inside the work come back to the thread because the context says so: without it they resume on the
        // pool, which is the failure the WebView2 objects (bound to the thread that made them) cannot take.
        Check(await queue.RunAsync(async () => { await Task.Delay(15); return Environment.CurrentManagedThreadId; }) == queue.ThreadId, "an await does not come back to the thread");
        using var bare = new PumpQueue(withContext: false);
        Check(await bare.RunAsync(async () => { await Task.Delay(15); return Environment.CurrentManagedThreadId; }) != bare.ThreadId, "the negative control resumed on the thread without a context");

        // A queue that will not take the work (it is closing) cancels it, and the work never runs.
        var ran = false;
        queue.Refuse = true;
        var refused = queue.RunAsync(() => { ran = true; return Task.FromResult(1); });
        Check(refused.IsCanceled);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(30);
        Check(!ran);
        queue.Refuse = false;
        Console.WriteLine("PASS The browser's queue runs work synchronously when already on the thread, queues it from elsewhere, brings awaits back to the thread and cancels what a closing queue refuses");
    }

    private static async Task ContextAsync()
    {
        using var queue = new PumpQueue(withContext: false);
        var context = new StaSynchronizationContext(queue);
        var ranOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ => ranOn.SetResult(Environment.CurrentManagedThreadId), null);
        Check(await ranOn.Task == queue.ThreadId, "Post did not run on the thread");
        // Send is run in place on the thread and refused from anywhere else: blocking another thread on this one is how
        // a deadlock starts.
        var sentOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TryEnqueue(() => context.Send(_ => sentOn.SetResult(Environment.CurrentManagedThreadId), null));
        Check(await sentOn.Task == queue.ThreadId);
        Check(Throws<NotSupportedException>(() => context.Send(_ => { }, null)));
        // A copy posts to the same thread (async flow makes copies).
        var copyOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.CreateCopy().Post(_ => copyOn.SetResult(Environment.CurrentManagedThreadId), null);
        Check(await copyOn.Task == queue.ThreadId);
        // A closing queue drops a post without throwing, as the window's dispatcher does.
        queue.Refuse = true;
        var dropped = false;
        context.Post(_ => dropped = true, null);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(30);
        Check(!dropped);
        Console.WriteLine("PASS The synchronization context posts to its thread, runs a Send on it in place, refuses one from elsewhere and drops what a closing queue refuses");
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static ClientStateParams Stated(bool busy) => new(true, busy, [], false);

    // The questions the keeper asks of its server, answered from the server's own state.
    private static async Task HostAnswersAsync()
    {
        using var queue = new PumpQueue();
        var clients = new ServerClientState();
        using var stop = new CancellationTokenSource();
        var lines = new List<string>();
        var host = new ServerSignInHost(queue, clients, _ => Task.CompletedTask, stop.Token, lines.Add);

        // A dialog open on any client, and nowhere else: busy; nobody connected: not busy (a headless server has no
        // dialog).
        Check(!host.UserBusy);
        var first = new object();
        var second = new object();
        clients.Apply(first, Stated(false));
        Check(!host.UserBusy);
        clients.Apply(second, Stated(true));
        Check(host.UserBusy);
        clients.Apply(first, Stated(true));
        clients.Disconnected(second);
        Check(host.UserBusy);
        clients.Disconnected(first);
        Check(!host.UserBusy);

        // Closed is the server stopping.
        Check(!host.Closed);
        stop.Cancel();
        Check(host.Closed);

        // Post runs on the shell's thread, in order; a closing queue drops it without a throw.
        var postedOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Post(() => postedOn.SetResult(Environment.CurrentManagedThreadId));
        Check(await postedOn.Task == queue.ThreadId);
        queue.Refuse = true;
        var dropped = false;
        host.Post(() => dropped = true);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(30);
        Check(!dropped);
        queue.Refuse = false;

        // The window's pause and resume belong to its own synchronization; here there is nothing to stop and the call
        // says so at once.
        Check(host.PauseSyncAsync().IsCompletedSuccessfully);
        host.ResumeSync();

        // The launch's own load is pending until the restore ends it, however it ends, and ending it again changes
        // nothing.
        var launch = new ServerSignInHost(queue, clients, _ => Task.CompletedTask, CancellationToken.None, lines.Add);
        Check(!launch.StartupLoad.IsCompleted);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(30);
        Check(!launch.StartupLoad.IsCompleted);
        launch.EndStartupLoad();
        launch.EndStartupLoad();
        await launch.StartupLoad;
        Check(lines.Count == 0, "the host logged something it should not have: " + string.Join(" | ", lines));
        Console.WriteLine("PASS The server answers the keeper from the clients' state, the stop, the shell's thread and the restore, and logs nothing for them");
    }

    // The connect a renewal ends with: Google Messages only, one at a time, never an exception into the keeper.
    private static async Task ReconnectAsync()
    {
        using var queue = new PumpQueue();
        var clients = new ServerClientState();
        using var stop = new CancellationTokenSource();
        var lines = new List<string>();
        var calls = 0;
        var tokens = new List<CancellationToken>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var behaviour = "ok";
        var host = new ServerSignInHost(queue, clients, async token =>
        {
            Interlocked.Increment(ref calls);
            tokens.Add(token);
            switch (behaviour)
            {
                case "fail": throw new InvalidOperationException("secret that must not be logged");
                case "cancel": throw new OperationCanceledException(token);
                case "hold": await release.Task; break;
            }
        }, stop.Token, lines.Add);

        await host.ReconnectAsync();
        Check(calls == 1 && tokens[0] == stop.Token, "a reconnect did not run once, bound to the stop");

        // A failed connect is the window's status line, not the keeper's failure: it does not throw, and only its type
        // reaches the log.
        behaviour = "fail";
        await host.ReconnectAsync();
        Check(calls == 2 && lines.Count == 1 && lines[0] == "server sign-in reconnect failed type=InvalidOperationException", string.Join(" | ", lines));
        Check(!lines[0].Contains("secret", StringComparison.Ordinal));

        // One at a time: while the launch's connect (or an earlier reconnect) is running, another does not start beside
        // it.
        behaviour = "hold";
        var running = host.ReconnectAsync();
        await Until(() => Volatile.Read(ref calls) == 3, "the held reconnect starting");
        Check(!running.IsCompleted);
        await host.ReconnectAsync();
        host.ReloadAfterRelease();
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(30);
        Check(calls == 3 && host.BeginConnect() is null, "a second connect started beside the first");
        release.SetResult();
        await running;
        // Released when it ends, however it ends.
        behaviour = "ok";
        await host.ReconnectAsync();
        Check(calls == 4);

        // The launch's connect holds the same mark, so a renewal that ends meanwhile is the one that waits.
        using (var held = host.BeginConnect())
        {
            Check(held is not null && host.BeginConnect() is null);
            await host.ReconnectAsync();
            Check(calls == 4);
        }
        Check(host.BeginConnect() is not null);
        // (disposed with the test)

        // A reload after a release connects too, and its failure is just as quiet.
        var reloaded = new ServerSignInHost(queue, clients, _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; }, CancellationToken.None, lines.Add);
        var before = calls;
        reloaded.ReloadAfterRelease();
        await Until(() => Volatile.Read(ref calls) == before + 1, "the reload connecting");

        // Cancelled by the stop: nothing is logged, the server is simply going.
        var quiet = new List<string>();
        using var stopping = new CancellationTokenSource();
        var cancelling = new ServerSignInHost(queue, clients, token => { stopping.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; }, stopping.Token, quiet.Add);
        await cancelling.ReconnectAsync();
        Check(quiet.Count == 0);
        Console.WriteLine("PASS A renewal's reconnect connects Google Messages only, one at a time, never throws into the keeper, logs only the failure's type and goes quiet on a stop");
    }

    // The keeper listens for Google's refusals and renews, which opens a browser and reaches Google: only a restore may
    // start it, and a restore only runs with --restore.
    private static void KeeperStartsWithRestore()
    {
        var startup = Source("src", "MessageLink.Server.Windows", "WindowsServerStartup.cs");
        var compose = startup[startup.IndexOf("public static WindowsServerStartup Compose", StringComparison.Ordinal)..startup.IndexOf("public async Task RestoreAsync", StringComparison.Ordinal)];
        Check(!compose.Contains("Start(", StringComparison.Ordinal) && !compose.Contains("SignInHost", StringComparison.Ordinal), "composing the server starts the sign-in keeper");
        Check(Regex.Matches(startup, "GoogleSignInKeeper>\\(\\)\\.Start\\(").Count == 1, "the keeper is started other than once");
        Check(Regex.Matches(startup, "StartSignInKeeper\\(").Count == 2, "StartSignInKeeper is used other than by the restore");
        var restore = startup[startup.IndexOf("public async Task RestoreAsync", StringComparison.Ordinal)..];
        restore = restore[..restore.IndexOf("private ServerSignInHost StartSignInKeeper", StringComparison.Ordinal)];
        var keeper = restore.IndexOf("StartSignInKeeper(stop)", StringComparison.Ordinal);
        // Before the launch's connect and the other providers, as the window starts it as it is built; the launch's
        // connect holds the mark and ends the load.
        Check(keeper > 0 && keeper < restore.IndexOf("server.RestoreMessengerAndInstagramAsync(stop)", StringComparison.Ordinal) && keeper < restore.IndexOf("server.RestoreGoogleAsync(stop", StringComparison.Ordinal));
        Check(restore.Contains("server.RestoreGoogleAsync(stop, signIn.BeginConnect)", StringComparison.Ordinal) && Regex.IsMatch(restore, "finally \\{ signIn\\.EndStartupLoad\\(\\); \\}"));
        // Nothing else in the server starts it, or runs a restore.
        foreach (var source in Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Windows"), "*.cs", SearchOption.AllDirectories)
                     .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(source);
            if (Path.GetFileName(source) != "WindowsServerStartup.cs") Check(!Regex.IsMatch(text, "GoogleSignInKeeper>?\\(?\\)?\\.Start\\(|keeper\\.Start\\("), Path.GetFileName(source) + " starts the sign-in keeper");
            if (Path.GetFileName(source) is not ("WindowsServerStartup.cs" or "ServerRun.cs")) Check(!text.Contains(".RestoreAsync(stop", StringComparison.Ordinal), Path.GetFileName(source) + " runs a restore");
        }
        var run = Source("src", "MessageLink.Server.Windows", "ServerRun.cs");
        Check(Regex.Matches(run, "composed\\.RestoreAsync\\(").Count == 1 && run.Contains("options.Connects && !stop.IsCancellationRequested", StringComparison.Ordinal)
            && run.IndexOf("options.Connects", StringComparison.Ordinal) < run.IndexOf("composed.RestoreAsync(", StringComparison.Ordinal));
        // The shell makes the thread's queue and context before the composition can ask for the browser; the queue is
        // the CoreMessaging one, not the App SDK's.
        var shell = Source("src", "MessageLink.Server.Windows", "ServerShell.cs");
        Check(shell.IndexOf("ServerStaQueue.Create()", StringComparison.Ordinal) is var made and > 0 && made < shell.IndexOf("started();", StringComparison.Ordinal)
            && shell.Contains("SynchronizationContext.SetSynchronizationContext(new StaSynchronizationContext(queue))", StringComparison.Ordinal));
        var queueSource = Source("src", "MessageLink.Server.Windows", "ServerStaQueue.cs");
        Check(queueSource.Contains("CreateDispatcherQueueController", StringComparison.Ordinal) && queueSource.Contains("HasThreadAccess", StringComparison.Ordinal));
        // The server composes the browser on that thread, and the keeper's own busy check is the clients' state.
        Check(run.Contains("shell.Sta ?? throw", StringComparison.Ordinal));
        Console.WriteLine("PASS The sign-in keeper is started once, by the restore, ahead of the launch's connect, and a restore runs only with --restore");
    }

    // The Windows library's browser half names WebView2 and nothing of WinUI or the App SDK
    // (ProtocolStateChecks.WindowsLibrary checks the rest).
    private static void BrowserLibrary()
    {
        var root = RepositoryRoot();
        var folder = Path.Combine(root, "src", "MessageLink.Windows");
        var project = Regex.Replace(File.ReadAllText(Path.Combine(folder, "MessageLink.Windows.csproj")), "<!--.*?-->", "", RegexOptions.Singleline);
        Check(Regex.IsMatch(project, "<TargetFramework>net10\\.0-windows10\\.0\\.\\d+\\.0</TargetFramework>"));
        foreach (var word in new[] { "WindowsAppSDK", "WinUI", "UseWPF", "UseWindowsForms", ".xaml" })
            Check(!project.Contains(word, StringComparison.OrdinalIgnoreCase), "the browser library's project names " + word);
        var webView = Regex.Match(project, "<PackageReference Include=\"Microsoft\\.Web\\.WebView2\" Version=\"(\\d+\\.\\d+\\.\\d+\\.\\d+)\" />");
        Check(webView.Success, "the browser library does not reference one exact WebView2 version");
        var webViewVersion = Regex.Escape(webView.Groups[1].Value);
        Check(project.Contains("<WebView2EnableCsWinRTProjection>true</WebView2EnableCsWinRTProjection>", StringComparison.Ordinal) && !project.Contains("WebView2UseWinRT", StringComparison.Ordinal));
        var references = Regex.Matches(project, "ProjectReference Include=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToList();
        Check(references.Count == 3 && references.All(reference => reference.EndsWith("MessageLink.Core.csproj", StringComparison.Ordinal) || reference.EndsWith("MessageLink.Presentation.csproj", StringComparison.Ordinal) || reference.EndsWith("MessageLink.Backends.csproj", StringComparison.Ordinal)),
            "the browser library references " + string.Join(", ", references));
        var locks = File.ReadAllText(Path.Combine(folder, "packages.lock.json"));
        Check(!Regex.IsMatch(locks, "\"(Microsoft\\.WindowsAppSDK|Microsoft\\.WinUI)[^\"]*\""), "the browser library's packages include the App SDK or WinUI");
        Check(Regex.IsMatch(locks, "\"Microsoft\\.Web\\.WebView2\": \\{\\s*\"type\": \"Direct\",\\s*\"requested\": \"\\[" + webViewVersion + ", \\)\",\\s*\"resolved\": \"" + webViewVersion + "\""));
        // The app resolves this one copy, the App SDK's request included (a second would split the runtime files the
        // app publishes).
        var appLocks = File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "packages.lock.json"));
        var appResolved = Regex.Matches(appLocks, "\"Microsoft\\.Web\\.WebView2\": \\{\\s*\"type\": \"\\w+\",\\s*\"resolved\": \"([^\"]+)\"").Select(match => match.Groups[1].Value).ToList();
        Check(appResolved.Count > 0 && appResolved.All(version => version == webView.Groups[1].Value), "the app's WebView2 is not the browser library's version");
        foreach (var source in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
            Check(!Regex.IsMatch(File.ReadAllText(source), "Microsoft\\.(UI|Windows\\.(AppLifecycle|AppNotifications|ApplicationModel|PushNotifications|Storage|Management|Security|System))|DispatcherQueue"),
                Path.GetFileName(source) + " names the App SDK, WinUI or a dispatcher queue");

        var built = Directory.EnumerateFiles(Path.Combine(folder, "bin"), "MessageLink.Windows.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        Check(built is not null, "the browser library is not built; build the solution before the harness");
        using var stream = File.OpenRead(built!);
        using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
        var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        var names = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToList();
        var allowed = new[] { "System.", "MessageLink.", "netstandard", "mscorlib", "WinRT.Runtime", "Microsoft.Windows.SDK.NET", "Microsoft.Web.WebView2.Core" };
        var foreign = names.Where(name => !allowed.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))).ToList();
        Check(foreign.Count == 0, "the browser library's assembly references " + string.Join(", ", foreign));

        // The browser's two files live in the Windows library alone, asking only for a thread; nobody but the app and
        // the server composes the browser.
        var recovery = File.ReadAllText(Path.Combine(folder, "GoogleBrowserRecovery.cs"));
        Check(recovery.Contains("CoreWebView2Controller", StringComparison.Ordinal) && recovery.Contains("HWND_MESSAGE", StringComparison.Ordinal) && !File.Exists(Path.Combine(root, "src", "MessageLink.App", "GoogleBrowserRecovery.cs")));
        Check(!File.Exists(Path.Combine(root, "src", "MessageLink.App", "WebViewGoogleBrowser.cs")));
        // Neither the Windows library nor the harness-visible libraries reach back.
        Check(!File.ReadAllText(Path.Combine(root, "src", "MessageLink.Windows", "MessageLink.Windows.csproj")).Contains("Windows.Browser", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", "MessageLink.App.csproj")).Contains("MessageLink.Windows.csproj", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(root, "src", "MessageLink.Server.Windows", "MessageLink.Server.Windows.csproj")).Contains("MessageLink.Windows.csproj", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(root, "MessageLink.slnx")).Contains("MessageLink.Windows.csproj", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(root, "src", "MessageLink.Backends", "MessageLink.Backends.csproj")).Contains("InternalsVisibleTo Include=\"MessageLink.Windows\"", StringComparison.Ordinal));
        Console.WriteLine("PASS The browser library names WebView2 (the App SDK's own version, in its WinRT form) and no WinUI, App SDK or dispatcher queue, in its project, packages, sources and built assembly");
    }

    // The window's thread as the browser sees it: the window's DispatcherQueue, its thread test and the
    // default-priority enqueue, with the rest of the logic in IStaQueue.RunAsync (checked above).
    private static void AppAdapter()
    {
        var adapter = Source("src", "MessageLink.App", "DispatcherStaQueue.cs");
        Check(adapter.Contains("DispatcherQueue.GetForCurrentThread()", StringComparison.Ordinal) && adapter.Contains("public bool OnThread => queue.HasThreadAccess;", StringComparison.Ordinal)
            && adapter.Contains("public bool TryEnqueue(Action work) => queue.TryEnqueue(() => work());", StringComparison.Ordinal));
        Check(!Regex.IsMatch(adapter, "DispatcherQueuePriority|EnqueueAsync|RunOnUi"), "the adapter changes the priority or the way work is queued");
        // Made on the interface thread.
        var app = Source("src", "MessageLink.App", "App.xaml.cs");
        Check(app.Contains("AddSingleton<IGoogleBrowser>(new WebViewGoogleBrowser(new DispatcherStaQueue()))", StringComparison.Ordinal));
        Check(!Regex.IsMatch(app, "IGoogleBrowser, WebViewGoogleBrowser|new WebViewGoogleBrowser\\(\\)"));
        // The shared queue contract: on the thread it is called as it is, otherwise queued, and a refusal cancels.
        var contract = Source("src", "MessageLink.Windows", "IStaQueue.cs");
        Check(contract.Contains("if (OnThread) return action();", StringComparison.Ordinal) && contract.Contains("})) completion.TrySetCanceled();", StringComparison.Ordinal)
            && contract.Contains("RunContinuationsAsynchronously", StringComparison.Ordinal));
        Console.WriteLine("PASS The app's interface thread reaches the browser through the same DispatcherQueue, thread test and default-priority enqueue");
    }

    // The hidden run: the right root before the first read of a path, and the server's own refusal of real data
    // untouched.
    private static void SelfTest()
    {
        var test = Source("src", "MessageLink.Server.Windows", "BrowserSelfTest.cs");
        var set = test.IndexOf("Environment.SetEnvironmentVariable(\"MESSAGELINK_DATA_ROOT\", root)", StringComparison.Ordinal);
        Check(set > 0 && set < test.IndexOf("AppPaths.IsScratch", StringComparison.Ordinal) && test.Contains("Path.GetTempPath(), \"messages-browser-selftest-\"", StringComparison.Ordinal));
        Check(test.Contains("root_not_scratch", StringComparison.Ordinal) && !test.Contains("ServerLease", StringComparison.Ordinal) && !test.Contains("WindowsServerStartup", StringComparison.Ordinal) && !test.Contains("--restore", StringComparison.Ordinal));
        var program = Source("src", "MessageLink.Server.Windows", "Program.cs");
        var flag = program.IndexOf("args.Contains(BrowserSelfTest.Flag)", StringComparison.Ordinal);
        Check(flag > 0 && flag < program.IndexOf("if (!AppPaths.IsScratch && !MoveMarker.ServerMayOpen(AppPaths.DataRoot)) return 3;", StringComparison.Ordinal) && !program[program.IndexOf("private static int Main", StringComparison.Ordinal)..flag].Contains("AppPaths", StringComparison.Ordinal), "something reads a path before the self-test names its root");
        Check(program.Contains("if (!AppPaths.IsScratch && !MoveMarker.ServerMayOpen(AppPaths.DataRoot)) return 3;", StringComparison.Ordinal));
        Console.WriteLine("PASS The browser self-test names a scratch root under %TEMP% before any path is read, takes no lease and opens no account, and the server's real-data refusal is as it was");
    }

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts]));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerSignInChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static class Expect
    {
        public static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name}");
        }
    }
}

// The contract's own RunAsync is a default member, reached through the interface; a class that implemented it itself
// would not be testing it.
internal static class StaQueueTestExtensions
{
    public static Task<T> RunAsync<T>(this IStaQueue queue, Func<Task<T>> action) => queue.RunAsync(action);
}
