using System.Globalization;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.Server;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using MessageLink.SampleServer;

// Contacts saved through the phone (protocol 29): a PC hands a request to the server, the phone with "Save contacts
// from your PC" on takes it (woken by its push) and answers, and the PC is told. Over TLS against the real door, with a
// fake phone and a fake PC: the methods' limits, the one-phone rule, the request kept by its id so it is never made
// twice, a search the phone answers or lets run out, the signal kept from an older connection, the requests kept across
// a restart, and nothing personal in a log. The phone's own idempotency (its ledger and the look-up before a write) is
// the Android unit tests'.
internal static class PhoneContactsChecks
{
    public static async Task RunAsync()
    {
        Rules();
        await WireAsync();
        await KeptAsync();
        await OfflineAsync();
        PcWiring();
        Words();
    }

    // What the person is told of each answer: a request that went through passes as a short confirmation, and anything
    // else stays in the warning bar to be read. Nothing is said while the phone hasn't answered.
    private static void Words()
    {
        MessageLink.App.Services.ActionOutcome? Said(string state, string? name = null, string? existing = null, bool photo = false, bool removed = false) =>
            MessageLink.App.Services.ContactWords.Said(new PhoneContactState("r1", state, name), "Pixel", existing, photo, removed);
        Check(Said(PhoneContactStates.Saved) == new MessageLink.App.Services.ActionOutcome("Saved to your contacts.", Done: true));
        Check(Said(PhoneContactStates.Saved, existing: "Sam") == new MessageLink.App.Services.ActionOutcome("Added to Sam.", Done: true));
        Check(Said(PhoneContactStates.Saved, photo: true) is { Done: true, Text: "Saved the contact's photo." });
        Check(Said(PhoneContactStates.Saved, photo: true, removed: true) is { Done: true, Text: "Removed the contact's photo." });
        Check(Said(PhoneContactStates.Already, name: "Sam") is { Done: true, Text: "Already in your contacts as Sam." });
        Check(Said(PhoneContactStates.Waiting) is null);
        foreach (var refused in new[] { PhoneContactStates.NotFound, PhoneContactStates.Several, PhoneContactStates.Refused, PhoneContactStates.Full, PhoneContactStates.Unknown, "failed" })
            Check(Said(refused) is { Done: false, Text.Length: > 0 }, refused + " passes as a confirmation");
        Check(Said(PhoneContactStates.Refused)!.Text.StartsWith("Pixel can't save contacts now.", StringComparison.Ordinal));
        Console.WriteLine("PASS Add to contacts confirms a saved contact in passing and leaves every refusal to be read");
    }

    private const string Account = "owner.synthetic@example.com";
    private const string Number = "+1 312 555 0199";

