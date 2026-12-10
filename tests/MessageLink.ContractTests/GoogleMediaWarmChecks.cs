using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Server-side background cache warming for live full-size Google Messages images (GoogleMediaBackend.Warm.cs):
// live INCOMING_COMPLETE full-size images warm GoogleMediaBackend's memory and disk caches from the helper without
// waiting for a client; replays (messageUpdate), previews, outgoing, deleted, tombstones, pixel placeholders,
// non-images and oversized files do not; duplicates run once; multi-account slots qualify their keys; failures do not
// stall later images; stopping cancels in-flight warms.
internal static class GoogleMediaWarmChecks
{
    public static async Task RunAsync()
    {
        await LiveFullSizeWarmsMemoryAndDiskAsync();
        await AddedAccountSlotWarmsUnderQualifiedKeyAsync();
        await HelperReplacementDropsQueuedWarmWithoutReconnectingOrRelearningAsync();
        await FailureResilienceAndStopCancellationAsync();
        await FullSizeDiagnosticEventLogsOutcomeAndElapsedTimeAsync();
    }

    private static async Task LiveFullSizeWarmsMemoryAndDiskAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("warm-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var readIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var bytesByMedia = new Dictionary<string, byte[]>
            {
                ["stage3-photo"] = [10, 20, 30, 40],
                ["direct-photo"] = [50, 60, 70, 80],
            };

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper((method, parameters, _) =>
            {
                if (method == "hello") return Task.FromResult<object?>(new { protocol = 7 });
                if (method == "ui.chatList") return Task.FromResult<object?>(Array.Empty<object>());
                if (method == "ui.mediaRead")
                {
                    var id = parameters.GetProperty("id").GetString()!;
                    readIds.Enqueue(id);
                    if (!bytesByMedia.TryGetValue(id, out var data)) throw new InvalidOperationException("media_unavailable");
                    return Task.FromResult<object?>(new { data = Convert.ToBase64String(data), total = data.Length, next = data.Length });
                }
                return Task.FromResult<object?>(new { });
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper = helpers.Started[^1];
            var now = DateTimeOffset.UtcNow;

            // Excluded arrivals must NOT trigger ui.mediaRead.
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_AUTO_DOWNLOADING",
                media = new[] { new { id = "s1", name = "a.jpg", mime = "image/jpeg", size = 4, width = 0, height = 0, thumbnail = false, fullSize = false } },
            });
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "s2", name = "a.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = true, fullSize = false } },
            });
            helper.Emit("messageUpdate", new
            {
                id = "m-replay", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "replay-img", name = "r.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-out", chatId = "c1", sender = "me", text = "", at = now, status = "OUTGOING_COMPLETE",
                media = new[] { new { id = "out-img", name = "o.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-del", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_DELETED",
                media = new[] { new { id = "del-img", name = "d.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-tomb", chatId = "c1", sender = "p1", text = "", at = now, status = "TOMBSTONE_ONE_ON_ONE_SMS_CREATED",
                media = new[] { new { id = "tomb-img", name = "t.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-pixel", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE", transport = "RCS",
                media = new[] { new { id = "pixel-img", name = "p.png", mime = "image/png", size = 112, width = 1, height = 1, thumbnail = true, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-video", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "vid-1", name = "v.mp4", mime = "video/mp4", size = 100, width = 640, height = 480, thumbnail = true, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-huge", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "huge-img", name = "h.jpg", mime = "image/jpeg", size = (long)GoogleMediaBackend.DownloadLimit + 1, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });

            // Stage 3 update for m-stage1 (same message ID, so isNew == false, but kind == "message" and FullSize == true!).
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "stage3-photo", name = "a.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = true, fullSize = true } },
            });
            // Duplicate arrival for the same full-size attachment ID must be deduplicated.
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "stage3-photo", name = "a.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = true, fullSize = true } },
            });
            // A direct GetFullSizeImage upgrade on a live preview message (same message ID, isNew == false, kind == "message") warms too.
            helper.Emit("message", new
            {
                id = "m-direct", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "direct-preview", name = "b.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = false } },
            });
            helper.Emit("message", new
            {
                id = "m-direct", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "direct-photo", name = "b.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });

            await Until(() => media.HeldImages.Count == 2, "both live full-size images warmed into memory cache");
            Check(readIds.ToArray().SequenceEqual(["stage3-photo", "direct-photo"]), "only eligible live full-size images were warmed, once each: " + string.Join(",", readIds));

            // Subsequent client read hits memory cache with zero additional helper calls.
            var attachment = new MessageAttachment("a.jpg", "img", "image/jpeg", 4, false, false, false, "google-media:stage3-photo", "google-preview:stage3-photo", 800, 600, null);
            var got = await media.ReadImageAsync(attachment);
            Check(got.SequenceEqual(bytesByMedia["stage3-photo"]) && readIds.Count == 2, "client read hit warmed memory cache without calling helper");

            // Disk cache also holds the warmed bytes under the account's profile epoch.
            var profile = (await ProfileEpochs.ReadAsync(tokens, CancellationToken.None)).Profile!;
            var onDisk = await disk.ReadAsync(profile, "google-media:stage3-photo", CancellationToken.None);
            Check(onDisk is not null && onDisk.SequenceEqual(bytesByMedia["stage3-photo"]), "warmed image was persisted to MediaDiskCache");

            await google.StopAsync();
            Console.WriteLine("PASS Live full-size Google images warm memory and disk caches automatically; replays, previews, placeholders, deleted, outgoing, videos and duplicates are skipped");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task AddedAccountSlotWarmsUnderQualifiedKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-slot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slotKey = new string('a', 32);
            var slot = new ProviderAccountSlot(slotKey, root);
            var tokens = new FakeTokens("slot-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var reads = 0;
            byte[] payload = [1, 2, 3, 4, 5];

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper((method, parameters, _) =>
            {
                if (method == "hello") return Task.FromResult<object?>(new { protocol = 7 });
                if (method == "ui.chatList") return Task.FromResult<object?>(Array.Empty<object>());
                if (method == "ui.mediaRead")
                {
                    Interlocked.Increment(ref reads);
                    Check(parameters.GetProperty("id").GetString() == "slot-photo", "helper receives native media ID");
                    return Task.FromResult<object?>(new { data = Convert.ToBase64String(payload), total = payload.Length, next = payload.Length });
                }
                return Task.FromResult<object?>(new { });
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            helpers.Started[^1].Emit("message", new
            {
                id = "m-slot", chatId = "c1", sender = "p1", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "slot-photo", name = "s.jpg", mime = "image/jpeg", size = payload.Length, width = 400, height = 300, thumbnail = false, fullSize = true } },
            });

            await Until(() => media.HeldImages.Count == 1, "added-slot live image warmed");
            var qualified = slot.Ids.Map(new MessageAttachment("s.jpg", "img", "image/jpeg", payload.Length, false, false, false, "google-media:slot-photo", null, 400, 300, null));
            var got = await media.ReadImageAsync(qualified);
            Check(got.SequenceEqual(payload) && Volatile.Read(ref reads) == 1, "added-slot client read hit warmed cache with zero extra helper calls");
            await google.StopAsync();
            Console.WriteLine("PASS Added Google account slot warms live full-size images under its qualified attachment identity");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task FailureResilienceAndStopCancellationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-stop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("stop-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var blockedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockedCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[] goodPayload = [9, 8, 7];

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper(async (method, parameters, token) =>
            {
                if (method == "hello") return new { protocol = 7 };
                if (method == "ui.chatList") return Array.Empty<object>();
                if (method == "ui.mediaRead")
                {
                    var id = parameters.GetProperty("id").GetString()!;
                    if (id == "bad-photo") throw new InvalidOperationException("media_unavailable");
                    if (id == "good-photo") return new { data = Convert.ToBase64String(goodPayload), total = goodPayload.Length, next = goodPayload.Length };
                    if (id == "slow-photo")
                    {
                        blockedStarted.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                        catch (OperationCanceledException) { blockedCancelled.TrySetResult(); throw; }
                    }
                }
                return new { };
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper = helpers.Started[^1];
            var now = DateTimeOffset.UtcNow;

            helper.Emit("message", new
            {
                id = "m-bad", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "bad-photo", name = "bad.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-good", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "good-photo", name = "good.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Until(() => media.HeldImages.Count == 1, "good image warmed after failed image");

            helper.Emit("message", new
            {
                id = "m-slow", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "slow-photo", name = "slow.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Within(blockedStarted.Task);
            await google.StopAsync();
            await Within(blockedCancelled.Task);
            Console.WriteLine("PASS Failed live warm does not stall later images, and stopping cancels an in-flight warm");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task HelperReplacementDropsQueuedWarmWithoutReconnectingOrRelearningAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("swap-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var relearnCalls = 0;
            var helper2Reads = 0;
            var helperNum = 0;
            var readsByHelper = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper(async (method, parameters, token) =>
            {
                var current = Volatile.Read(ref helperNum);
                if (method == "hello") { Interlocked.Increment(ref helperNum); return new { protocol = 7 }; }
                if (method == "ui.chatList") return Array.Empty<object>();
                if (method == "ui.mediaRelearn") { Interlocked.Increment(ref relearnCalls); return new { outcome = "known" }; }
                if (method == "ui.mediaRead")
                {
                    readsByHelper.AddOrUpdate(current, 1, (_, n) => n + 1);
                    var id = parameters.GetProperty("id").GetString()!;
                    if (current >= 2) Interlocked.Increment(ref helper2Reads);
                    if (id == "first-photo")
                    {
                        firstReadStarted.TrySetResult();
                        await releaseFirstRead.Task.WaitAsync(token);
                        throw new InvalidOperationException("media_unavailable");
                    }
                    return new { data = Convert.ToBase64String(new byte[] { 1, 2, 3 }), total = 3, next = 3 };
                }
                return new { };
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper1 = helpers.Started[^1];
            var now = DateTimeOffset.UtcNow;

            // Queue two warms on helper 1: first-photo blocks the single warm worker (and also tests no media_relearn on media_unavailable),
            // while queued-photo waits behind it.
            helper1.Emit("message", new
            {
                id = "m-first", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "first-photo", name = "1.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            helper1.Emit("message", new
            {
                id = "m-queued", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "queued-photo", name = "2.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Within(firstReadStarted.Task);

            // Helper 1 goes down and is replaced by helper 2 while queued-photo is still waiting.
            google.Helper.MarkDown();
            await google.DiscoverAsync();
            Check(helpers.Started.Count == 2, "replacement helper started");
            releaseFirstRead.TrySetResult();
            await Task.Delay(120);

            Check(Volatile.Read(ref helper2Reads) == 0, "queued warm from old helper must not read through replacement helper");
            Check(Volatile.Read(ref relearnCalls) == 0, "background warm must not invoke ui.mediaRelearn");
            Check(media.HeldImages.Count == 0, "dropped warm must not populate cache");

            // A warm queued when helper 2 goes down must NOT trigger a third helper reconnect.
            var helper2 = helpers.Started[^1];
            google.Helper.MarkDown();
            helper2.Emit("message", new
            {
                id = "m-offline", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "offline-photo", name = "3.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Task.Delay(120);
            Check(helpers.Started.Count == 2, "background warm must not trigger reconnect when helper is down");

            await google.StopAsync();
            Console.WriteLine("PASS Queued Google live warm is bound to its reporting helper and never reconnects, reads a replacement helper, or triggers media_relearn");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task FullSizeDiagnosticEventLogsOutcomeAndElapsedTimeAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-fullsize-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("diag-profile");
            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper((method, _, _) =>
            {
                if (method == "hello") return Task.FromResult<object?>(new { protocol = 7 });
                if (method == "ui.chatList") return Task.FromResult<object?>(Array.Empty<object>());
                return Task.FromResult<object?>(new { });
            });
            google.Helper.Launcher = helpers;

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper = helpers.Started[^1];

            helper.Emit("fullsize", new { outcome = "direct", ms = 42 });
            helper.Emit("fullsize", new { outcome = "failed", ms = 123, status = 503 });
            helper.Emit("fullsize", new { outcome = "secret body +15551234567", ms = -5, status = 9999 });
            await Task.Delay(50);
            GoogleMessagesLog.Flush();

            var logPath = AppPaths.Combine("GoogleMessages", Diagnostics.ProviderLogFile);
            Check(File.Exists(logPath), "GoogleMessages provider log exists");
            var lines = File.ReadAllLines(logPath);
            Check(lines.Any(line => line.EndsWith(" fullsize outcome=direct ms=42", StringComparison.Ordinal)), "direct fullsize line logged with elapsed ms");
            Check(lines.Any(line => line.EndsWith(" fullsize outcome=failed ms=123 status=503", StringComparison.Ordinal)), "failed fullsize line logged with ms and status");
            Check(lines.Any(line => line.EndsWith(" fullsize outcome=other ms=0", StringComparison.Ordinal)), "unsafe outcome sanitized to other");
            Check(!lines.Any(line => line.Contains("15551234567", StringComparison.Ordinal) || line.Contains("secret", StringComparison.Ordinal)), "no raw text leaked to log");

            await google.StopAsync();
            Console.WriteLine("PASS Full-size helper diagnostic events log sanitized outcome, elapsed ms, and HTTP status");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task SaveSessionAsync(GoogleMessagesBackend google, IStateProtector protector)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(google.Files.SessionFile)!);
        await File.WriteAllBytesAsync(google.Files.SessionFile, await protector.ProtectAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(GoogleAccountRig.Session))));
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleMediaWarmChecks.cs:{line} {what}");
    }
}
