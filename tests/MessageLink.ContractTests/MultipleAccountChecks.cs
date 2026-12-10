using MessageLink.App.Services.GoogleVoice;
using MessageLink.App;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server.Backup;
using MessageLink.Server;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

internal static class MultipleAccountChecks
{
    public static async Task RunAsync()
    {
        var sample = new MessageLink.SampleServer.SampleWorld(multipleAccounts: true);
        Check(sample.AddedAccounts.Count == 3 && sample.AddedAccounts.All(a => sample.Summaries().Any(c => c.AccountId == a.Id)));
        var draftA = new AccountNamespace(new string('a', 32)).Qualify("messenger:same");
        var draftB = new AccountNamespace(new string('b', 32)).Qualify("messenger:same");
        Check(!DraftOwners.Partitioned(draftA) && DraftOwners.Partitioned("messenger:same"));
        Check(PrivateState.KeyOf(DraftOwners.FileUnder("sample", draftA, null), "draft", draftA) != PrivateState.KeyOf(DraftOwners.FileUnder("sample", draftB, null), "draft", draftB));
        await using var set = await AccountSet.OpenAsync();
        var (root, protector, tokens, state, disk, google, messenger, presence, instagram, keeper, idle, pool) =
            (set.Root, set.Protector, set.Tokens, set.State, set.Disk, set.Google, set.Messenger, set.Presence, set.Instagram, set.Keeper, set.Idle, set.Pool);
        Check(!pool.RequiresAccountProtocol);
        // The first account of each service is an entry like an added one, in the original slot, with no session and
        // nothing saved for it.
        Check(pool.Live.Count == 3 && pool.Live.All(account => account.Slot.Key is null) && pool.Added.Count == 0
            && ReferenceEquals(pool.Live[0].GoogleOf(), google) && ReferenceEquals(pool.Live[0].KeeperOf(), keeper)
            && ReferenceEquals(pool.Live[1].MessengerOf(), messenger) && ReferenceEquals(pool.Live[2].InstagramOf(), instagram)
            && pool.Live.Select(account => account.Scope.ToString()).SequenceEqual(["google-direct:", "messenger:", "instagram:"])
            && pool.Googles.Single() == google && pool.Messengers.Single() == messenger && pool.Instagrams.Single() == instagram
            && ReferenceEquals(pool.Messenger("messenger:1"), messenger) && ReferenceEquals(pool.Instagram("instagram:1"), instagram)
            && !File.Exists(Path.Combine(root, "ProviderAccounts", "registry.protected")));
        Check(BackendShutdown.Stops(pool).Select(stop => stop.Name).SequenceEqual(["google", "messenger", "instagram", "voice"]));
        using var caughtUp = new BackendCaughtUp(pool);
        Check(caughtUp.Heard == 3, "catch-ups are not heard from the first accounts");
        Console.WriteLine("PASS The first account of each service is an entry of the account set, in the original slot, and is never saved");
        // Scopes as types: what each string names, and back. A Voice account is a scope of its own.
        var keyed = new string('c', 32);
        foreach (var (text, service, account) in new (string, ServiceTag, string?)[]
        {
            ("google-direct:", ServiceTags.GoogleMessages, null), ("messenger:", ServiceTags.Messenger, null), ("instagram:", ServiceTags.Instagram, null),
            ($"messenger:account:{keyed}:", ServiceTags.Messenger, keyed), ($"google-direct:account:{keyed}:", ServiceTags.GoogleMessages, keyed),
            ("gvoice:k1:", ServiceTags.GoogleVoice, "k1"),
        })
            Check(ConnectionScope.Parse(text) == new ConnectionScope(service, account) && new ConnectionScope(service, account).ToString() == text, "scope " + text);
        foreach (var refused in new[] { "", "bogus:", "gvoice:", "gvoice::", "gvoice:a:b:", "messenger:1", $"messenger:account:{keyed}", "messenger:account:bad:", $"hermes:account:{keyed}:" })
            Check(ConnectionScope.Parse(refused) is null, "scope " + refused + " was parsed");
        Check(ConnectionScope.Of($"messenger:account:{keyed}:42") == new ConnectionScope(ServiceTags.Messenger, keyed)
            && ConnectionScope.Of("gvoice:k1:t.1") == new ConnectionScope(ServiceTags.GoogleVoice, "k1") && ConnectionScope.Of("messenger:account:bad:1") is null);
        Check(pool.Of(ConnectionScope.Parse($"messenger:account:{keyed}:")!) is null && ReferenceEquals(pool.Of(new(ServiceTags.Instagram))!.InstagramOf(), instagram)
            && pool.Of(new(ServiceTags.GoogleVoice, "k1")) is null);
        Console.WriteLine("PASS Connection scopes parse to their service and account and print back the same; anything else is refused");
        await UnknownMessengerSlotAsync(root, protector, messenger);
        await UnknownInstagramSlotAsync(root, protector, instagram);
        var discovery = new RefusingDiscovery();
        await Refused(() => new MultipleAccountBackend(discovery, pool).DiscoverAsync());
        Check(discovery.Calls == 1);
        foreach (var service in new[] { "google", "messenger", "instagram" })
        {
            var signIn = await pool.OpenSignInAsync(service, "new", opened => opened, default);
            var pending = signIn.Account;
            Check(ReferenceEquals(pool.Of(pending.Scope), pending) && !pool.Live.Contains(pending), "a restart does not find an account still signing in");
            var guard = pending.GoogleOf()?.ValidateAccount ?? pending.MessengerOf()?.ValidateAccount ?? pending.InstagramOf()!.ValidateAccount!;
            await guard(ProviderAccounts.Identity(service, "cancelled"), default);
            Check(!pool.RequiresAccountProtocol && pool.Added.Count == 0);
            using (var payload = new MemoryStream())
            {
                var pendingBackup = ServerBackupExport.Write(payload, new(root, root), protector, new(false, null, null), null, "not_signed_in", "test", DateTimeOffset.UtcNow, default);
                Check(!pendingBackup.IncompleteMessenger && pendingBackup.Accounts?.Count == 0);
            }
            await signIn.EndAsync();
            Check(!pool.RequiresAccountProtocol && pool.Available.Count == 0 && !File.Exists(Path.Combine(root, "ProviderAccounts", "registry.protected")));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(tokens.SessionFile)!);
        await File.WriteAllBytesAsync(tokens.SessionFile, await protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes("{\"mobile\":{\"userID\":7},\"browser\":{\"userID\":8}}")));
        await Refused(() => pool.OpenSignInAsync("google", "new", opened => opened, default));
        Check(pool.Available.Count == 0 && !pool.RequiresAccountProtocol);
        File.Delete(tokens.SessionFile);
        Console.WriteLine("PASS Unknown original Google pairing identity refuses Add before an auth handoff or new slot");
        Console.WriteLine("PASS Cancelled new sign-ins discard uncommitted bindings for all three services and leave protocol 27/29 available");
        foreach (var service in new[] { "google", "messenger", "instagram" })
        {
            var a = await pool.AddAsync(service);
            var b = await pool.AddAsync(service);
            await Refused(() => pool.OpenSignInAsync(service, null, opened => opened, default));
            await Refused(() => pool.OpenSignInAsync(service, "", opened => opened, default));
            await Refused(() => pool.OpenSignInAsync(service == "google" ? "messenger" : "google", b.Registration.Key, opened => opened, default));
            // A service's first account is chosen as an added one is, by its key.
            Check(ReferenceEquals(await SignedInAsync(pool, service, ProviderAccounts.FirstKey), pool.Live.First(account => account.Registration.Service == service))
                && ReferenceEquals(await SignedInAsync(pool, service, b.Registration.Key), b));
            if (service == "google")
            {
                var quiet = TimeSpan.FromSeconds(15);
                Check(!google.RecentlyActive(quiet) && !a.GoogleOf()!.RecentlyActive(quiet) && !b.GoogleOf()!.RecentlyActive(quiet));
                new TypingRouter(new MessageLink.App.Services.ConversationOwners(google, null!, messenger, idle.Voice, instagram), new ComposerActivity()) { Accounts = pool }.NoteComposerActivity("messenger:synthetic");
                Check(google.RecentlyActive(quiet) && a.GoogleOf()!.RecentlyActive(quiet) && b.GoogleOf()!.RecentlyActive(quiet));
            }
            var prefix = service == "google" ? "google-direct:" : service + ":";
            var one = a.Slot.Ids.Qualify(prefix + "same");
            var two = b.Slot.Ids.Qualify(prefix + "same");
            Check(one != two && a.Slot.Root != b.Slot.Root && a.Slot.Ids.Native(one) == prefix + "same");
            Check(new AccountNamespace().Qualify(prefix + "same") == prefix + "same");
            await Refused(() => Task.FromResult(a.Slot.Ids.Native(two)));
            await Refused(() => Task.FromResult(new AccountNamespace().Native(one)));
            Func<string?, CancellationToken, Task> Guard(ProviderAccounts.Account account) => account.GoogleOf()?.ValidateAccount ?? account.MessengerOf()?.ValidateAccount ?? account.InstagramOf()!.ValidateAccount!;
            var identity = ProviderAccounts.Identity(service, "101");
            await Guard(a)(identity, default);
            await Guard(a)(identity, default);
            await Refused(() => Guard(a)(ProviderAccounts.Identity(service, "202"), default));
            await Refused(() => Guard(b)(identity, default));
            await Refused(() => Guard(b)(null, default));
            await Guard(b)(ProviderAccounts.Identity(service, "202"), default);
            await Refused(() => pool.OpenSignInAsync<object>(service, b.Registration.Key, _ => throw new BackendException(BackendFailure.Unavailable, $"synthetic factory refusal"), default));
            await SignedInAsync(pool, service, b.Registration.Key);
            if (service == "google") Check(ReferenceEquals(pool.Google(one), a.GoogleOf()));
            if (service == "messenger") Check(ReferenceEquals(pool.Messenger(two), b.MessengerOf()));
            if (service == "instagram")
            {
                Check(ReferenceEquals(pool.Instagram(two), b.InstagramOf()));
                await ReadKeptByAccountAsync(pool, google, messenger, idle.Voice, instagram, b);
            }
            // A restart finds the account its scope names, the first included, a sign-in still open on it too.
            Check(pool.Of(b.Scope)?.Registration.Key == b.Registration.Key && ReferenceEquals(pool.Of(b.Scope)!.MessengerOf() ?? (object?)pool.Of(b.Scope)!.InstagramOf() ?? pool.Of(b.Scope)!.GoogleOf(), b.MessengerOf() ?? (object?)b.InstagramOf() ?? b.GoogleOf()) && ReferenceEquals(pool.Of(ConnectionScope.Parse(prefix)!), pool.Live.First(account => account.Registration.Service == service))
                && pool.Live.Count(account => account.Registration.Service == service) == 1 + pool.Added.Count(account => account.Registration.Service == service));
            var open = await pool.OpenSignInAsync(service, a.Registration.Key, opened => opened, default);
            await Refused(() => pool.RemoveAsync(a.Registration.Key));
            await open.EndAsync();
            await pool.RemoveAsync(a.Registration.Key);
            var composer = new ComposerActivity(() => 100);
            new TypingRouter(new MessageLink.App.Services.ConversationOwners(google, null!, messenger, idle.Voice, instagram), composer) { Accounts = pool }.NoteComposerActivity(one);
            Check(composer.RecentlyActive(TimeSpan.FromSeconds(15)));
            await Refused(() => Task.FromResult(pool.ByKey(a.Registration.Key)));
            Check(pool.Of(a.Scope) is null && !pool.Live.Any(account => account.Registration.Key == a.Registration.Key));
            Check(caughtUp.Heard == pool.Live.Count, "a removed account's backend is still heard, or a live one is not");
            await Refused(() => pool.OpenSignInAsync(service, a.Registration.Key, opened => opened, default));
            Check(pool.RequiresAccountProtocol);
        }
        Console.WriteLine("PASS Added account slots bind once, reject duplicates and cross-account IDs, and remain retired after removal");
        await SignInHoldsAsync(pool);
        Console.WriteLine("PASS A sign-in holds its account, first or added, until it ends, and a failure or cancel in the host's step lets it go");
        using (var data = JsonDocument.Parse("{\"messages\":{\"42\":[\"same\"]},\"receipts\":{\"42\":[\"same\"]},\"deleted\":{\"42\":[\"same\"]}}"))
        {
            var namespaces = new[] { new AccountNamespace(new string('a', 32)), new AccountNamespace(new string('b', 32)) };
            var events = namespaces.SelectMany(ids => MessengerModels.MessageEvents(data.RootElement, DateTimeOffset.UtcNow).Select(ids.Map)).ToArray();
            Check(events.Length == 6 && events.All(e => e.ChatId!.Contains(":account:") && e.Ids!.All(id => AccountNamespace.KeyOf(id) == AccountNamespace.KeyOf(e.ChatId))));
            Check(events.Select(e => e.ChatId).Distinct().Count() == 2 && events.Count(e => e.ReceiptOnly) == 2);
        }
        Console.WriteLine("PASS Identical native Messenger message, receipt and deletion IDs remain isolated in each account's events");
        // Every live account's feed, the first of each service and each added one, runs as the server's gates hold it
        // and under the account's own scope (which gate holds each is asked of the composed servers in
        // ServerCompositionChecks). Here Messenger's go and Instagram's and Google's stay held: nothing runs that would
        // poll or connect.
        var heardAccount = pool.Added.First(account => account.MessengerOf() is not null);
        var instagramAccount = pool.Added.First(account => account.InstagramOf() is not null);
        var heard = new System.Collections.Concurrent.ConcurrentQueue<RealtimeEvent>();
        var shut = new GatedRealtimeFeed(new IdleFeed());
        var going = new GatedRealtimeFeed(new IdleFeed());
        going.OpenPassive();
        var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
        IRealtimeFeed? Hold(ProviderAccounts.Account account, IRealtimeFeed own)
        {
            asked.Add(account.Scope.ToString());
            return account.MessengerOf() is not null ? going.Holding(own) : shut.Holding(own);
        }
        using (var feedStop = new CancellationTokenSource())
        {
            var running = pool.Over(new IdleFeed(), Hold, TimeSpan.FromMilliseconds(50)).RunAsync((change, _) => { heard.Enqueue(change); return Task.CompletedTask; }, feedStop.Token);
            try
            {
                heardAccount.MessengerOf()!.Announce(new(RealtimeKind.ChatChanged, "messenger:synthetic"));
                messenger.Announce(new(RealtimeKind.ChatChanged, "messenger:first-synthetic"));
                instagramAccount.InstagramOf()!.Announce(new(RealtimeKind.ChatChanged, "instagram:synthetic"));
                await Until(() => heard.Any(change => change.ChatId == "messenger:synthetic" && change.Scope == heardAccount.Scope.ToString())
                    && heard.Any(change => change.ChatId == "messenger:first-synthetic" && change.Scope == "messenger:"),
                    "a Messenger account's event, the first's or an added one's, being heard under its scope");
                // Fixed: the feed gives no signal that it has heard everything; a duplicate would arrive after this wait.
                await Task.Delay(200);
                Check(heard.Count(change => change.ChatId == "messenger:first-synthetic") == 1, "the first account's event was heard twice");
                Check(!heard.Any(change => change.ChatId == "instagram:synthetic"), "a held account's feed ran");
                Check(pool.Live.All(account => asked.Contains(account.Scope.ToString())), "a live account's feed was not run by the account set");
            }
            finally
            {
                feedStop.Cancel();
                try { await running; } catch (OperationCanceledException) { }
            }
        }
        Console.WriteLine("PASS Every live account's feed, the first and each added one, runs once under its own scope as the server's gates hold it");
        // An added account's feed that fails is said under its own scope and run again, as the first account's is.
        var failing = pool.Added.First(account => account.MessengerOf() is not null);
        var failingScope = failing.Scope.ToString();
        var told = new System.Collections.Concurrent.ConcurrentQueue<RealtimeEvent>();
        var thrown = 0;
        Task Receive(RealtimeEvent change, CancellationToken _)
        {
            if (change.ChatId == "messenger:fails" && Interlocked.Exchange(ref thrown, 1) == 0) throw new IOException("synthetic feed failure");
            told.Enqueue(change);
            return Task.CompletedTask;
        }
        using (var feedStop = new CancellationTokenSource())
        {
            var running = pool.Over(new IdleFeed(), Hold, TimeSpan.FromMilliseconds(50)).RunAsync(Receive, feedStop.Token);
            failing.MessengerOf()!.Announce(new(RealtimeKind.ChatChanged, "messenger:fails"));
            failing.MessengerOf()!.Announce(new(RealtimeKind.ChatChanged, "messenger:after"));
            try
            {
                await Until(() => told.Any(change => change.Kind == RealtimeKind.Disconnected && change.Scope == failingScope)
                    && told.Any(change => change.ChatId == "messenger:after" && change.Scope == failingScope),
                    "an added account's failed feed being said Disconnected and run again");
            }
            finally
            {
                feedStop.Cancel();
                try { await running; } catch (OperationCanceledException) { }
            }
        }
        Console.WriteLine("PASS An added account's failed feed is said Disconnected under its scope and run again");
        // Every Instagram account's feed, the first one's and each added one's, starts its inbox poll, which reads
        // Instagram, so it waits until the start's restore has no step left for it: its own step has ended, or the
        // restore is held, skipped or over (the server's EndRestores). Messenger's goes with the others once the feeds
        // are let go. Stand-in feeds say when they are run; nothing polls here.
        var passive = new GatedRealtimeFeed(new IdleFeed()) { RunsRecheck = TimeSpan.FromMilliseconds(20) };
        passive.OpenPassive();
        var restoreLog = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var restores = new AccountRestores(pool, new MessageLink.Protocol.RestoreOnce([MessageLink.Protocol.RestoreOnce.Messenger, MessageLink.Protocol.RestoreOnce.Instagram,
            MessageLink.Protocol.RestoreOnce.Google]), NoConnect, restoreLog.Enqueue);
        // A start whose restore is held or skipped: no step of it runs before the feeds are let go.
        var held = new AccountRestores(pool, new MessageLink.Protocol.RestoreOnce([MessageLink.Protocol.RestoreOnce.Instagram]), NoConnect, _ => { });
        var firstInstagram = pool.Live.Single(account => account.Slot.Key is null && account.InstagramOf() is not null);
        var instagramRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstInstagramRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldInstagramRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messengerRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var heldStop = new CancellationTokenSource();
        Task Run(AccountRestores by, ProviderAccounts.Account account, TaskCompletionSource ran) =>
            ServerComposition.Hold(by, passive, null, account, new RunFeed(ran))!.RunAsync((_, _) => Task.CompletedTask, heldStop.Token);
        var heldFeeds = new[]
        {
            Run(restores, instagramAccount, instagramRan), Run(restores, firstInstagram, firstInstagramRan), Run(restores, heardAccount, messengerRan),
            Run(held, instagramAccount, heldInstagramRan),
        };
        await Within(messengerRan.Task);
        // Fixed: the Instagram poll that must not run yet gives no signal; only its absence after a while shows it waited.
        await Task.Delay(200);
        Check(!instagramRan.Task.IsCompleted && !firstInstagramRan.Task.IsCompleted && !heldInstagramRan.Task.IsCompleted, "an Instagram account's poll ran before its restore step");
        held.End();
        await Within(heldInstagramRan.Task);
        // An added account's restore takes its lifecycle lock, as the first account's does, and runs once: a second
        // restore is answered from the first's slot without the lock. Nothing is saved here, so nothing connects.
        var lockedLine = $"server restore provider=messenger account={ProviderAccounts.Tag(heardAccount.Registration.Key)} outcome=not_saved";
        // The clients are told the list changed once the added accounts' steps are done, after the last of them.
        void Told() => restoreLog.Enqueue("changed");
        await heardAccount.Lifecycle.WaitAsync();
        Task restoring;
        pool.Changed += Told;
        try
        {
            restoring = restores.RestoreAddedAsync(CancellationToken.None);
            // Fixed: a restore blocked on the lock gives no signal; it only does not finish.
            await Task.Delay(200);
            Check(!restoring.IsCompleted && !restoreLog.Contains(lockedLine), "an added account's restore went past its lifecycle lock");
        }
        finally { heardAccount.Lifecycle.Release(); }
        try { await Within(restoring); }
        finally { pool.Changed -= Told; }
        Check(restoreLog.Last() == "changed", "the clients were not told the added accounts' list changed after their restore: " + string.Join(" | ", restoreLog));
        Check(restoreLog.Contains(lockedLine) && pool.Added.All(account => restoreLog.Any(line => line.Contains($"account={ProviderAccounts.Tag(account.Registration.Key)} outcome=not_saved", StringComparison.Ordinal))),
            "an added account's restore was not logged: " + string.Join(" | ", restoreLog));
        await heardAccount.Lifecycle.WaitAsync();
        try { await Within(restores.RestoreAddedAsync(CancellationToken.None)); }
        finally { heardAccount.Lifecycle.Release(); }
        Check(restoreLog.Count(line => line == lockedLine) == 2, "an added account's second restore did not answer from the first");
        Check(!restoreLog.Any(line => pool.Added.Any(account => line.Contains(account.Registration.Key[..6], StringComparison.Ordinal))), "a restore line carries an account's slot key");
        Console.WriteLine("PASS An added account's restore waits for its lifecycle lock and runs once");
        try
        {
            // Its own step has ended: the added account's feed goes, and the first account's still waits for its own.
            await Within(instagramRan.Task);
            // Fixed: as above, only the poll's absence after a while shows it waited.
            await Task.Delay(100);
            Check(!firstInstagramRan.Task.IsCompleted, "the first Instagram account's poll ran before its own restore step");
            await Within(restores.RestoreAsync(firstInstagram, CancellationToken.None));
            await Within(firstInstagramRan.Task);
        }
        finally
        {
            heldStop.Cancel();
            try { await Task.WhenAll(heldFeeds); } catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS Every Instagram account's feed and poll, the first's and an added one's, wait for its own restore step, or for a held or skipped restore; a Messenger account's goes once the feeds are let go");
        // An added Instagram account with a saved session in its own slot is restored, whatever the first slot holds.
        // Its pointer here can't be read, so the restore finds nothing to resume and starts no helper.
        var instagramPointer = instagramAccount.Slot.PathFor("Instagram", "active.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(instagramPointer)!);
        await File.WriteAllBytesAsync(instagramPointer, [1, 2, 3]);
        try
        {
            Check(instagramAccount.InstagramOf()!.HasSavedSession && !InstagramBackend.AnySavedSession, "the fixture's saved session is not the added slot's alone");
            var ownSlot = new AccountRestores(pool, new MessageLink.Protocol.RestoreOnce([MessageLink.Protocol.RestoreOnce.Instagram]), NoConnect, restoreLog.Enqueue);
            restoreLog.Clear();
            await Within(ownSlot.RestoreAsync(instagramAccount, CancellationToken.None));
            Check(restoreLog.Count == 1 && restoreLog.Single().StartsWith("server restore provider=instagram account=", StringComparison.Ordinal)
                && !restoreLog.Single().EndsWith("outcome=not_saved", StringComparison.Ordinal), "an added Instagram account's own saved session was not restored: " + string.Join(" | ", restoreLog));
        }
        finally { File.Delete(instagramPointer); }
        // The first account the same way: from its own slot's saved session, by the same step.
        var firstPointer = firstInstagram.InstagramOf()!.Slot.PathFor("Instagram", "active.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(firstPointer)!);
        await File.WriteAllBytesAsync(firstPointer, [1, 2, 3]);
        try
        {
            Check(firstInstagram.InstagramOf()!.HasSavedSession && !InstagramBackend.AnySavedSession, "the fixture's saved session is not the first slot's alone");
            var firstSlot = new AccountRestores(pool, new MessageLink.Protocol.RestoreOnce([MessageLink.Protocol.RestoreOnce.Instagram]), NoConnect, restoreLog.Enqueue);
            restoreLog.Clear();
            await Within(firstSlot.RestoreAsync(firstInstagram, CancellationToken.None));
            Check(restoreLog.Count == 1 && restoreLog.Single().StartsWith("server restore provider=instagram outcome=", StringComparison.Ordinal)
                && !restoreLog.Single().EndsWith("outcome=not_saved", StringComparison.Ordinal), "the first Instagram account's own saved session was not restored: " + string.Join(" | ", restoreLog));
        }
        finally { File.Delete(firstPointer); }
        Console.WriteLine("PASS The first and an added Instagram account are each restored from their own slot's saved session");
        // A restart of an added account asked while its lifecycle is held (a restore, a sign-in) is answered busy at
        // once, as the helper's own refusal answered it before the lock: waiting, it would stop the helper the restore
        // just started and sign in again. A free one goes through holding the lock. The first account's still waits.
        var restarter = new CountingRestarter();
        var restarts = ServerComposition.LockRestarts(restarter, pool);
        await heardAccount.Lifecycle.WaitAsync();
        try
        {
            var refused = await Within(restarts.RestartAsync(heardAccount.Scope.ToString(), false, false));
            Check(refused is { Outcome: "refused", Code: "busy" } && restarter.Calls == 0, "an added account's restart waited for its lifecycle, or went past it");
        }
        finally { heardAccount.Lifecycle.Release(); }
        restarter.Held = heardAccount.Lifecycle;
        Check((await Within(restarts.RestartAsync(heardAccount.Scope.ToString(), false, false))).Outcome == "reconnected"
            && restarter.Calls == 1 && restarter.HeldWhileCalled && heardAccount.Lifecycle.CurrentCount == 1, "a free added account's restart did not hold its lock");
        // The first Messenger and Instagram accounts are answered the same way: waiting would stop the helper the
        // start's restore just started, as for an added one.
        foreach (var first in pool.Live.Where(account => account.Slot.Key is null && account.Registration.Service is "messenger" or "instagram"))
        {
            var calls = restarter.Calls;
            await first.Lifecycle.WaitAsync();
            try
            {
                var refused = await Within(restarts.RestartAsync(first.Scope.ToString(), false, false));
                Check(refused is { Outcome: "refused", Code: "busy" } && restarter.Calls == calls, $"the first {first.Registration.Service} account's restart waited for its lifecycle, or went past it");
            }
            finally { first.Lifecycle.Release(); }
            restarter.Held = first.Lifecycle;
            Check((await Within(restarts.RestartAsync(first.Scope.ToString(), false, false))).Outcome == "reconnected"
                && restarter.Calls == calls + 1 && restarter.HeldWhileCalled && first.Lifecycle.CurrentCount == 1, $"a free first {first.Registration.Service} account's restart did not hold its lock");
        }
        Console.WriteLine("PASS A restart of a first or added account is answered busy while its lifecycle is held, and holds the lock when it runs");
        await BackupAsync(root, protector, pool);
        var recoveryRoot = Path.Combine(root, "pending-recovery");
        var recoverable = new ProviderAccounts.Registration(new string('a', 32), "messenger", ProviderAccounts.Identity("messenger", "404"), Pending: true);
        var abandoned = new ProviderAccounts.Registration(new string('b', 32), "messenger", Pending: true);
        var registry = Path.Combine(recoveryRoot, "ProviderAccounts", "registry.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        await File.WriteAllBytesAsync(registry, await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(new[] { recoverable, abandoned })));
        var session = Path.Combine(recoveryRoot, "ProviderAccounts", recoverable.Key, "Messenger", "session.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(session)!);
        var saved = await protector.ProtectAsync("{}"u8.ToArray());
        await File.WriteAllBytesAsync(session, saved);
        await using var recovered = new ProviderAccounts(protector, presence, new Browser(), state, disk, google, new(google, tokens, disk), keeper, messenger, instagram, new GoogleVoiceAccounts(new Browser(), protector), recoveryRoot);
        await recovered.LoadAsync();
        Check(recovered.RequiresAccountProtocol && recovered.Added.Count == 1 && recovered.Added[0].Registration == recoverable with { Pending = false });
        Check((await File.ReadAllBytesAsync(session)).SequenceEqual(saved));
        var failures = new List<string>();
        var recoveredBackend = new MultipleAccountBackend(discovery, recovered, failures.Add);
        Check((await recoveredBackend.DiscoverAsync()).Name == "Message Link" && discovery.Calls == 2);
        Check((await recoveredBackend.GetAccountsAsync()).Count == 1 && failures.SequenceEqual(new[] { "accounts original discovery outcome=failed", "accounts original list outcome=failed" }));
        Console.WriteLine("PASS Discovery preserves an original host's refusal until a saved additional account is available");
        await Refused(() => Task.FromResult(recovered.ByKey(abandoned.Key)));
        Console.WriteLine("PASS Startup publishes an accepted pending session without rewriting it and drops an abandoned pending slot");
        await PublishRetriedAsync(recovered, recoveryRoot);
        Console.WriteLine("PASS A saved new account whose publish failed is published when its sign-in ends again");
        // #156: an added account's saved session waits on the start's restore, as the first account's does, and says it
        // stopped once that has ended or will not run (ProviderAccounts.EndLaunch).
        var launchRoot = Path.Combine(root, "launch");
        var added = new ProviderAccounts.Registration(new string('c', 32), "messenger", ProviderAccounts.Identity("messenger", "405"));
        var launchRegistry = Path.Combine(launchRoot, "ProviderAccounts", "registry.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(launchRegistry)!);
        await File.WriteAllBytesAsync(launchRegistry, await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(new[] { added })));
        var launchSession = Path.Combine(launchRoot, "ProviderAccounts", added.Key, "Messenger", "session.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(launchSession)!);
        await File.WriteAllBytesAsync(launchSession, saved);
        await using (var launched = new ProviderAccounts(protector, presence, new Browser(), state, disk, google, new(google, tokens, disk), keeper, messenger, instagram, new GoogleVoiceAccounts(new Browser(), protector), launchRoot))
        {
            await launched.LoadAsync();
            var addedMessenger = launched.Added.Single().MessengerOf()!;
            Check(addedMessenger.Health == AccountHealth.Reconnecting, "an added account's saved session did not wait on the start's restore: " + addedMessenger.Health);
            launched.EndLaunch();
            Check(addedMessenger.Health == AccountHealth.GaveUp, "an added account still says it reconnects after the start's restore ended: " + addedMessenger.Health);
        }
        Console.WriteLine("PASS An added account's saved session says Reconnecting until the start's restore has ended or will not run, then that it stopped");
        await RemovedTypingAsync(pool, new MessageLink.App.Services.ConversationOwners(google, null!, messenger, idle.Voice, instagram));

        // Every account is one of the shutdown's own stops, kind by kind, the first named by its service and each added
        // one also by its key, then Google Voice's numbers. Reached only by the final sweep, an added Instagram account's
        // helper would be gone and its session could not be saved.
        var stops = BackendShutdown.Stops(pool).ToArray();
        string[] expected = [.. new[] { "google", "messenger", "instagram" }.SelectMany(service => pool.Added.Where(account => account.Registration.Service == service)
            .Select(account => $"{service}:{account.Registration.Key}").Prepend(service)), "voice"];
        Check(new[] { "google:", "messenger:", "instagram:" }.All(service => expected.Any(name => name.StartsWith(service, StringComparison.Ordinal))) && stops.Select(stop => stop.Name).SequenceEqual(expected), $"an account has no stop of its own at shutdown: {expected.Length} accounts, {stops.Length} stops");
        Check(BackendShutdown.Stops(recovered).Select(stop => stop.Name).SequenceEqual(new[] { "google", "messenger", $"messenger:{recoverable.Key}", "instagram", "voice" }));
        // With no helper running, each stop finishes at once and leaves nothing open.
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await Within(Task.WhenAll(stops.Select(stop => stop.Stop())));
        Check(stopping.Elapsed < TimeSpan.FromSeconds(1) && pool.Added.All(account => account.InstagramOf()?.IsConnected != true), "an added account's stop waited with no helper running");
        var shutdown = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Backends", "Services", "BackendShutdown.cs"));
        Check(shutdown.Contains("[.. Stops(provider.GetRequiredService<ProviderAccounts>()),", StringComparison.Ordinal)
            && shutdown.IndexOf("[.. Stops(", StringComparison.Ordinal) < shutdown.IndexOf("HelperConnection.WithinAsync(", StringComparison.Ordinal)
            && shutdown.IndexOf("HelperConnection.WithinAsync(", StringComparison.Ordinal) < shutdown.IndexOf("HelperConnection.StopAllAsync(", StringComparison.Ordinal),
            "added accounts are not stopped in the providers' bounded step, before the sweep");
        Console.WriteLine("PASS Shutdown stops every Google Messages, Messenger and Instagram account, the first and each added one, in the providers' bounded step, before the sweep");
    }

    private static async Task BackupAsync(string root, IStateProtector protector, ProviderAccounts pool)
    {
        var paths = new ServerBackupPaths(root, root);
        // A session-like sentinel beside the stores must never enter the allowlisted archive.
        foreach (var account in pool.Added)
        {
            Directory.CreateDirectory(account.Slot.Root);
            await File.WriteAllTextAsync(account.Slot.PathFor("credentials-never-export"), "synthetic-session-sentinel");
        }
        using var payload = new MemoryStream();
        var manifest = ServerBackupExport.Write(payload, paths, protector, new(false, null, null), null, "not_signed_in", "test", DateTimeOffset.UtcNow, default);
        Check(manifest.Accounts?.Count == 6 && manifest.LeftOut == "not_connected");
        payload.Position = 0;
        using var read = ServerBackupContents.Open(payload);
        read.Verify(default);
        Check(read.Manifest.Accounts!.Select(a => a.Account.Key).Distinct().Count() == 6);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(payload.ToArray()), System.IO.Compression.ZipArchiveMode.Read);
        Check(archive.Entries.All(e => !e.FullName.Contains("session") && !e.FullName.Contains("credentials") && !e.FullName.Contains("e2ee")));
        Console.WriteLine("PASS Account backup keeps immutable registry bindings, excludes session/device files and reports a missing saved Messenger export as incomplete");
    }
    private static void Check(bool value, string? what = null) { if (!value) throw new Exception("Multiple-account contract failed." + (what is null ? "" : " " + what)); }
    // A saved Messenger session in the original slot that can't say whose it is (not a session, no cookies, no account
    // cookie or one with no value) keeps the slot for that account: another account's sign-in is refused, and the same
    // account, named by the slot's saved conversation list, still signs in. The helper's account store of an account
    // signed out of the slot names nobody. Nothing saved takes anyone.
    private static async Task UnknownMessengerSlotAsync(string root, IStateProtector protector, MessengerBackend messenger)
    {
        var same = ProviderAccounts.Identity("messenger", "101");
        var other = ProviderAccounts.Identity("messenger", "202");
        var list = Path.Combine(Path.GetDirectoryName(messenger.SessionFile)!, "chats.protected");
        // An account signed out of this slot earlier keeps its store here.
        var earlier = Path.Combine(root, "Messenger", "accounts", MessengerKeptAccount.StoreKey("202"));
        Directory.CreateDirectory(earlier);
        File.WriteAllBytes(Path.Combine(earlier, "messages.db"), []);
        Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
        foreach (var unreadable in new[] { "not a session", "{\"cookies\":null}", "{\"cookies\":{\"xs\":\"synthetic\"}}", "{\"cookies\":{\"c_user\":null}}" })
        {
            await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes(unreadable)));
            await Refused(() => messenger.ValidateAccount!(other, default));
            await Refused(() => messenger.ValidateAccount!(same, default));
            MessengerChat[] chats = [new("1", "Someone", [new("101", "Me", true, "101"), new("303", "Someone", false, "303")], "", DateTimeOffset.UnixEpoch, false, false)];
            await File.WriteAllBytesAsync(list, await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(chats)));
            await messenger.ValidateAccount!(same, default);
            await Refused(() => messenger.ValidateAccount!(other, default));
            File.Delete(list);
        }
        File.Delete(messenger.SessionFile);
        await messenger.ValidateAccount!(other, default);
        Directory.Delete(Path.Combine(root, "Messenger", "accounts"), true);
        Console.WriteLine("PASS A saved Messenger session that can't say whose it is refuses another account into the original slot; the account its saved list names signs in");
    }

    // Read drift asks an Instagram conversation's own account whether a read held, from that account's memory, and asks
    // any other service's conversation of the router again. Both Instagram accounts connect through their own sign-in to
    // a stand-in helper, and are signed out after.
    private static async Task ReadKeptByAccountAsync(ProviderAccounts pool, GoogleMessagesBackend google, MessengerBackend messenger,
        MessageLink.App.Services.GoogleVoice.GoogleVoiceBackend voice, InstagramBackend first, ProviderAccounts.Account added)
    {
        var backend = added.InstagramOf()!;
        // The added account is the one its slot was bound to above; the first is any other.
        var addedKey = ProviderAccounts.Identity("instagram", "202");
        var firstKey = new string('d', 64);
        try
        {
            await ConnectInstagramAsync(backend, "202", addedKey);
            await ConnectInstagramAsync(first, "303", firstKey);
            var identity = new InstagramIdentity(addedKey, added.Slot.Ids);
            var firstIdentity = new InstagramIdentity(firstKey);
            var router = new MessagingRouter(new ConversationOwners(google, null!, messenger, voice, first)) { Accounts = pool };
            var row = new InstagramChat("t1", "Synthetic", [], null, 1000, true, false, false, false, "inbox");
            var asked = identity.Message("m1");
            backend.ReadMarks.Took(new InstagramReadPlan.Send(asked, "t1", "m1", 1000, "message", 0));
            backend.ReadMarks.Listed(backend.ReadMarks.BeginList(InstagramPollRead.Sweep), [row]);
            var chat = identity.Chat("t1");
            Check(chat.StartsWith("instagram:account:", StringComparison.Ordinal) && router.ReadKeptOf(chat) is InstagramReadKept { CopiesTell: false });
            Check(await router.ReadKeptOf(chat).AskAsync(chat, asked, default) == false, "an added Instagram account's read is not judged by that account");
            // The first account's same thread has no read taken: its own answer, not the added account's.
            Check(await router.ReadKeptOf(firstIdentity.Chat("t1")).AskAsync(firstIdentity.Chat("t1"), firstIdentity.Message("m1"), default) is null);
            Check(router.ReadKeptOf("messenger:1") is ReadAskedAgain { CopiesTell: true } && router.ReadKeptOf("google-direct:1") is ReadAskedAgain);
        }
        finally
        {
            await backend.SignOutAsync();
            await first.SignOutAsync();
        }
    }

    // Connects an Instagram account through its sign-in, to a stand-in helper whose session names the account and whose
    // list holds one synthetic conversation, t1.
    private static async Task ConnectInstagramAsync(InstagramBackend backend, string user, string accountKey)
    {
        backend.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
        {
            "hello" => new { protocol = 2 },
            "session" => new { accountKey, seqID = 1 },
            "ui.chats" => new[] { new InstagramChat("t1", "Synthetic", [], null, 1000, true, false, false, false, "inbox") },
            _ => new { },
        }));
        await backend.ConnectAsync(new() { ["ds_user_id"] = user, ["sessionid"] = "synthetic" });
        Check(backend.IsConnected);
    }

    // A saved Instagram pointer in the original slot that can't be read (held by another program here; sealed elsewhere
    // in life) or names no account (cut short) keeps the slot for its account: another account's sign-in is refused,
    // and the account its folder names, the one folder still holding a session, still signs in. A folder that moved
    // away, or a second folder with a session, names nobody. Signing out over such a pointer frees the slot.
    private static async Task UnknownInstagramSlotAsync(string root, IStateProtector protector, InstagramBackend instagram)
    {
        var same = ProviderAccounts.Identity("instagram", "101");
        var other = ProviderAccounts.Identity("instagram", "202");
        var folder = Path.Combine(root, "Instagram");
        var store = new InstagramSessionStore(folder, protector);
        var pointer = Path.Combine(folder, "active.protected");
        var otherSession = Path.Combine(folder, "accounts", other, "session.protected");
        var moved = Path.Combine(folder, "accounts", same, InstagramSessionStore.MovedAwayFile);
        foreach (var broken in new[] { "held", "not an account", same[..40] })
        {
            await store.SaveSessionAsync(JsonSerializer.SerializeToUtf8Bytes(new { accountKey = same }));
            if (broken != "held") await File.WriteAllBytesAsync(pointer, await protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes(broken)));
            using (broken == "held" ? new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                Check(instagram.HasSavedSession && await store.ActiveAccountAsync() is null, broken);
                await instagram.ValidateAccount!(same, default);
                await Refused(() => instagram.ValidateAccount!(other, default));
                File.WriteAllBytes(moved, []);
                await Refused(() => instagram.ValidateAccount!(same, default));
                File.Delete(moved);
                Directory.CreateDirectory(Path.GetDirectoryName(otherSession)!);
                File.WriteAllBytes(otherSession, []);
                await Refused(() => instagram.ValidateAccount!(same, default));
                await Refused(() => instagram.ValidateAccount!(other, default));
                // Another account's folder left with no session (its chats only) still makes two.
                File.Delete(otherSession);
                File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(otherSession)!, "chats.protected"), []);
                await Refused(() => instagram.ValidateAccount!(same, default));
                Directory.Delete(Path.GetDirectoryName(otherSession)!, true);
                Directory.Delete(Path.Combine(folder, "accounts", same), true);
                await Refused(() => instagram.ValidateAccount!(same, default));
                await Refused(() => instagram.ValidateAccount!(other, default));
            }
            // Signing out, as removing the account does, over a pointer nobody can read: the pointer and the account's
            // folder go, and the slot takes anyone.
            await store.SaveSessionAsync(JsonSerializer.SerializeToUtf8Bytes(new { accountKey = same }));
            if (broken != "held") await File.WriteAllBytesAsync(pointer, await protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes(broken)));
            else
            {
                // A pointer some program holds through the sign-out can't be deleted, so its account's folder stays
                // with it and still answers for the slot, and a stale folder of another account with a session makes
                // two rather than taking the slot.
                using (new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    await instagram.SignOutAsync();
                    Check(instagram.HasSavedSession && Directory.Exists(Path.Combine(folder, "accounts", same)), broken);
                    await instagram.ValidateAccount!(same, default);
                    Directory.CreateDirectory(Path.GetDirectoryName(otherSession)!);
                    File.WriteAllBytes(otherSession, []);
                    await Refused(() => instagram.ValidateAccount!(other, default));
                    Directory.Delete(Path.GetDirectoryName(otherSession)!, true);
                }
            }
            await instagram.SignOutAsync();
            Check(!instagram.HasSavedSession && !Directory.Exists(Path.Combine(folder, "accounts", same)), broken);
            await instagram.ValidateAccount!(other, default);
        }
        Console.WriteLine("PASS A saved Instagram pointer that can't say whose it is refuses another account into the original slot; the account its folder names signs in");
    }

    // The server engine's sign-in sequence (ProviderAccounts.OpenSignInAsync), which both hosts run with their own step:
    // a second sign-in on a held account is refused, and the account is let go however the sign-in ends.
    private static async Task SignInHoldsAsync(ProviderAccounts pool)
    {
        var added = pool.Added.First(account => account.MessengerOf() is not null);
        var available = pool.Available.Count;
        foreach (var (service, key) in new[] { ("messenger", added.Registration.Key), ("google", ProviderAccounts.FirstKey), ("messenger", ProviderAccounts.FirstKey), ("instagram", ProviderAccounts.FirstKey) })
        {
            var open = await pool.OpenSignInAsync(service, key, opened => opened, default);
            Check(open.Current, "an open sign-in's account is not current");
            await Refused(() => pool.OpenSignInAsync(service, key, opened => opened, default));
            await open.EndAsync();
            await open.EndAsync();
            await SignedInAsync(pool, service, key);
            await Refused(() => pool.OpenSignInAsync<object>(service, key, _ => throw new BackendException(BackendFailure.Unavailable, $"synthetic host step refusal"), default));
            await SignedInAsync(pool, service, key);
            using var cancel = new CancellationTokenSource();
            await CancelledAsync(() => pool.OpenSignInAsync<object?>(service, key, _ => { cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); return null; }, cancel.Token));
            await SignedInAsync(pool, service, key);
        }
        // Each service's first account is held on its own, though they share a key.
        var firstGoogle = await pool.OpenSignInAsync("google", ProviderAccounts.FirstKey, opened => opened, default);
        await SignedInAsync(pool, "messenger", ProviderAccounts.FirstKey);
        await firstGoogle.EndAsync();
        // A new account that fails, or is cancelled, in the host's step is discarded with its hold.
        await Refused(() => pool.OpenSignInAsync<object>("messenger", "new", _ => throw new BackendException(BackendFailure.Unavailable, $"synthetic host step refusal"), default));
        using (var cancel = new CancellationTokenSource())
            await CancelledAsync(() => pool.OpenSignInAsync<object?>("instagram", "new", _ => { cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); return null; }, cancel.Token));
        var pending = await pool.OpenSignInAsync("google", "new", opened => opened, default);
        await Refused(() => pool.OpenSignInAsync("google", pending.Account.Registration.Key, opened => opened, default));
        Check(pool.Available.Any(account => account.Registration.Key == pending.Account.Registration.Key), "a refused second sign-in discarded the open one's new account");
        await pending.EndAsync();
        Check(pool.Available.Count == available, "an ended new sign-in with no session kept its account");
    }

    // A new account whose session was saved but whose publish failed (the registry held open, as a backup reading it
    // does) is published by the next end: the Windows sign-in ends once on success and again in its cleanup.
    private static async Task PublishRetriedAsync(ProviderAccounts accounts, string root)
    {
        var saved = await accounts.OpenSignInAsync("messenger", "new", opened => opened, default);
        var savedKey = saved.Account.Registration.Key;
        var session = Path.Combine(root, "ProviderAccounts", savedKey, "Messenger", "session.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(session)!);
        await File.WriteAllBytesAsync(session, [1]);
        using (new FileStream(Path.Combine(root, "ProviderAccounts", "registry.protected"), FileMode.Open, FileAccess.Read, FileShare.Read))
            try { await saved.EndAsync(); throw new Exception("A publish over a held registry went through."); }
            catch (Exception held) when (held is IOException or UnauthorizedAccessException) { }
        Check(!accounts.Added.Any(account => account.Registration.Key == savedKey), "a failed publish published");
        await saved.EndAsync();
        Check(accounts.Added.Any(account => account.Registration.Key == savedKey), "a saved new account was not published by the end after a failed one");
        await saved.EndAsync();
        await accounts.RemoveAsync(savedKey);
    }

    // Opens a sign-in and ends it at once: the account it chose.
    private static async Task<ProviderAccounts.Account> SignedInAsync(ProviderAccounts pool, string service, string key)
    {
        var open = await pool.OpenSignInAsync(service, key, opened => opened, default);
        await open.EndAsync();
        return open.Account;
    }

    private static async Task CancelledAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { return; }
        throw new Exception("A cancelled sign-in went on.");
    }

    private static async Task Refused(Func<Task> action)
    {
        try { await action(); }
        catch (Exception failure) when (failure is ArgumentException or BackendException) { return; }
        throw new Exception("Cross-account operation was accepted.");
    }

    // An account added while typing is watched gets a watch of its own, and removing it ends that watch with its timer,
    // while the watch over the others goes on.
    private static async Task RemovedTypingAsync(ProviderAccounts pool, MessageLink.App.Services.ConversationOwners owners)
    {
        var added = await pool.AddAsync("messenger");
        var clock = new CountingClock();
        added.MessengerOf()!.Typing.Clock = clock;
        using var stop = new CancellationTokenSource();
        var watching = DrainAsync(new TypingRouter(owners, new ComposerActivity()) { Accounts = pool }.WatchAsync(stop.Token));
        try
        {
            // Its watch polls on its own timer (one tick reads the time once)...
            await Until(() => clock.Timers == 1 && clock.Reads > 0, "the added account's typing was never watched");
            await pool.RemoveAsync(added.Registration.Key);
            // ...until it is removed, and then not again.
            await Until(() => clock.Timers == 0, "a removed account's typing timer still runs");
            var reads = clock.Reads;
            // Fixed: a timer that no longer runs gives no signal; only its silence over a few ticks shows it.
            await Task.Delay(400);
            Check(clock.Reads == reads && !watching.IsCompleted, "a removed account's typing is still polled, or the whole watch ended with it");
        }
        finally
        {
            stop.Cancel();
            await watching;
        }
        Console.WriteLine("PASS Removing an account ends its typing watch and timer, and the watch over the other accounts goes on");
    }

    private static async Task DrainAsync(IAsyncEnumerable<TypingUpdate> updates)
    {
        try { await foreach (var _ in updates) { } }
        catch (OperationCanceledException) { }
    }

    // The system's time, counting how often it is read and the timers made from it that are not yet disposed. Not
    // ManualClock: the typing watch it counts runs on real timers.
    private sealed class CountingClock : TimeProvider
    {
        private int timers;
        private int reads;
        public int Timers => Volatile.Read(ref timers);
        public int Reads => Volatile.Read(ref reads);

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref reads);
            return System.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref timers);
            return new Counted(this, System.CreateTimer(callback, state, dueTime, period));
        }

        private sealed class Counted(CountingClock clock, ITimer inner) : ITimer
        {
            private int disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) Interlocked.Decrement(ref clock.timers);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    // The account set over the first account of each service, in a scratch folder: what MultipleAccountChecks and
    // MultipleAccountBackupChecks each start from.
    internal sealed class AccountSet : IAsyncDisposable
    {
        public required string Root { get; init; }
        public required StateImportChecks.Protector Protector { get; init; }
        public required GoogleSessionProfile Tokens { get; init; }
        public required SqlitePrivateStateStore State { get; init; }
        public required MediaDiskCache Disk { get; init; }
        public required GoogleMessagesBackend Google { get; init; }
        public required MessengerBackend Messenger { get; init; }
        public required IAppPresence Presence { get; init; }
        public required InstagramBackend Instagram { get; init; }
        public required GoogleSignInKeeper Keeper { get; init; }
        public required TestKit.IdleBackends Idle { get; init; }
        public required ProviderAccounts Pool { get; init; }

        public static async Task<AccountSet> OpenAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-accounts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new GoogleSessionProfile(protector, slot);
            var state = new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector);
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens, new PrivateState(state, tokens), protector, slot);
            var messenger = new MessengerBackend(protector, slot);
            var presence = new Presence();
            var instagram = new InstagramBackend(protector, presence, accountSlot: slot);
            var keeper = new GoogleSignInKeeper(google, new Browser(), tokens);
            var pool = new ProviderAccounts(protector, presence, new Browser(), state, disk, google, new(google, tokens, disk), keeper, messenger, instagram, new GoogleVoiceAccounts(new Browser(), protector), root);
            var set = new AccountSet
            {
                Root = root, Protector = protector, Tokens = tokens, State = state, Disk = disk, Google = google, Messenger = messenger, Presence = presence,
                Instagram = instagram, Keeper = keeper, Idle = new TestKit.IdleBackends(), Pool = pool,
            };
            await pool.LoadAsync();
            return set;
        }

        public async ValueTask DisposeAsync()
        {
            await Pool.DisposeAsync();
            await Idle.DisposeAsync();
            Keeper.Dispose();
            await Instagram.DisposeAsync();
            await Messenger.DisposeAsync();
            Google.Dispose();
        }
    }

    private sealed class Presence : IAppPresence { public bool Present => false; public event Action<bool>? Changed { add { } remove { } } }
    private sealed class RunFeed(TaskCompletionSource ran) : IRealtimeFeed
    {
        public Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            ran.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
    private sealed class CountingRestarter : IHelperRestarter
    {
        public int Calls;
        public SemaphoreSlim? Held;
        public bool HeldWhileCalled = true;
        public Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false)
        {
            Calls++;
            if (Held is { } held) HeldWhileCalled &= held.CurrentCount == 0;
            return Task.FromResult(new HelperRestartResult("reconnected", null, 0));
        }
    }
    // The first Google Messages account's connect port, never reached here: nothing is paired.
    private static IChatBackend NoConnect() => throw new InvalidOperationException("the first Google account's connect was reached");
    private sealed class RefusingDiscovery : IChatBackend
    {
        public int Calls;
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromException<BackendInfo>(new BackendException(BackendFailure.Unsupported, $"synthetic refusal"));
        }
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromException<IReadOnlyList<ChatAccount>>(new BackendException(BackendFailure.Unsupported, $"synthetic refusal"));
    }
    private sealed class Browser : IGoogleBrowser
    {
        public Task<GoogleRefreshResult> RefreshAsync(string service, string profileId, CancellationToken cancellationToken) => throw new Exception("A contract attempted a browser read.");
        public Task<GoogleSignInResult?> CreateProfileAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken cancellationToken) => throw new Exception("A contract attempted sign-in.");
        public bool HasProfile(string profileId, string service = GoogleSignInProfile.VoiceService) => false;
        public Task DeleteProfileAsync(string profileId, string service = GoogleSignInProfile.VoiceService) => Task.CompletedTask;
    }
}