    // What a PC may submit: the dialog and the door hold it to the same rules.
    private static void Rules()
    {
        PhoneContactRequest New(string id = "a1") => new(id, PhoneContactKinds.New, "Ann", "Lee", Number, "mobile");
        Check(PhoneContactRules.Submittable(New(), out _), "a plain new contact");
        Check(!PhoneContactRules.Submittable(New() with { Id = "" }, out _) && !PhoneContactRules.Submittable(New() with { Id = new string('a', PhoneContactLimits.Id + 1) }, out _)
            && !PhoneContactRules.Submittable(New() with { Id = "a b" }, out _), "a bad id");
        Check(!PhoneContactRules.Submittable(New() with { Kind = PhoneContactKinds.Search }, out _) && !PhoneContactRules.Submittable(New() with { Kind = "delete" }, out _), "a kind a PC may not submit");
        Check(!PhoneContactRules.Submittable(New() with { GivenName = null, FamilyName = " ", Company = null }, out var why) && why == "Enter a name.", "a contact with no name");
        Check(PhoneContactRules.Submittable(New() with { GivenName = null, FamilyName = null, Company = "Acme" }, out _), "a company alone is a name");
        Check(!PhoneContactRules.Submittable(New() with { Phone = "call me" }, out _) && !PhoneContactRules.Submittable(New() with { Phone = null }, out _), "no number");
        Check(!PhoneContactRules.Submittable(New() with { PhoneType = "pager" }, out _), "a type the phone has no word for");
        Check(!PhoneContactRules.Submittable(New() with { GivenName = new string('a', PhoneContactLimits.Name + 1) }, out _), "a name past the limit");
        Check(!PhoneContactRules.Submittable(New() with { Photo = Convert.ToBase64String([1, 2, 3]) }, out _), "a photo on a new contact");
        Check(!PhoneContactRules.Submittable(new PhoneContactRequest("a2", PhoneContactKinds.AddNumber, Phone: Number), out _), "a number for no contact");
        Check(PhoneContactRules.Submittable(new PhoneContactRequest("a3", PhoneContactKinds.Photo, Phone: Number), out _), "a photo's removal carries none");
        Check(!PhoneContactRules.Submittable(new PhoneContactRequest("a4", PhoneContactKinds.Photo, Phone: Number, Photo: "not base64!"), out _), "a photo that isn't one");
        Check(!PhoneContactRules.Submittable(new PhoneContactRequest("a5", PhoneContactKinds.Photo, Phone: Number, Photo: Convert.ToBase64String(new byte[PhoneContactLimits.PhotoBytes + 1])), out _),
            "a photo past the limit");
        Check(PhoneContactRules.Submittable(new PhoneContactRequest("a6", PhoneContactKinds.Photo, Phone: Number, Photo: Convert.ToBase64String(new byte[PhoneContactLimits.PhotoBytes])), out _),
            "a photo at the limit");
        Check(MessageLink.Core.Messaging.PhoneNumbers.Canonical("(312) 555-0199") == "+13125550199" && MessageLink.Core.Messaging.PhoneNumbers.Canonical("+44 20 7946 0000") == "+442079460000"
            && MessageLink.Core.Messaging.PhoneNumbers.Canonical("5550199") is null, "a number in its international form");
        Console.WriteLine("PASS Add to contacts through the phone: a request needs an id, a kind a PC may submit, a name (or a company), a number of a known type and a photo only on a photo request, each within its limit");
    }

    private static async Task WireAsync()
    {
        var google = new ServerPageChecks.GoogleStandIn();
        var world = new SampleWorld();
        using var events = new EventLog(new SampleProvider(world));
        var saved = new List<(string Phone, string Name)>();
        await using var server = new NetworkRig.Server(extend: services => services with { Events = events, Admin = new ServerPageChecks.Admin() },
            configure: options => options with { PushFolder = Path.Combine(Path.GetTempPath(), "messages-contacts-push-" + Guid.NewGuid().ToString("N")), PushHandler = google,
                ContactSaved = (phone, name) => { lock (saved) saved.Add((phone, name)); return Task.CompletedTask; } });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        var roots = new List<string>();
        ProtocolClient ClientAt(string name, int protocol, ServerStateCache? cache = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-contacts-client-" + Guid.NewGuid().ToString("N"));
            roots.Add(root);
            var settings = new MessageLink.App.Services.RemoteSettings(server.Socket, server.Pin, server.Code());
            var token = new ClientToken(Path.Combine(root, "Server"), new XorProtector(), MessageLink.App.Services.RemoteServer.TokenFile);
            var binding = new MessageLink.App.Services.ServerBinding(Path.Combine(root, "Server", MessageLink.App.Services.RemoteServer.ServerFile), new XorProtector());
            return new ProtocolClient(MessageLink.App.Services.RemoteServer.Connector(settings, token, binding, "0.0.0-test", name, lines.Add), "0.0.0-test", log: lines.Add,
                protocol: protocol, minProtocol: protocol, cache: cache);
        }
        try
        {
            using var phone = ClientAt("Pixel", ProtocolVersion.PhoneContacts);
            await Within(phone.ConnectAsync());
            var cache = new ServerStateCache();
            using var pc = ClientAt("Office PC", ProtocolVersion.PhoneContacts, cache);
            await Within(pc.ConnectAsync());
            using var older = ClientAt("Older PC", ProtocolVersion.PhoneContacts - 1);
            await Within(older.ConnectAsync());
            var pcFeed = await Within(pc.SubscribeEventsAsync(null, null));
            var olderFeed = await Within(older.SubscribeEventsAsync(null, null));
            var queue = server.Host.PhoneContacts!;
            queue.SearchWait = TimeSpan.FromMilliseconds(400);

            // An older client is answered not supported, and never told the signal.
            Check(await Throws<NotSupportedException>(() => Within(older.CallAsync<PhoneContactsStatus>(ProtocolMethods.PhoneContactsStatus))), "a client of 28 was served phoneContacts.status");
            Check((await Within(pc.CallAsync<PhoneContactsStatus>(ProtocolMethods.PhoneContactsStatus))).Phones.Count == 0, "a phone before any turned it on");
            Check((await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, new("r0", PhoneContactKinds.New, "Ann", "Lee", Number, "mobile")))).State
                == PhoneContactStates.Refused, "a request with no phone to save it was kept");
            Check((await Within(pc.CallAsync<PhoneContactSearchParams, PhoneContactSearch>(ProtocolMethods.PhoneContactsSearch, new("Ann")))).State == PhoneContactSearchStates.NoPhone);

            // Pushes on, the phone signed up, then the setting turned on: every device of 29 is told.
            using var rsa = RSA.Create(2048);
            Check(await server.Host.Pushes!.InstallAsync(ServerPageChecks.FirebaseSettings("com.natvlabs.messagelink"), ServerPageChecks.FirebaseKey(rsa)) == PushInstall.On);
            using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            var point = WebPushEncryption.Point(key);
            await Within(phone.CallAsync<PushOffer>(ProtocolMethods.PushOffer));
            await Within(phone.CallAsync<PushRegisterParams, Done>(ProtocolMethods.PushRegister,
                new PushRegisterParams("token-pixel", "com.natvlabs.messagelink", Convert.ToBase64String(point), Convert.ToBase64String(auth), true)));
            Check(await Throws<Exception>(() => Within(phone.CallAsync<PhoneContactsOfferParams, Done>(ProtocolMethods.PhoneContactsOffer, new(true, $" ")))), "on with no account");
            await Within(phone.CallAsync<PhoneContactsOfferParams, Done>(ProtocolMethods.PhoneContactsOffer, new(true, Account)));
            events.AppendSignal(new AccountSignal(AccountSignals.Sims));
            async Task<List<string>> SignalsUntilMarker(ClientEvents feed)
            {
                var seen = new List<string>();
                while (await Within(feed.ReadAsync()) is { } item)
                    if (item.Signal is { } signal) { if (signal.Name == AccountSignals.Sims) break; seen.Add(signal.Name); }
                return seen;
            }
            Check((await SignalsUntilMarker(pcFeed)).Contains(AccountSignals.PhoneContacts), "a PC of 29 was not told a phone turned it on");
            Check(!(await SignalsUntilMarker(olderFeed)).Contains(AccountSignals.PhoneContacts), "a client of 28 was told a word it does not know");
            var status = await Within(pc.CallAsync<PhoneContactsStatus>(ProtocolMethods.PhoneContactsStatus));
            Check(status.Phones is [{ Name: "Pixel", Account: Account, Connected: true }], "the status: " + JsonSerializer.Serialize(status, ProtocolJson.Options));

            // Submitted: kept, the phone (in the background now) woken urgently with a push that names nothing.
            await Within(phone.CallAsync<ClientStateParams, Done>(ProtocolMethods.ClientStateSet, new(false, false, [], false)));
            var sends = google.Sends.Count;
            var request = new PhoneContactRequest("r1", PhoneContactKinds.New, "Ann", "Lee", Number, "mobile", "Acme");
            Check((await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, request))).State == PhoneContactStates.Waiting);
            await Until(() => google.Sends.Count > sends, "the phone was not woken");
            var message = JsonNode.Parse(google.Sends[^1])!["message"]!;
            var opened = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(Convert.FromBase64String((string)message["data"]!["p"]!), key, point, auth), ProtocolJson.Options)!;
            Check(opened is { Kind: "contacts", ChatId: "", Title: null, Text: null } && (string?)message["android"]!["priority"] == "HIGH", "the wake push: " + google.Sends[^1]);
            // The same id again is the same request, never a second.
            Check((await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, request))).State == PhoneContactStates.Waiting);
            Check(await Throws<Exception>(() => Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, request with { Id = "r2", Photo = "AAAA" }))),
                "the door took a request the rules refuse");

            // Only the phone whose turn it is takes; a take left unanswered is offered again; an answer is kept for the
            // PC.
            Check((await Within(pc.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake))).Requests.Count == 0, "a PC took the phone's request");
            var taken = await Within(phone.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake));
            Check(taken.Requests is [{ Id: "r1", Kind: PhoneContactKinds.New, GivenName: "Ann", FamilyName: "Lee", Phone: Number, PhoneType: "mobile", Company: "Acme" }], "the take: " + taken.Requests.Count);
            Check((await Within(phone.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake))).Requests is [{ Id: "r1" }], "a take with no answer was not offered again");
            Check(await Throws<Exception>(() => Within(phone.CallAsync<PhoneContactDoneParams, Done>(ProtocolMethods.PhoneContactsDone, new("r1", PhoneContactStates.Waiting)))), "waiting as an answer");
            await Within(phone.CallAsync<PhoneContactDoneParams, Done>(ProtocolMethods.PhoneContactsDone, new("r1", PhoneContactStates.Saved, "Ann Lee")));
            lock (saved) Check(saved.SequenceEqual([(Number, "Ann Lee")]), "the server was not told the saved contact");
            // An answer again (the phone's ack lost, its ledger answering a second offer) changes nothing.
            await Within(phone.CallAsync<PhoneContactDoneParams, Done>(ProtocolMethods.PhoneContactsDone, new("r1", PhoneContactStates.Already, "Someone")));
            var results = await Within(pc.CallAsync<PhoneContactResultsParams, PhoneContactResults>(ProtocolMethods.PhoneContactsResults, new(["r1", "never"])));
            Check(results.Results is [{ Id: "r1", State: PhoneContactStates.Saved, Name: "Ann Lee" }, { Id: "never", State: PhoneContactStates.Unknown }], "the results");
            Check((await Within(phone.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake))).Requests.Count == 0, "an answered request was offered again");
            Check((await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, request))) is { State: PhoneContactStates.Saved },
                "the same id after its answer made a second request");

            // A search: the phone woken urgently, its matches handed to the PC; one it never answers runs out.
            sends = google.Sends.Count;
            var searching = pc.CallAsync<PhoneContactSearchParams, PhoneContactSearch>(ProtocolMethods.PhoneContactsSearch, new("Ann"));
            PhoneContactRequest? search = null;
            await Until(() => (search = phone.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake).Result.Requests.FirstOrDefault(r => r.Kind == PhoneContactKinds.Search)) is not null, "no search to take");
            Check(search!.Query == "Ann", "the search's words");
            await Within(phone.CallAsync<PhoneContactDoneParams, Done>(ProtocolMethods.PhoneContactsDone, new(search.Id, PhoneContactStates.Saved, Matches: [new("raw-7", "Ann Lee", 2)])));
            var found = await Within(searching);
            Check(found is { State: PhoneContactSearchStates.Answered, Matches: [{ Name: "Ann Lee", Numbers: 2 } match] } && match.Contact.EndsWith(".raw-7", StringComparison.Ordinal), "the search's answer");
            var contactKey = found.Matches![0].Contact;
            // A key the phone never gave, or one from another phone or account, goes nowhere.
            Check((await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, new("x1", PhoneContactKinds.AddNumber, Phone: Number, Contact: "raw-7")))).State == PhoneContactStates.NotFound
                && (await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, new("x2", PhoneContactKinds.AddNumber, Phone: Number, Contact: "000000000000.raw-7")))).State == PhoneContactStates.NotFound,
                "a contact key from elsewhere was kept");
            await Until(() => google.Sends.Count > sends, "the search did not wake the phone");
            Check((string?)JsonNode.Parse(google.Sends[^1])!["message"]!["android"]!["priority"] == "HIGH", "a search's wake was not urgent");
            // The server's clock moves only when the check moves it, in short steps until the call ends. The search's own
            // line says how long it waited by that clock: its wait and no more than two steps past it.
            var unanswered = pc.CallAsync<PhoneContactSearchParams, PhoneContactSearch>(ProtocolMethods.PhoneContactsSearch, new("Bea"));
            var step = TimeSpan.FromMilliseconds(50);
            await Until(() => { server.Time.Advance(step); return unanswered.IsCompleted; }, "the search never ran out");
            Check((await Within(unanswered)).State == PhoneContactSearchStates.NoAnswer, "a search the phone never answered");
            var waited = server.Lines.All.Select(line => Regex.Match(line, "^phone contacts search outcome=no_answer ms=(\\d+)$")).Last(match => match.Success);
            Check(long.Parse(waited.Groups[1].Value, CultureInfo.InvariantCulture) is var ms && ms >= queue.SearchWait.TotalMilliseconds && ms <= (queue.SearchWait + 2 * step).TotalMilliseconds,
                "a search waited other than its wait for an answer: " + waited.Value);
            Check(await Throws<Exception>(() => Within(pc.CallAsync<PhoneContactSearchParams, PhoneContactSearch>(ProtocolMethods.PhoneContactsSearch, new("A")))), "a one-letter search");

            // The PC's own service: told at once when the phone answers within its wait, later when it does not, and
            // nothing again by itself.
            var pcService = new MessageLink.App.Services.PhoneContacts(() => (pc, cache), lines.Add) { Settle = TimeSpan.FromSeconds(3) };
            var pump = Task.Run(async () =>
            {
                var feed = await pc.SubscribeEventsAsync(null, null);
                while (await feed.ReadAsync() is { } item) if (item.Signal is { } signal) cache.Signal(signal);
            });
            Check(await pcService.PhoneAsync() is { Name: "Pixel" }, "the PC's service saw no phone");
            var answering = Task.Run(async () =>
            {
                PhoneContactRequest? next = null;
                await Until(() => (next = phone.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake).Result.Requests.FirstOrDefault()) is not null, "nothing for the phone");
                Check(next!.Contact == "raw-7", "the phone was given the tagged key");
                await phone.CallAsync<PhoneContactDoneParams, Done>(ProtocolMethods.PhoneContactsDone, new(next.Id, PhoneContactStates.Already, "Ann Lee"));
            });
            var told = new List<PhoneContactState>();
            var quick = await Within(pcService.SubmitAsync(new("p1", PhoneContactKinds.AddNumber, Phone: Number, PhoneType: "work", Contact: contactKey), later: told.Add));
            await Within(answering);
            Check(quick is { State: PhoneContactStates.Already, Name: "Ann Lee" } && told.Count == 0, "an answer within the wait: " + quick.State);
            pcService.Settle = TimeSpan.FromMilliseconds(100);
            var slow = await Within(pcService.SubmitAsync(new("p2", PhoneContactKinds.Photo, Phone: Number, Photo: Convert.ToBase64String([0x89, 0x50, 0x4e, 0x47])), later: told.Add));
            Check(slow.State == PhoneContactStates.Waiting && told.Count == 0, "a request the phone had not answered");
            var photo = (await Within(phone.CallAsync<PhoneContactTake>(ProtocolMethods.PhoneContactsTake))).Requests.Single();
            Check(photo is { Id: "p2", Kind: PhoneContactKinds.Photo, Photo: "iVBORw==" }, "the photo's bytes");
            await Within(phone.CallAsync<PhoneContactDoneParams, Done>(ProtocolMethods.PhoneContactsDone, new("p2", PhoneContactStates.Saved)));
            await Until(() => told.Count == 1, "the later answer was never told");
            Check(told[0] is { Id: "p2", State: PhoneContactStates.Saved }, "the later answer");

            // Turned off: nothing offered, nothing taken.
            await Within(phone.CallAsync<PhoneContactsOfferParams, Done>(ProtocolMethods.PhoneContactsOffer, new(false)));
            await Until(() => pcService.PhoneAsync().Result is null, "the PC still offered it with the phone's setting off");
            Check((await Within(pc.CallAsync<PhoneContactRequest, PhoneContactState>(ProtocolMethods.PhoneContactsSubmit, request with { Id = "r9" }))).State == PhoneContactStates.Refused);

            var all = server.Lines.All.Concat(lines.All).ToList();
            Check(all.Any(line => line.StartsWith("phone contacts submitted kind=new", StringComparison.Ordinal)) && all.Any(line => line.StartsWith("phone contacts done kind=new outcome=saved", StringComparison.Ordinal)),
                "the server's lines");
            Check(all.All(line => !line.Contains("Ann", StringComparison.Ordinal) && !line.Contains("5550199", StringComparison.Ordinal) && !line.Contains("555 0199", StringComparison.Ordinal)
                && !line.Contains("owner.synthetic", StringComparison.Ordinal)
                && !line.Contains("Acme", StringComparison.Ordinal) && !line.Contains("raw-7", StringComparison.Ordinal)), "a name, number, account or contact reached a log");
            Console.WriteLine("PASS Protocol 29 over TLS: a phone turns Save contacts from your PC on with its account and every device of 29 is told (one of 28 is not, and is answered not supported); a PC's request is kept by its id, never twice, the phone woken urgently by a push naming nothing, taken only by that phone and offered again until answered; a search wakes it urgently and runs out when unanswered; the PC's service tells an answer at once or later; turned off, nothing is offered; no name, number or account in a log");
        }
        finally
        {
            foreach (var root in roots) try { Directory.Delete(root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    // Kept across a restart: what waits still waits for the phone, an answer's photo goes, and the phone stays on.
    private static async Task KeptAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-contacts-kept-" + Guid.NewGuid().ToString("N"));
        try
        {
            var lines = new List<string>();
            var announced = 0;
            Task<PhoneContactsQueue> Open() => PhoneContactsQueue.LoadAsync(folder, new XorProtector(), _ => true, _ => "Pixel", _ => false, _ => false,
                (_, _) => Task.FromResult(false), () => announced++, TimeProvider.System, lines.Add);
            var first = await Open();
            await first.OfferAsync("phone-1", new(true, Account));
            await first.SubmitAsync(new("k1", PhoneContactKinds.Photo, Phone: Number, Photo: "AAAA"));
            await first.SubmitAsync(new("k2", PhoneContactKinds.New, "Bea", null, Number, "home"));
            Check((await first.TakeAsync("phone-1")).Requests.Count == 2);
            await first.DoneAsync("phone-1", new("k2", PhoneContactStates.Saved, "Bea"));
            Check(!File.ReadAllText(Path.Combine(folder, PhoneContactsQueue.FileName)).Contains("Bea", StringComparison.Ordinal), "the file is not sealed");
            var second = await Open();
            Check((await second.StatusAsync()).Phones is [{ Account: Account }] && second.SavesContacts("phone-1"), "the phone's setting was not kept");
            Check((await second.TakeAsync("phone-1")).Requests is [{ Id: "k1", Photo: "AAAA" }], "a taken request was not kept with its photo");
            Check((await second.ResultsAsync(["k2"])).Results is [{ State: PhoneContactStates.Saved, Name: "Bea" }], "an answer was not kept");
            Check((await second.TakeAsync("phone-2")).Requests.Count == 0, "a phone without the setting took it");
            // A second phone turned on later takes the turn for what nobody took, never what the first one took (it may
            // have written it).
            await second.OfferAsync("phone-2", new(true, $"other@example.com"));
            await second.SubmitAsync(new("k3", PhoneContactKinds.New, "Cy", null, "+1 646 555 0100", "mobile"));
            Check((await second.TakeAsync("phone-2")).Requests is [{ Id: "k3" }], "the newer phone did not take the turn, or took the first one's request");
            Check((await second.TakeAsync("phone-1")).Requests is [{ Id: "k1" }], "the first phone lost what it took");
            await second.DoneAsync("phone-2", new("k1", PhoneContactStates.Saved));
            Check((await second.ResultsAsync(["k1"])).Results is [{ State: PhoneContactStates.Waiting }], "another phone answered the first one's request");
            // Off, or removed, with a request taken and unanswered: unknown, for the person to check, never handed on.
            await second.OfferAsync("phone-1", new(false));
            await second.ForgetAsync("phone-2");
            Check((await second.ResultsAsync(["k1", "k3"])).Results.All(result => result.State == PhoneContactStates.Unknown), "a stranded request was handed on");
            Check(announced >= 4, "a change was not announced");

            // A disk that will not take the write: a submit is not promised, and a take hands out nothing it could not
            // record.
            var broken = new Breakable();
            var third = await PhoneContactsQueue.LoadAsync(folder, broken, _ => true, _ => "Pixel", _ => false, _ => false, (_, _) => Task.FromResult(false), () => { }, TimeProvider.System, lines.Add);
            await third.OfferAsync("phone-3", new(true, Account));
            Check((await third.SubmitAsync(new("k4", PhoneContactKinds.New, "Di", null, "+1 718 555 0100", "mobile"))).State == PhoneContactStates.Waiting);
            broken.Fail = true;
            Check((await third.SubmitAsync(new("k5", PhoneContactKinds.New, "Ed", null, "+1 718 555 0101", "mobile"))).State == PhoneContactStates.Failed, "a submit not on disk was promised");
            Check((await third.TakeAsync("phone-3")).Requests.Count == 0, "a take handed out what it could not record");
            broken.Fail = false;
            Check((await third.TakeAsync("phone-3")).Requests is [{ Id: "k4" }], "the request was lost with the failed take");
            Console.WriteLine("PASS Phone contacts are kept sealed across a restart: the phone's setting, a taken request with its photo, an answer; a request is its taker's for good, a newer phone takes only what nobody took, and one turned off or removed leaves what it took unknown");
        }
        finally { try { Directory.Delete(folder, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
    }

    private static async Task OfflineAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-contacts-offline-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new ManualClock(new(2026, 11, 6, 0, 0, 0, TimeSpan.Zero));
            var protector = new XorProtector();
            var lines = new List<string>();
            Task<PhoneContactsQueue> Open() => PhoneContactsQueue.LoadAsync(folder, protector, _ => true, _ => "Synthetic phone", _ => false, _ => false,
                (_, _) => Task.FromResult(false), () => { }, clock, lines.Add);
            var queue = await Open();
            await queue.OfferAsync("phone", new(true, Account));
            // Existing contact keys come from that phone's search; the subsequent write may wait while the phone is
            // offline.
            var searching = queue.SearchAsync("Synthetic", CancellationToken.None);
            var search = (await queue.TakeAsync("phone")).Requests.Single();
            await queue.DoneAsync("phone", new(search.Id, PhoneContactStates.Saved, Matches: [new("17", "Synthetic contact", 1)]));
            var key = (await searching).Matches!.Single().Contact;
            PhoneContactRequest[] requests = [
                new("offline-new", PhoneContactKinds.New, "Synthetic", Phone: Number),
                new("offline-add", PhoneContactKinds.AddNumber, Phone: Number, Contact: key),
                new("offline-photo", PhoneContactKinds.Photo, Phone: Number, Photo: "iVBORw=="),
                new("offline-remove-photo", PhoneContactKinds.Photo, Phone: Number),
            ];
            foreach (var request in requests) Check((await queue.SubmitAsync(request)).State == PhoneContactStates.Waiting);
            queue = await Open();
            Check((await queue.StatusAsync()).Phones is [{ Connected: false }], "an offline phone remains eligible after restart");
            var taken = (await queue.TakeAsync("phone")).Requests;
            Check(taken.Count == requests.Length && taken.Single(r => r.Id == "offline-add").Contact == "17"
                && taken.Single(r => r.Id == "offline-photo").Photo == "iVBORw==" && taken.Single(r => r.Id == "offline-remove-photo").Photo is null,
                "offline requests lost their target or photo across restart");
            foreach (var request in taken) await queue.DoneAsync("phone", new(request.Id, PhoneContactStates.Saved));
            queue = await Open();
            Check((await queue.TakeAsync("phone")).Requests.Count == 0
                && (await queue.ResultsAsync(requests.Select(r => r.Id).ToArray())).Results.All(r => r.State == PhoneContactStates.Saved),
                "completed offline requests were offered twice or lost their answers");
            var kept = System.Text.Encoding.UTF8.GetString(await protector.UnprotectAsync(await File.ReadAllBytesAsync(Path.Combine(folder, PhoneContactsQueue.FileName))));
            Check(!kept.Contains("iVBORw==", StringComparison.Ordinal), "an answered photo was retained");

            // Switching accounts strands an existing-contact request; a restart must preserve that outcome.
            Check((await queue.SubmitAsync(new("old-account", PhoneContactKinds.AddNumber, Phone: Number, Contact: key))).State == PhoneContactStates.Waiting);
            Check((await queue.ResultsAsync(["old-account"])).Results.Single().State == PhoneContactStates.Waiting);
            await queue.OfferAsync("phone", new(true, $"other.synthetic@example.com"));
            Check(lines.Any(line => line.StartsWith("phone contacts phone on=yes ", StringComparison.Ordinal) && line.EndsWith(" stranded=1", StringComparison.Ordinal)),
                "the account switch did not strand the queued request");
            queue = await Open();
            Check((await queue.ResultsAsync(["old-account"])).Results.Single().State == PhoneContactStates.Unknown
                && (await queue.TakeAsync("phone")).Requests.Count == 0, "an existing-contact request crossed accounts");
            Check((await queue.SubmitAsync(new("stale-key", PhoneContactKinds.AddNumber, Phone: Number, Contact: key))).State == PhoneContactStates.NotFound);

            Check((await queue.SubmitAsync(new("expired-photo", PhoneContactKinds.Photo, Phone: Number, Photo: "iVBORw=="))).State == PhoneContactStates.Waiting);
            clock.Now += TimeSpan.FromDays(PhoneContactLimits.KeptDays) + TimeSpan.FromSeconds(1);
            queue = await Open();
            // The four completed requests, the stranded one and the waiting photo all reach their retention limit.
            Check(lines.Contains($"phone contacts expired count={requests.Length + 2}"), "the restart did not prune the held requests");
            Check((await queue.TakeAsync("phone")).Requests.Count == 0
                && (await queue.ResultsAsync(["expired-photo"])).Results.Single().State == PhoneContactStates.Unknown, "an expired offline request was offered");
            Console.WriteLine("PASS Offline new contact, existing contact and photo set/remove requests survive restart once; answers drop photo bytes, account changes strand existing-contact requests, and expired requests never reach the phone");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    // What only the window shows: every way to Add to contacts asks whether a phone saves contacts, and nothing reaches
    // Google from this PC.
    private static void PcWiring()
    {
        var root = RepositoryRoot();
        string Read(params string[] parts) => File.ReadAllText(Path.Combine([root, "src", "MessageLink.App", .. parts]));
        var dialog = Read("Views", "AddContactDialog.cs");
        var photo = Read("MainWindow.ChatSettings.cs");
        Check(dialog.Contains("await App.Ports.PhoneContacts.PhoneAsync() is null) return [];", StringComparison.Ordinal), "Add to contacts is offered without a phone that saves contacts");
        Check(photo.Contains("await App.Ports.PhoneContacts.PhoneAsync() is not { } saver", StringComparison.Ordinal), "the photo question is asked without a phone that saves contacts");
        Check(!File.Exists(Path.Combine(root, "src", "MessageLink.Backends", "Services", "GoogleContacts.cs")), "the PC's own Google client is back");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
            Check(!File.ReadAllText(file).Contains("people.googleapis.com", StringComparison.Ordinal), "the People API is reached from " + Path.GetFileName(file));
        Console.WriteLine("PASS Add to contacts, Existing contact and the contact photo are offered only while a phone saves contacts, and nothing on the PC reaches Google's People API");
    }

    private sealed class Breakable : MessageLink.Core.Services.IStateProtector
    {
        private readonly XorProtector inner = new();
        public bool Fail;
        public Task<byte[]> ProtectAsync(byte[] value) => Fail ? throw new System.Security.Cryptography.CryptographicException("full") : inner.ProtectAsync(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => inner.UnprotectAsync(value);
    }

    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PhoneContactsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
