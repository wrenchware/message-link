package com.wrenchware.messages

import android.app.Application
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.wrenchware.messages.live.InboxCache
import com.wrenchware.messages.live.LiveInbox
import com.wrenchware.messages.live.MessageMatch
import com.wrenchware.messages.protocol.ContactOptions
import com.wrenchware.messages.protocol.ContactPerson
import com.wrenchware.messages.protocol.GroupOptions
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.async
import com.wrenchware.messages.live.SavedServer
import com.wrenchware.messages.live.ServerStore
import com.wrenchware.messages.model.Body
import com.wrenchware.messages.model.CallKind
import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.InboxView
import com.wrenchware.messages.model.Label
import com.wrenchware.messages.model.LabelColour
import com.wrenchware.messages.model.Member
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.model.Picture
import com.wrenchware.messages.model.Route
import com.wrenchware.messages.model.Service
import com.wrenchware.messages.model.Status
import com.wrenchware.messages.protocol.MessageActionOptions
import com.wrenchware.messages.protocol.NetworkJoin
import com.wrenchware.messages.protocol.Link
import com.wrenchware.messages.protocol.ServerAddress
import com.wrenchware.messages.protocol.tailnetReason
import com.wrenchware.messages.tailnet.PhoneTailnet
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.LocalDateTime

/** A batch of deletes: [failed] were asked and not done, [notTried] never asked, as the inbox they were for was gone. */
internal data class DeleteTally(val failed: Int, val notTried: Int)

/** Deletes [ids] one after another while [still] holds (asked before each); stops at the first that it does not. */
internal suspend fun deleteInTurn(ids: List<String>, still: () -> Boolean, delete: suspend (String) -> Boolean): DeleteTally {
    var failed = 0
    for ((i, id) in ids.withIndex()) {
        if (!still()) return DeleteTally(failed, ids.size - i)
        if (!delete(id)) failed++
    }
    return DeleteTally(failed, 0)
}

/** What the app is showing: nothing joined yet, the sample inbox (made-up people, nothing leaves the phone), or the joined server. */
sealed interface Mode {
    /** The saved server is being opened, off the main thread, at launch: nothing is drawn or started for it (the splash holds), never the join screen. */
    data object Opening : Mode
    data object NotJoined : Mode
    /** The demo: the same live inbox as against a server, over the made-up server in this process (SampleServer). Nothing reaches the network. */
    class Sample(val inbox: LiveInbox, val server: com.wrenchware.messages.sample.SampleServer) : Mode
    data class Live(val inbox: LiveInbox, val server: ServerAddress) : Mode
    /** Joined, but what the phone saved about its server would not open just now (its keystore): a calm wait that tries again, never the join screen. */
    data class Unopened(val tries: Int) : Mode
}

/**
 * The inbox as live state for the screens. Every change goes through [LiveInbox] and the list follows what its server says: the
 * joined one ([Mode.Live]), or in the demo ([Mode.Sample]) the made-up one in this process, which nothing leaves.
 */
class InboxStore(application: Application) : AndroidViewModel(application), com.wrenchware.messages.ui.conversation.ComposerPort {
    private val servers = ServerStore(application)
    private val app = runCatching { application.packageManager.getPackageInfo(application.packageName, 0).versionName }.getOrNull() ?: "0.1"
    val appVersion get() = "$app-android"

    var mode by mutableStateOf<Mode>(Mode.Opening)
        private set
    /** How the phone stands with its server (in the demo, the one in this process); null with none. */
    var link by mutableStateOf<Link?>(null)
        private set
    /** The server's first list has not come yet. */
    var loading by mutableStateOf(false)
        private set
    /** The server sends this phone notifications (it took this phone's push address); the app then asks for the notification permission once. */
    var pushOn by mutableStateOf(false)
        private set
    /** This phone's keystore cannot make the key pushes are sealed to: Settings says so. */
    var pushUnsupported by mutableStateOf(false)
        private set
    /** The server sends pushes, but its Firebase project has no app for this phone's package: Settings names the one to add. */
    var pushNoApp by mutableStateOf(false)
        private set
    /** This build's package, which the server's Firebase project needs an app for. */
    val packageName: String = application.packageName

    // This phone's push address, as the live inbox registers it.
    private val pushes = object : com.wrenchware.messages.live.PushAddress {
        override val packageName: String = application.packageName
        override suspend fun tokenFor(offer: com.wrenchware.messages.protocol.PushOffer) = com.wrenchware.messages.push.PhonePushes.tokenFor(getApplication(), offer)
        override fun publicKey() = com.wrenchware.messages.push.PhonePushes.publicKey()
        override fun auth() = com.wrenchware.messages.push.PhonePushes.auth(getApplication())
        override val tokenChanges get() = com.wrenchware.messages.push.PhonePushes.tokenChanges
    }

    /** A conversation a tapped notification asked for, by its service's id, until the list has it open. */
    var openRequest by mutableStateOf<String?>(null)
        private set
    // When it was asked for, whether the list had rows then (a cold start has none) and from where, for the diary's line
    // once it opens: a tapped notification shows the list first, and the conversation slides in over it.
    private var openAsked = 0L
    private var openListed = false
    private var openVia = ""

    /** The page of the services' own notification settings, asked for by the server status notice (ServerWatch) until it shows. */
    var servicesPageRequest by mutableStateOf(false)

    /** [via], for the diary only: notification (a tapped notification or conversation shortcut), search or share. */
    fun requestOpen(chatId: String, via: String = "notification") {
        openRequest = chatId
        openAsked = android.os.SystemClock.uptimeMillis()
        openListed = chats.isNotEmpty()
        openVia = via
    }

    /**
     * A conversation asked for from outside the app (a notification, a shortcut, a share) is waiting: it opens where the app opens, without sliding in over
     * the list, and Android's splash waits for it. One picked from search inside the app slides in as any tap does.
     */
    val openFromOutside get() = openRequest != null && openVia != "search"

    /** The id the list shows for [chatId]: its own, or the merge it belongs to; null while the list does not have it. */
    fun listIdOf(chatId: String): String? = chats.firstOrNull { chat -> chat.id == chatId || chatId in chat.sourceChatIds || chat.members.any { it.chatId == chatId } }?.id

    /** The asked-for conversation is open (MessageLinkApp), [animated] whether it slid in (openSlides), for the diary only. */
    fun openRequestDone(animated: Boolean) {
        if (openRequest != null && openAsked != 0L) diary(openRequestLine(android.os.SystemClock.uptimeMillis() - openAsked, openListed, animated, openVia))
        openRequest = null
        openAsked = 0L
    }

    /** Send later is offered: against a server that keeps and sends it itself (its state says so; the demo's does). */
    var canSchedule by mutableStateOf(true)
        private set
    /** Send later takes photos and files too: against a server of protocol 37 that keeps Send later (LiveInbox.canScheduleFiles). */
    var canScheduleFiles by mutableStateOf(false)
        private set
    override val schedulesFiles get() = canScheduleFiles
    /** Repeating prompts are offered in Hermes threads: only against a server that keeps and sends them (its limits' repeats); never in the demo. */
    var canRepeat by mutableStateOf(false)
        private set
    /**
     * Whether the first screen has what it needs to draw: true at once without a server or in the demo, and against the server once the list this phone
     * kept has been read (LiveInbox.ready). Android's splash waits on it (MainActivity), so a phone with a kept list opens on its conversations.
     */
     var ready = true
        private set

    /** Every conversation, replaced whole on each change (one snapshot write, never cleared and refilled). */
    var chats: List<Chat>
        get() = chatsState
        private set(value) { chatsState = value; settlePromotion() }
    private var chatsState by mutableStateOf<List<Chat>>(emptyList())
    private var viewState by mutableStateOf<InboxView>(InboxView.All)
    var view: InboxView
        get() = viewState
        set(value) { if (value != viewState) stayingInView = null; viewState = value }
    /**
     * The conversation opened from the Unread or Drafts view, kept in it while the person stays in the view, as Gmail keeps an opened
     * mail in a filtered list: otherwise, read on opening or its draft sent, it would fade out of the list as the conversation slides in
     * and be gone on coming back. Another opened, or another view, lets it go.
     */
    private var stayingInView by mutableStateOf<String?>(null)
    /** The conversation New chat opened: first in the list below the pinned ones, and in Inbox even while archived, until another is opened. */
    private var promotion by mutableStateOf<com.wrenchware.messages.live.InboxViews.Promotion?>(null)

    /**
     * A conversation New chat opened, by any of its ids: first in the list until another is opened. Its row is named now, as the PC names it, so a member
     * later taken out of a merge does not take the place from the merge.
     */
    fun promote(id: String) { promotion = com.wrenchware.messages.live.InboxViews.Promotion(listIdOf(id) ?: id); settlePromotion() }

    // The conversation New chat opened, read again as the list has it now, a move into the archive still being asked included: archived or marked spam
    // since the list last read it, here or on another device, it is let go and leaves Inbox as any other conversation does.
    private fun settlePromotion() {
        val now = promotion ?: return
        val row = chatsState.firstOrNull { it.id == now.id } ?: return
        promotion = now.after(archiving[row.id] ?: row.archived, row.spam)
    }
    /** The PC's Services filter: null shows every service. */
    var service by mutableStateOf<Service?>(null)
    var query by mutableStateOf("")
    /** Voicemails already played; the others show as New. */
    val heard = mutableStateListOf<String>()
    private var watch: Job? = null
    /** The phone's copy of the joined server's list (InboxCache), forgotten with the server. */
    private var cache: InboxCache? = null
    private var leaving: Job? = null

    /** The inbox shown: the joined server's, or the demo's. */
    private val live get() = when (val now = mode) {
        is Mode.Live -> now.inbox
        is Mode.Sample -> now.inbox
        else -> null
    }

    // ---- The saved server (live/ServerStore.kt): opened even when the keystore fails for a moment, and found again on the tailnet ----
    // Declared before init, which opens it.

    private val reopening = com.wrenchware.messages.live.Reopening(servers::open)
    private var opening: Job? = null
    /** The server the live inbox talks to, for Find the server again. */
    private var liveServer: SavedServer? = null
    /** Find the server again is under way. */
    var findingAgain by mutableStateOf(false)
        private set

    /** Live once what was saved opens; the first screen only when nothing is saved; otherwise [Mode.Unopened], trying again until it opens. */
    private fun openSaved() {
        opening?.cancel()
        // The saved server is opened off the main thread: until it has answered, the splash stays (MainActivity), so neither
        // the first screen nor an empty list shows a frame before the conversations of a joined phone.
        ready = false
        // The join screen's effects (a Tailscale follow among them) must not run behind the splash for a joined phone.
        if (mode == Mode.NotJoined) mode = Mode.Opening
        opening = viewModelScope.launch {
            val saved = reopening.await { tries, cause ->
                android.util.Log.w("MessageLink", "server saved unopened tries=$tries type=${cause.javaClass.simpleName}")
                mode = Mode.Unopened(tries)
                ready = true
            }
            when (saved) {
                is com.wrenchware.messages.live.SavedJoin.Joined -> {
                    markJoined()
                    goLive(saved.server)
                    // A join code opened while the saved server was still being read: this phone already has one.
                    pendingCode?.let { pendingCode = null; takeJoinCode(it.first, it.second) }
                }
                else -> {
                    mode = Mode.NotJoined
                    startPage = if (joinedBefore()) StartPage.Join else StartPage.Welcome
                    ready = true
                    pendingCode?.let { pendingCode = null; takeJoinCode(it.first, it.second) }
                }
            }
        }
    }

    /** Try again, from the screen of a saved server that would not open. */
    fun openAgain() = reopening.nudge()

    /**
     * Find the server again, from the inbox while the server cannot be reached through Tailscale: for a server whose Tailscale state was reset, which the
     * phone refuses by itself. Whatever it comes to is said (SavedServer.FoundAgain.words); a device is kept only once its certificate matches the pin.
     */
    fun findServerAgain() {
        val server = liveServer ?: return
        val inbox = live ?: return
        if (findingAgain) return
        findingAgain = true
        viewModelScope.launch {
            val found = try { withContext(Dispatchers.IO) { server.findAgain(appVersion) } } finally { findingAgain = false }
            android.util.Log.i("MessageLink", "tailnet server found again outcome=${found.javaClass.simpleName}")
            // Forgotten while it looked: nothing to say about a server this phone no longer has.
            if (live !== inbox) return@launch
            notices.emit(found.words(server.address.host))
            // Connected now rather than at the session's next try.
            if ((found is SavedServer.FoundAgain.Found || found is SavedServer.FoundAgain.Same) && live === inbox && link !is Link.Connected) {
                inbox.session.stop()
                inbox.session.start()
            }
        }
    }

    // Declared before init: goLive, which init reaches when the phone is joined, sets it at once. Declared after init, its
    // state would not exist yet when goLive sets it, and a joined phone would crash at launch.
    /** The starred messages, newest saved first, here and on the PC. */
    var saved by mutableStateOf(com.wrenchware.messages.model.SavedList())
        private set

    // What handing the list to the screens and working out the rows shown cost on the main thread (fixed-format lines, counts and milliseconds only).
    // Declared before init, which goLive's collectors may reach.
    private val applyTimes = com.wrenchware.messages.live.Timings("inbox_apply", { android.util.Log.i("MessageLink", it) })
    private val visibleTimes = com.wrenchware.messages.live.Timings("inbox_visible", { android.util.Log.i("MessageLink", it) })

    // The first screens' state (first run), declared before init: openSaved, which init starts, sets them.
    /** Which of the first screens shows while no server is joined. */
    var startPage by mutableStateOf(StartPage.Welcome)
        private set
    private val firstRun by lazy { getApplication<Application>().getSharedPreferences("first-run", android.content.Context.MODE_PRIVATE) }
    /** A server's join code being followed (scanned, or its link opened from outside); null on the usual join screen. */
    var joinCode by mutableStateOf<com.wrenchware.messages.protocol.JoinLink?>(null)
        private set
    /** Why the last code read could not be used, said on the join screen. */
    var codeProblem by mutableStateOf<String?>(null)
        private set
    // A code opened while the saved server was still being read, with where it came from: taken once it is known whether this phone has a server.
    private var pendingCode: Pair<String, String>? = null
    /** Whether the code is followed to the server's home address rather than through Tailscale. Here, not in the screen, which is made afresh after each try. */
    var codeByAddress by mutableStateOf(false)

    /** A fixed-format line from the main thread: to logcat at once, and to the diary with its file written off the main thread. */
    private fun diary(line: String) {
        android.util.Log.i("MessageLink", line)
        viewModelScope.launch(Dispatchers.IO) { com.wrenchware.messages.push.PhoneDiary.write(line) }
    }

    init {
        val began = android.os.SystemClock.uptimeMillis()
        PhoneTailnet.init(application)
        openSaved()
        android.util.Log.i("MessageLink", com.wrenchware.messages.protocol.Opening.line("store", "took_ms=${android.os.SystemClock.uptimeMillis() - began}"))
    }

    /**
     * The demo, to look around without a server: the live inbox over the made-up server in this process (SampleServer). It keeps nothing on the phone (no
     * InboxCache), registers no pushes and is no push's inbox, so it starts afresh each time and leaves nothing behind.
     */
    fun useSample() {
        stopLive()
        stopTailnet()
        val log: (String) -> Unit = { line -> android.util.Log.i("MessageLink", line) }
        val server = com.wrenchware.messages.sample.SampleServer(viewModelScope, log = log)
        val inbox = LiveInbox(viewModelScope, server, appVersion, log = log)
        mode = Mode.Sample(inbox, server)
        chats = emptyList()
        inboxChats = emptyList()
        ahead.clear()
        heard.clear()
        heard.add(com.wrenchware.messages.sample.SampleWorld.HEARD_VOICEMAIL)
        saved = com.wrenchware.messages.model.SavedList()
        watch(inbox)
        inbox.start()
    }

    /** Back to the first screen, from the demo: the welcome, which offers it. What the demo's pictures and recordings left on the phone goes with it. */
    fun leaveSample() {
        if (mode !is Mode.Sample) return
        stopLive()
        chats = emptyList()
        inboxChats = emptyList()
        ahead.clear()
        composers.clear()
        faces.forget()
        pictureFiles.forget()
        com.wrenchware.messages.ui.common.DecodedPictures.clear()
        media.forget()
        startPage = StartPage.Welcome
        mode = Mode.NotJoined
    }

    // ---- First run: the welcome, setting a server up, and joining one ----

    /** Whether this phone ever joined a server: one that did (and forgot it) opens on joining again rather than on the welcome. */
    private fun joinedBefore() = firstRun.getBoolean("joined", false)
    private fun markJoined() {
        if (!joinedBefore()) firstRun.edit().putBoolean("joined", true).apply()
    }

    fun showStart(page: StartPage) {
        startPage = page
    }

    /**
     * Takes a join code read by the scanner or opened as a link ([via]: scan or link). One that is a server's goes to the join screen, which follows it; one
     * this app cannot read says why there. A phone that already has a server is told so and keeps it. The code itself is never logged.
     */
    fun takeJoinCode(text: String, via: String): com.wrenchware.messages.protocol.JoinLink.Parsed {
        val parsed = com.wrenchware.messages.protocol.JoinLink.parse(text)
        // Held until the saved server is read, then taken (and logged) once.
        if (mode == Mode.Opening) { pendingCode = text to via; return parsed }
        diary("join code read via=$via outcome=" + when (parsed) {
            is com.wrenchware.messages.protocol.JoinLink.Parsed.Link -> "link tailnet=${parsed.link.tailnetName != null} address=${parsed.link.address != null} user=${parsed.link.tailscaleUser != null}"
            com.wrenchware.messages.protocol.JoinLink.Parsed.TooNew -> "too_new"
            com.wrenchware.messages.protocol.JoinLink.Parsed.Damaged -> "damaged"
            com.wrenchware.messages.protocol.JoinLink.Parsed.NotOurs -> "not_ours"
        })
        when (mode) {
            Mode.Opening -> return parsed
            is Mode.Live, is Mode.Unopened -> {
                // Said once the list is there to show it: a link that started the app comes before the list's screen listens.
                if (parsed !is com.wrenchware.messages.protocol.JoinLink.Parsed.NotOurs) viewModelScope.launch {
                    kotlinx.coroutines.withTimeoutOrNull(10_000) { notices.subscriptionCount.first { it > 0 } } ?: return@launch
                    notices.emit(ALREADY_JOINED)
                }
                return parsed
            }
            is Mode.Sample -> if (parsed !is com.wrenchware.messages.protocol.JoinLink.Parsed.NotOurs) leaveSample()
            Mode.NotJoined -> {}
        }
        when (parsed) {
            is com.wrenchware.messages.protocol.JoinLink.Parsed.Link -> {
                cancelJoin()
                joinFailure = null
                codeProblem = null
                following?.cancel()
                tailnet = TailnetStep.Idle
                codeByAddress = parsed.link.tailnetName == null
                joinCode = parsed.link
            }
            com.wrenchware.messages.protocol.JoinLink.Parsed.TooNew -> { cancelCode(); codeProblem = CODE_TOO_NEW }
            com.wrenchware.messages.protocol.JoinLink.Parsed.Damaged -> { cancelCode(); codeProblem = CODE_DAMAGED }
            // Only a link opened from outside gets here with something else: the scanner keeps looking.
            com.wrenchware.messages.protocol.JoinLink.Parsed.NotOurs -> return parsed
        }
        startPage = StartPage.Join
        return parsed
    }

    /** Stops following the code: back to the usual join screen. */
    fun cancelCode() {
        if (joinCode != null) cancelJoin()
        joinCode = null
        codeProblem = null
        joinFailure = null
    }

    /** Clears what the join screen says about the last code. */
    fun clearCodeProblem() {
        codeProblem = null
    }

    /**
     * Joins the server in the code being followed: through the phone's Tailscale to its machine name, or [byAddress] to its home address. Its certificate is
     * the code's, so nothing is matched or typed; the pairing code is spent on the first try that reaches the server.
     */
    fun joinWithCode(deviceName: String, byAddress: Boolean) {
        val link = joinCode ?: return
        if (joining?.isActive == true) return
        val server = (if (!byAddress) link.tailnetAddress else link.address) ?: return
        joinFailure = null
        joinStep = JoinStep.Asking
        joining = viewModelScope.launch {
            val via = if (server.tailnet) "tailnet" else "address"
            try {
                withContext(Dispatchers.IO) {
                    com.wrenchware.messages.protocol.CodePairing.pair(server, link.pin, link.code, deviceName, appVersion) { joined -> servers.save(server, joined) }
                }
                diary("join code outcome=joined via=$via")
                joinStep = JoinStep.Address
                joinCode = null
                markJoined()
                if (server.tailnet) following?.cancel() else stopTailnet()
                openSaved()
            } catch (e: Exception) {
                joinStep = JoinStep.Address
                if (e is kotlinx.coroutines.CancellationException) throw e
                // Kinds only, as a join's failure is logged: never the code, an address or a name.
                diary("join code outcome=failed via=$via type=" + generateSequence<Throwable>(e) { it.cause }.take(4).joinToString("<-") { it.javaClass.simpleName })
                joinFailure = e
                if (server.tailnet && tailnetReason(e) != null) followTailnet(server.host, signIn = false)
            }
        }
    }

    // ---- Tailscale, for a server on a tailnet ----

    /** Where the phone's own Tailscale stands on the first screen. */
    var tailnet by mutableStateOf<TailnetStep>(TailnetStep.Idle)
        private set
    /** A sign-in page to open in the browser, once: the app opens it and clears it ([linkOpened]). */
    var openLink by mutableStateOf<String?>(null)
        private set
    private var following: Job? = null

    /**
     * Starts the phone's Tailscale and follows it until it is on the tailnet, then looks for the device called [server] there. With [signIn] the sign-in page
     * opens in the browser when Tailscale needs one; without it (Tailscale started by itself, for a phone that signed in before) it waits for the button.
     */
    fun followTailnet(server: String, signIn: Boolean) {
        (tailnet as? TailnetStep.SignIn)?.let { if (signIn && following?.isActive == true) { openLink = it.link; return } }
        following?.cancel()
        tailnet = TailnetStep.Starting
        following = viewModelScope.launch {
            try {
                PhoneTailnet.start()
            } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                android.util.Log.w("MessageLink", "tailnet start failed " + e.javaClass.simpleName)
                tailnet = TailnetStep.Failed
                return@launch
            }
            var opened = false
            var asked = false
            var unsettled = 0
            while (true) {
                val now = PhoneTailnet.state()
                when {
                    now.signedOut && !now.login.isNullOrEmpty() -> {
                        tailnet = TailnetStep.SignIn(now.login)
                        // Held for the sign-in as the inbox's are (TailnetHolds): the key being signed in lives only in the running node.
                        if (signIn && !opened) { PhoneTailnet.holds.followSignIn { }; openLink = now.login; opened = true }
                    }
                    now.unapproved -> tailnet = TailnetStep.Unapproved
                    now.locked -> tailnet = TailnetStep.Locked(now.nodeKey)
                    now.running -> {
                        // Signed in in the Custom Tab: back to the app by itself, which then goes on to find the server.
                        if (opened) returnFromSignIn()
                        tailnet = TailnetStep.Looking(now.user)
                        val found = PhoneTailnet.find(server, PhoneTailnet.FIND_MS)
                        tailnet = if (found != null) TailnetStep.Found(now.user, server, found.online, found.owner) else TailnetStep.NotFound(now.user, server)
                        return@launch
                    }
                    // Signed out with no link: its key expired while it ran, and Tailscale asks for a link only at a start.
                    now.signedOut && !asked && unsettled >= 6 -> { PhoneTailnet.login(); asked = true }
                    // Still starting after a minute: Tailscale's servers cannot be reached from here (no network, or a network that blocks them).
                    ++unsettled >= TAILNET_START_POLLS -> { tailnet = TailnetStep.Failed; return@launch }
                }
                delay(TAILNET_POLL_MS)
            }
        }
    }

    /** Signs this phone out of Tailscale and starts again, for another Tailscale account: the server is on the tailnet of the account its door signed in with. */
    fun useAnotherAccount(server: String) {
        following?.cancel()
        tailnet = TailnetStep.Starting
        viewModelScope.launch {
            PhoneTailnet.signOut()
            followTailnet(server, signIn = true)
        }
    }

    /** The sign-in page was handed to the browser. */
    fun linkOpened() {
        openLink = null
    }

    /** Opens Tailscale's sign-in page again from the inbox, when Tailscale signed this phone out (its key expired). */
    fun signInAgain() {
        viewModelScope.launch {
            var now = runCatching { PhoneTailnet.settle(PhoneTailnet.START_MS) }.getOrNull() ?: return@launch
            if (now.signedOut && now.login.isNullOrEmpty()) {
                PhoneTailnet.login()
                now = PhoneTailnet.settle(PhoneTailnet.START_MS)
            }
            if (now.signedOut && !now.login.isNullOrEmpty()) followSignIn(now.login)
        }
    }

    // Opens [login] in the browser, the node held for it until it is done (TailnetHolds), and the app brought back over the browser then.
    private fun followSignIn(login: String?) {
        PhoneTailnet.holds.followSignIn { viewModelScope.launch { returnFromSignIn() } }
        openLink = login
    }

    /**
     * Tailscale's page in the Custom Tab finished signing in: the app's own screen is brought back over it (the tab sits in this app's task, and the
     * activity's singleTask launch clears what is above it). Android lets an app start its activity only in some cases while another app's window is in
     * front; when it refuses, the person comes back with Back. The diary says which, by whether the app came to the front.
     */
    private fun returnFromSignIn() {
        val inFront = com.wrenchware.messages.AppFront.inFront
        if (!inFront) runCatching {
            val app = getApplication<Application>()
            app.startActivity(android.content.Intent(app, MainActivity::class.java)
                .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK or android.content.Intent.FLAG_ACTIVITY_CLEAR_TOP or android.content.Intent.FLAG_ACTIVITY_SINGLE_TOP))
        }
        viewModelScope.launch {
            delay(1_000)
            diary("tailnet signin outcome=signed_in was_in_front=$inFront in_front=${com.wrenchware.messages.AppFront.inFront}")
        }
    }

    /** Settings' Sign out: this phone leaves the Tailscale network, and so stops reaching a server on it until it signs in again. */
    fun signOutOfTailscale() {
        viewModelScope.launch {
            PhoneTailnet.signOut()
            diary("tailnet signed out from=settings")
            live?.session?.wake()
        }
    }

    /**
     * Settings' Use another account: signed out, then Tailscale's sign-in page for whichever account the person picks. The server is reached only on the
     * network of the account its own Tailscale signed in with.
     */
    fun useAnotherTailscaleAccount() {
        viewModelScope.launch {
            PhoneTailnet.signOut()
            runCatching { PhoneTailnet.start() }.onFailure { return@launch }
            var now = PhoneTailnet.settle(PhoneTailnet.START_MS)
            if (now.signedOut && now.login.isNullOrEmpty()) {
                PhoneTailnet.login()
                now = PhoneTailnet.settle(PhoneTailnet.START_MS)
            }
            diary("tailnet other account link=${!now.login.isNullOrEmpty()}")
            if (now.signedOut && !now.login.isNullOrEmpty()) followSignIn(now.login)
        }
    }

    /** What Settings shows about this phone's Tailscale, read from the node's memory; null while the server is not reached through Tailscale. */
    suspend fun tailscaleNow(): TailscaleNow? {
        if (serverAddress?.tailnet != true) return null
        val state = runCatching { PhoneTailnet.state() }.getOrNull() ?: return null
        return TailscaleNow(state.user, state.name, state.address, PhoneTailnet.path(), state.expires, state.keyExpiryOff, state.running, state.signedOut)
    }

    private fun stopTailnet() {
        following?.cancel()
        tailnet = TailnetStep.Idle
        viewModelScope.launch { PhoneTailnet.stop() }
    }

    // ---- Asking to join, held here rather than in the screen: turning the phone while the server's owner approves must not withdraw the request ----

    var joinStep by mutableStateOf<JoinStep>(JoinStep.Address)
        private set
    /** Why the last request ended without a device; the screen words it. */
    var joinFailure by mutableStateOf<Throwable?>(null)
        private set
    private var joining: Job? = null
    private var finishAnswer: CompletableDeferred<String?>? = null

    /** Asks [server] to join as [deviceName]; the steps show in [joinStep], and the phone shows the server once it has joined. */
    fun askToJoin(server: ServerAddress, deviceName: String) {
        if (joining?.isActive == true) return
        joinFailure = null
        joinStep = JoinStep.Asking
        joining = viewModelScope.launch {
            var kept = false
            try {
                withContext(Dispatchers.IO) {
                    NetworkJoin.join(server, deviceName, appVersion,
                        showCode = { code -> viewModelScope.launch { joinStep = JoinStep.Waiting(code) } },
                        finishCode = { again ->
                            val answer = CompletableDeferred<String?>()
                            withContext(Dispatchers.Main) { finishAnswer = answer; joinStep = JoinStep.Finish(again) }
                            answer.await()
                        },
                        // Kept before the server is told so (NetworkJoin's keep): a phone that could not keep it says nothing, and is removed again.
                        keep = { joined -> servers.save(server, joined); kept = true })
                }
                joinStep = JoinStep.Address
                // Tailscale stays up for a server on the tailnet, whose connection now goes through it; one joined by address has no use for it.
                if (server.tailnet) following?.cancel() else stopTailnet()
                openSaved()
            } catch (e: Exception) {
                // Kept but never acknowledged: the server removes such a device, so its token would only be refused. Forgotten, and asked again.
                if (kept) servers.forget()
                joinStep = JoinStep.Address
                if (e is kotlinx.coroutines.CancellationException) throw e
                // The kinds of failure only (never a message, which can carry an address): what logcat needs to tell a refusal from a TLS problem.
                android.util.Log.w("MessageLink", "join failed " + generateSequence<Throwable>(e) { it.cause }.take(4).joinToString(" <- ") { it.javaClass.simpleName })
                joinFailure = e
                // Tailscale itself stood in the way (signed out, the server gone): back to its steps, which show what to do.
                if (server.tailnet && tailnetReason(e) != null) followTailnet(server.host, signIn = false)
            } finally {
                finishAnswer = null
            }
        }
    }

    /** The finish code the person typed; a mismatch asks again (up to the tries NetworkJoin allows). */
    fun typeFinish(code: String) {
        finishAnswer?.complete(code)
    }

    /** Stops asking: the request is withdrawn. */
    fun cancelJoin() {
        finishAnswer?.complete(null)
        joining?.cancel()
        joinStep = JoinStep.Address
    }

    /** Sets what the first screen shows as the last request's failure; null clears it (the person is typing a new address). */
    fun refuseJoin(reason: Throwable?) {
        joinFailure = reason
    }

    /** Forgets the server; the phone asks to join again. The server keeps it listed until its owner removes it. */
    fun forget() {
        opening?.cancel()
        stopLive()
        stopTailnet()
        cache?.forget()
        cache = null
        com.wrenchware.messages.push.Reminders.forget(getApplication())
        com.wrenchware.messages.push.ServerWatch.forget(getApplication())
        composers.values.forEach { it.dropFiles() }
        faces.forget()
        pictureFiles.forget()
        com.wrenchware.messages.ui.common.DecodedPictures.clear()
        com.wrenchware.messages.push.PhonePushes.forget(getApplication())
        com.wrenchware.messages.push.Notifications.forgetAll(getApplication())
        media.forget()
        servers.forget()
        chats = emptyList()
        startPage = StartPage.Join
        mode = Mode.NotJoined
    }

    private val tailnetNudge = com.wrenchware.messages.tailnet.TailnetNudge { android.os.SystemClock.elapsedRealtime() }

    // Each connection the session tried: two in a row that did not get through the node's door while it says it is running, with the app in front, hand it the
    // phone's networks again (TailnetNudge).
    private suspend fun nudgeTailnet(failure: Throwable?) {
        if (!tailnetNudge.due(failure, com.wrenchware.messages.AppFront.inFront)) return
        // Asked again after reading the node's state, which suspends: the app may have left the front meanwhile.
        if (!PhoneTailnet.state().running || !com.wrenchware.messages.AppFront.inFront) return
        tailnetNudge.nudged()
        PhoneTailnet.nudge()
        diary("tailnet nudged after_failures=${com.wrenchware.messages.tailnet.TailnetNudge.FAILURES}")
    }

    /** Whether the live connection is waiting on a quick answer with nothing heard (LiveInbox.linkStalled); the dot reads it about once a second. */
    fun linkStalled(): Boolean = (mode as? Mode.Live)?.inbox?.linkStalled() == true

    private suspend fun goLive(saved: SavedServer) {
        // Fixed-format lines (kinds and counts, never names or words) to logcat, for reading a problem on a phone.
        val memory = InboxCache(getApplication(), saved)
        val inbox = LiveInbox(viewModelScope, saved, appVersion, memory, { android.util.Log.i("MessageLink", it); com.wrenchware.messages.push.PhoneDiary.write(it) }, pushes,
            contacts = { call -> com.wrenchware.messages.contacts.PhoneContactsSetting.serve(getApplication(), call) },
            readOnPhone = { id, merges -> com.wrenchware.messages.push.Notifications.read(getApplication(), id, merges) },
            opened = { failure ->
                // Each connection opened is a sign of the server for its deadline, as a push is.
                if (failure == null) com.wrenchware.messages.push.ServerWatch.heard(getApplication())
                if (saved.address.tailnet) nudgeTailnet(failure)
            },
            heartbeats = { com.wrenchware.messages.push.ServerWatch.serverSends(getApplication(), it) })
        // A push while this process lives goes to this inbox, which would otherwise write its own list over what the push kept. The gate is taken off the main
        // thread: a push's catch-up holds it across its sealed reads and writes, and the splash waited behind it. Cancelled meanwhile (the open
        // started again), the inbox made here goes, and is not left as the one pushes go to.
        try {
            withContext(Dispatchers.IO) { com.wrenchware.messages.live.Pushed.attach(inbox) }
        } catch (e: kotlinx.coroutines.CancellationException) {
            // Closed first: the cancelled caller's withContext throws as it returns, and nothing after it ran.
            inbox.close()
            com.wrenchware.messages.live.Pushed.detach(inbox)
            throw e
        }
        // Nothing of the screens changes before here, so nothing on the main thread meanwhile meets an inbox closed and not yet replaced.
        stopLive()
        // A follow the join screen started is over: the phone is joined.
        following?.cancel()
        ready = false
        cache = memory
        liveServer = saved
        mode = Mode.Live(inbox, saved.address)
        chats = emptyList()
        inboxChats = emptyList()
        ahead.clear()
        heard.clear()
        heard.addAll(keptHeard())
        this.saved = com.wrenchware.messages.model.SavedList()
        watch(inbox)
        inbox.start()
    }

    // What the screens draw, from [inbox] as it changes (the joined server's or the demo's).
    private fun watch(inbox: LiveInbox) {
        loading = true
        watch = viewModelScope.launch {
            // The whole list in one write: the screens see it change once, and rows the inbox kept the same are the same objects (LiveInbox.publish).
            launch { inbox.chats.collect { list -> applyTimes.time({ list.size }) { inboxChats = list; chats = withAhead(list) } } }
            launch { inbox.saved.collect { this@InboxStore.saved = it } }
            launch { inbox.link.collect { link = it } }
            launch { inbox.loading.collect { loading = it } }
            launch { inbox.ready.collect { ready = it } }
            launch { inbox.canSchedule.collect { canSchedule = it } }
            launch { inbox.canScheduleFiles.collect { canScheduleFiles = it } }
            launch { inbox.canRepeat.collect { canRepeat = it } }
            launch { inbox.pushOn.collect { pushOn = it } }
            launch { inbox.pushUnsupported.collect { pushUnsupported = it } }
            launch { inbox.pushNoApp.collect { pushNoApp = it } }
            launch { inbox.notices.collect { notices.emit(it) } }
            launch { inbox.wordsBack.collect { wordsBack.emit(it) } }
            // What Remind me later is set for now, here or on another device: the phone raises its own reminder at the time. Not the demo's, which keeps
            // nothing on the phone (no cache).
            launch {
                inbox.chats.collectDistinctReminders { wanted ->
                    val kept = cache ?: return@collectDistinctReminders
                    withContext(Dispatchers.IO) { runCatching { com.wrenchware.messages.push.Reminders.sync(getApplication(), kept, wanted) } }
                }
            }
        }
    }

    private fun stopLive() {
        watch?.cancel()
        (mode as? Mode.Sample)?.server?.close()
        live?.let { com.wrenchware.messages.live.Pushed.detach(it) }
        live?.close()
        canSchedule = true
        canScheduleFiles = false
        canRepeat = false
        ready = true
        link = null
        loading = false
    }

    /**
     * The app came to the front or left it. The connection lives only while it is in front (a push brings what arrives otherwise), with a grace
     * ([BACKGROUND_GRACE_MS]) so a quick switch to another app does not drop it; Android itself cuts it seconds after the app leaves, and Tailscale stays
     * the rest of the grace.
     */
    fun setForeground(foreground: Boolean) {
        // Back from the browser's sign-in page, or from anywhere: Android may have held the node's network back while the app was away.
        if (foreground) PhoneTailnet.look()
        if (foreground && mode is Mode.Unopened) reopening.nudge()
        // Before the inbox is asked for: a cold start comes to the front while the saved server still opens, and the screens' grace, once the inbox is
        // there, must find them holding the node.
        if (foreground) PhoneTailnet.holds.screensReturned()
        val inbox = live ?: return
        if (foreground) {
            com.wrenchware.messages.protocol.Opening.front()
            // Whether the connection outlived the time away (the background grace), for reading how long opening took. To
            // logcat at once and to the diary off the main thread: writing the file here would delay the first frame.
            diary(com.wrenchware.messages.protocol.Opening.line("front", "connected=${link is Link.Connected}"))
        }
        leaving?.cancel()
        inbox.setForeground(foreground)
        // Kept now rather than when the grace ends: swiping the app away ends it before then.
        if (!foreground) inbox.keep()
        if (!foreground) { applyTimes.flush(chats.size); visibleTimes.flush(chats.size); searchBlanks.flush(chats.size) }
        // Pushes turned on at the server while this connection was open are offered only when asked (no event says so): asked again on coming back.
        if (foreground) { inbox.session.start(); inbox.session.wake(); inbox.recheckPush() }
        else leaving = viewModelScope.launch {
            val left = android.os.SystemClock.uptimeMillis()
            // Android cuts the network of an app away from the screen within seconds (9 s on the emulator's Android 17), though its process
            // runs on: once the connection goes, trying again before the app is back only spends battery, and a try under way when it comes back would
            // hold up the new one. Tailscale stays for the grace: a return within it finds the node running.
            val lost = launch { inbox.link.first { it !is Link.Connected }; inbox.session.stop() }
            delay(BACKGROUND_GRACE_MS)
            lost.cancel()
            // Late by far: Android froze the app (its cached-app freezer, seen freezing one 10 s after a push woke it) and has
            // just let it run again, most often because it is coming back to the front, and the overdue end of the grace runs
            // before the app hears so. A moment for that to arrive (it cancels this), rather than letting Tailscale and the
            // connection go only to start them again at once.
            val late = android.os.SystemClock.uptimeMillis() - left - BACKGROUND_GRACE_MS
            if (late > THAWED_LATE_MS) delay(THAWED_WAIT_MS)
            android.util.Log.i("MessageLink", "background grace ended late_ms=$late")
            inbox.stop()
            // Tailscale goes with the connection, unless something else holds it (TailnetHolds).
            PhoneTailnet.holds.screensLeft()
        }
    }

    override fun onCleared() {
        live?.let { com.wrenchware.messages.live.Pushed.detach(it) }
        live?.close()
        // The grace's timer ends with this view model: the screens let go of the node here, or it would be held up behind them for good.
        PhoneTailnet.holds.screensGone()
    }

    /** Every voicemail, newest first, with its conversation. */
    fun voicemails(): List<Pair<Chat, Message>> = chats.flatMap { chat ->
        chat.messages.filter { (it.body as? Body.Call)?.kind == CallKind.Voicemail }.map { chat to it }
    }.sortedByDescending { it.second.time }

    // Kept on the phone: held only in memory, every voicemail would show as New again each time the app starts.
    private val voicemailPrefs by lazy { getApplication<Application>().getSharedPreferences("voicemail", android.content.Context.MODE_PRIVATE) }

    private fun keptHeard(): List<String> = voicemailPrefs.getString("heard", null)?.split('\n')?.filter { it.isNotEmpty() }.orEmpty()

    fun markHeard(id: String) {
        if (id in heard) return
        heard.add(id)
        if (mode is Mode.Live) voicemailPrefs.edit().putString("heard", (keptHeard() + id).takeLast(HEARD_KEPT).joinToString("\n")).apply()
    }

    /** A voicemail not played here, in a conversation still unread: one read anywhere, or marked read on Voice, is no longer New. */
    fun isNewVoicemail(chat: Chat, message: Message): Boolean = message.id !in heard && chat.unread > 0

    /** Google Voice's call records and voicemails still unread from before a week ago, which Mark old calls and voicemails read tells Voice about. */
    suspend fun oldCallRecords(): Int = live?.oldCallRecords(java.time.Instant.now().minus(OLD_CALLS))?.size ?: 0

    /** While Mark old calls and voicemails read runs: how many have gone of how many were asked about; null otherwise. */
    var callsMarking by mutableStateOf<Pair<Int, Int>?>(null)
        private set
    private var callsRun: kotlinx.coroutines.Deferred<Pair<Int, Int>>? = null

    /**
     * Tells Voice they are read: how many Voice took, of how many were asked about. One run at a time, here rather than on Settings' screen: Settings
     * left and opened again while one ran could start a second beside it, doubling the pace kept towards Voice.
     */
    fun markOldCallRecordsRead(): kotlinx.coroutines.Deferred<Pair<Int, Int>> {
        callsRun?.takeIf { it.isActive }?.let { return it }
        return viewModelScope.async {
            val inbox = live ?: return@async 0 to 0
            val ids = inbox.oldCallRecords(java.time.Instant.now().minus(OLD_CALLS))
            callsMarking = 0 to ids.size
            try {
                inbox.markCallRecordsRead(ids) { gone -> callsMarking = gone to ids.size }.await() to ids.size
            } finally {
                callsMarking = null
            }
        }.also { callsRun = it }
    }

    override fun chat(id: String): Chat? = chats.firstOrNull { it.id == id }

    /**
     * [chat]: a conversation as its open thread draws it (ThreadCopy.thread), whole once its page is here, without what is newer than its copy while that
     * page comes. [rows]: its rows as the live inbox built them for this very row, off the main thread; null when it built none for it.
     */
    class OpenThread internal constructor(val chat: Chat, internal val rows: List<com.wrenchware.messages.ui.conversation.ThreadRow>?, internal val from: Chat)

    /** [id]'s open thread; the same object while its row is the same, so the screen reading it composes again only when it changed. */
    fun thread(id: String): OpenThread? {
        val row = chat(id) ?: return null
        val built = live?.openRows?.takeIf { it.row === row }?.rows
        drawnThread?.let { if (it.from === row && (it.rows != null || built == null)) return it }
        return OpenThread(com.wrenchware.messages.live.ThreadCopy.thread(row), built, row).also { drawnThread = it }
    }

    // The thread last drawn: the screen asks again on every change to the list.
    private var drawnThread: OpenThread? = null

    /** Conversation matches draw at once; message results are searched off the main thread. */
    fun visible(): List<Chat> = shown.value

    /** Counts for the views panel, worked out when the list changes rather than each time the panel is drawn. */
    // Muted and archived conversations count, spam does not (ShownUnread).
    val unreadCount by derivedStateOf { chats.count { com.wrenchware.messages.live.ShownUnread.countsShown(it.unread, it.markedUnread, it.spam, it.quietCall) } }
    // The conversations Drafts lists, a spam one with a draft left out as there.
    val draftCount by derivedStateOf { chats.count { com.wrenchware.messages.live.InboxViews.lists(it, InboxView.Drafts) } }
    val newVoicemails by derivedStateOf { voicemails().count { (chat, message) -> isNewVoicemail(chat, message) } }

    /** Moves into or out of the archive asked for and not answered yet, by list id: shown as made (archive). Before [filter], which reads it. */
    private val archiving = androidx.compose.runtime.mutableStateMapOf<String, Boolean>()

    // What decides which conversations show; the list is compared by identity, since every change replaces it whole.
    private class Filter(val chats: List<Chat>, val view: InboxView, val service: Service?, val query: String, val stays: String? = null,
        val archiving: Map<String, Boolean> = emptyMap(), val promoted: String? = null) {
        override fun equals(other: Any?) = other is Filter && other.chats === chats && other.view == view && other.service == service && other.query == query &&
            other.stays == stays && other.archiving == archiving && other.promoted == promoted
        override fun hashCode() = (System.identityHashCode(chats) * 31 + view.hashCode()) * 31 + query.hashCode()
    }

    private val filter = derivedStateOf(androidx.compose.runtime.structuralEqualityPolicy()) { Filter(chats, view, service, query.trim(), stayingInView, archiving.toMap(), promotion?.id) }
    private var named by mutableStateOf<Pair<Filter, List<Chat>>?>(null)
    // How long a search over more than 300 rows shows no conversations while they are matched again: from the filter changing,
    // a new list included, to the blank ending however it ends. A diary line every 20, and whatever is gathered when the search is cleared or the app
    // leaves the screen; each run says whether anyone could have seen it (SearchBlank).
    private val searchBlanks = com.wrenchware.messages.live.Timings("search_blank", ::diary, every = 20)
    private val blank = SearchBlank(searchBlanks)

    /**
     * How many of the list's screens are in the composition (InboxScreen): a conversation or Settings over it on a phone takes it out, beside it on a wide
     * screen does not. A count, as two can overlap while one screen gives way to the next. For the diary's search_blank only; the main thread only.
     */
    internal var listsDrawn = 0

    // Whether a blank in the list could be seen now: the list drawn and the app in front (the composition lives on behind other apps).
    private fun listSeen() = listsDrawn > 0 && com.wrenchware.messages.AppFront.inFront
    private val shown = derivedStateOf {
        val now = filter.value
        if (now.query.isNotEmpty() && now.chats.size > 300) {
            val last = named
            when {
                last == null -> emptyList()
                last.first == now -> last.second
                // The last results stay, each row as the list has it now, while the new ones are matched off the main thread:
                // emptied instead, the results would go and come back on every keystroke and every change anywhere in the list.
                else -> { val byId = now.chats.associateBy { it.id }; last.second.mapNotNull { byId[it.id] } }
            }
        }
        else visibleTimes.time({ chats.size }) { visibleOf(now) }
    }

    private data class HistoryQuery(val text: String, val service: Service?, val inbox: LiveInbox?, val connected: Boolean, val retry: Int, val searchServer: Boolean)
    private var historyQuery by mutableStateOf<HistoryQuery?>(null)
    private var history by mutableStateOf(com.wrenchware.messages.live.HistoryResults())
    var searchingHistory by mutableStateOf(false)
        private set
    var loadingMoreHistory by mutableStateOf(false)
        private set
    private var historyRetry by mutableStateOf(0)
    private var moreHistory: Job? = null
    val historyWarning get() = history.warning
    val moreHistoryAvailable get() = history.cursor != null

    private var matched by mutableStateOf<Pair<Filter, List<MessageMatch>>?>(null)
    fun messageMatches(): List<MessageMatch> = matched?.takeIf { it.first == filter.value }?.second.orEmpty()
    val searchingMessages get() = query.isNotBlank() && matched?.first != filter.value

    init {
        viewModelScope.launch {
            androidx.compose.runtime.snapshotFlow {
                HistoryQuery(query.trim(), service, live, link is Link.Connected, historyRetry, view != InboxView.Saved && view != InboxView.Voicemail)
            }.collectLatest { key ->
                moreHistory?.cancel()
                loadingMoreHistory = false
                historyQuery = key
                history = com.wrenchware.messages.live.HistoryResults()
                searchingHistory = false
                if (key.text.isBlank() || !key.searchServer) return@collectLatest
                if (key.text.length > 1000) {
                    history = history.copy(warning = "Use a search of 1,000 characters or fewer.")
                    return@collectLatest
                }
                if (key.inbox == null) return@collectLatest
                if (!key.connected) {
                    history = history.copy(warning = "Showing messages on this phone. Connect to search server history.")
                    return@collectLatest
                }
                searchingHistory = true
                try {
                    delay(350)
                    history = kotlinx.coroutines.withTimeout(30_000) { key.inbox.historySearch.first(key.text, key.service) }
                } catch (_: kotlinx.coroutines.TimeoutCancellationException) {
                    history = history.copy(warning = "Server history search took too long. Try again.")
                } finally { searchingHistory = false }
            }
        }
        viewModelScope.launch {
            androidx.compose.runtime.snapshotFlow {
                filter.value to history.takeIf { historyQuery?.text == query.trim() && historyQuery?.service == service && historyQuery?.inbox === live }
            }.collectLatest { (now, remote) ->
                // A search ended leaves nothing behind for the next one to show while it is matched.
                if (now.query.isBlank()) { matched = null; named = null; blank.end(System.nanoTime(), now.chats.size, listSeen()); searchBlanks.flush(now.chats.size); return@collectLatest }
                if (named?.first != now && now.chats.size > 300) {
                    // A blank cut short by a newer filter goes on into that one's: the screen stayed empty throughout. Only with nothing to show yet: the
                    // last results stand in while these are matched (shown).
                    if (named == null) blank.begin(System.nanoTime(), listSeen())
                    named = now to withContext(Dispatchers.Default) { visibleOf(now) }
                }
                // Ended, if one was showing, however it ended: the new matches named, the query taken back to the one already named, or the list down to
                // 300 rows, which shows its matches at once.
                blank.end(System.nanoTime(), now.chats.size, listSeen())
                val result = withContext(Dispatchers.Default) {
                    com.wrenchware.messages.live.InboxSearch.messages(now.chats, now.query, now.view, now.service, remote?.hits.orEmpty())
                }
                matched = now to result
            }
        }
    }

    fun retryHistorySearch() { historyRetry++ }

    fun openSearchConversation(match: MessageMatch) {
        val id = match.message.chatId ?: match.chat.id
        // At the message found, as the PC opens a search result, rather than at the newest.
        openAt = (listIdOf(id) ?: id) to (match.message.sourceId ?: match.message.id)
        requestOpen(id, via = "search")
        val source = match.source ?: return
        live?.showSearchConversation(source.chat)
    }

    fun loadMoreHistory() {
        val key = historyQuery ?: return
        val inbox = key.inbox ?: return
        if (loadingMoreHistory || searchingHistory || history.cursor == null || key.text != query.trim() || key.service != service) return
        loadingMoreHistory = true
        val previous = history
        moreHistory = viewModelScope.launch {
            try {
                val result = kotlinx.coroutines.withTimeout(30_000) { inbox.historySearch.more(key.text, key.service, previous) }
                if (historyQuery == key) history = result
            } catch (_: kotlinx.coroutines.TimeoutCancellationException) {
                if (historyQuery == key) history = previous.copy(warning = "Loading more results took too long. Try again.")
            } finally { loadingMoreHistory = false }
        }
    }

    private fun visibleOf(filter: Filter): List<Chat> {
        val q = filter.query
        val matcher = com.wrenchware.messages.live.SearchText.Matcher(q)
        val view = filter.view
        val service = filter.service
        // A move into or out of the archive still being asked shows as made (archive).
        val chats = if (filter.archiving.isEmpty()) filter.chats else filter.chats.map { chat -> filter.archiving[chat.id]?.let { chat.copy(archived = it) } ?: chat }
        val shown = chats.filter { chat ->
            com.wrenchware.messages.live.InboxViews.lists(chat, view, filter.promoted, filter.stays, searching = q.isNotEmpty()) &&
                (service == null || service in chat.services) && (q.isEmpty() || matcher.names(chat))
        }
        return com.wrenchware.messages.live.InboxOrder.of(shown, filter.promoted)
    }

    /** The conversation is on screen: the server's history for it is read, and it is marked read. */
    fun opened(id: String) {
        val listId = listIdOf(id) ?: id
        // Only a row the view is showing is held, as on the PC: one opened from a notification must not add a read conversation, or one with no
        // draft, to the view.
        stayingInView = listId.takeIf { (view == InboxView.Unread || view == InboxView.Drafts) && (it == stayingInView || visible().any { chat -> chat.id == it }) }
        if (promotion.let { it != null && it.id != listId }) promotion = null
        live?.open(id)
        // Its notifications go: the conversation is on the screen now.
        com.wrenchware.messages.push.Notifications.read(getApplication(), id,
            // The list's own members, read on this thread: the live inbox's rows are its own dispatcher's.
            com.wrenchware.messages.push.Merges(mapOf(id to chat(id)?.members?.mapNotNull { it.chatId }.orEmpty())))
    }

    /** Try again on a conversation whose page didn't come: asked once more, once per tap. */
    fun retryPage(id: String) { live?.retryPage(id) }

    fun closed(id: String) {
        live?.close(id)
    }

    /** The person touched the open conversation's messages or composer: one another app opened is read from now on (LiveInbox.touched). */
    fun touched(id: String) {
        live?.touched(id)
    }

    fun loadOlder(id: String) {
        live?.loadOlder(id)
    }

    /** The next older page, returning once it has been read or not. */
    suspend fun loadOlderAndWait(id: String) {
        live?.loadOlder(id)?.join()
    }

    fun markRead(id: String, explicit: Boolean = false) {
        live?.markRead(id, explicit)
    }

    fun setArchived(id: String, archived: Boolean) {
        viewModelScope.launch { archive(id, archived) }
    }

    /**
     * Archives or brings back [id]; false, with words said why, when its service did not take it. The list shows the move at
     * once ([archiving]) while the service is asked, and puts the row back only if it says no: otherwise the row would stay a
     * band of the archive mark for the round trip and a whole redraw of the list, and Undo would bring it back only after them.
     */
    suspend fun archive(id: String, archived: Boolean): Boolean {
        val inbox = live ?: return false
        archiving[id] = archived
        settlePromotion()
        try {
            return inbox.archive(id, archived)
        } finally {
            if (archiving[id] == archived) archiving.remove(id)
        }
    }

    // ---- The person's own settings: on the server's shared rows, so the PC shows them too ----

    /** Words for the person about a change that did not go as asked (the PC's own: "Changed on another device."). */
    val notices = kotlinx.coroutines.flow.MutableSharedFlow<String>(extraBufferCapacity = 8)
    /** Words of a Send later the server would not keep, back in their conversation's draft: its list id and the whole draft (LiveInbox.wordsBack). */
    val wordsBack = kotlinx.coroutines.flow.MutableSharedFlow<com.wrenchware.messages.live.WordsBack>(extraBufferCapacity = 4)

    fun setPinned(id: String, pinned: Boolean) {
        live?.setPinned(id, pinned)
    }

    fun setMuted(id: String, muted: Boolean, until: java.time.Instant? = null) {
        live?.setMuted(id, muted, until)
    }

    fun setMarkedUnread(id: String, unread: Boolean) {
        live?.setMarkedUnread(id, unread)
    }

    /** Keeps the photo at [uri] as [chat]'s on every device, cut down as the PC cuts one; null shows the service's picture again. */
    fun setPhoto(chat: Chat, uri: android.net.Uri?) {
        val inbox = live ?: return
        val id = chat.photoId ?: return
        viewModelScope.launch {
            val bytes = if (uri == null) null else withContext(Dispatchers.IO) { runCatching { photoOf(uri) }.getOrNull() }
            if (uri != null && bytes == null) { notices.emit(com.wrenchware.messages.live.AvatarRows.FAILED); return@launch }
            inbox.setPhoto(id, bytes)
        }
    }

    /** Gives [chat] the name [name] on every device; blank or null gives it back the service's name. A merge's is the merge's own, never blank. */
    fun setName(chat: Chat, name: String?) {
        if (chat.merged) live?.renameMerge(chat.id, name ?: return)
        else live?.setName(chat.nameId ?: return, name)
    }

    // As the PC's LocalAvatarStore: the whole picture, upright, its longer side at most 256 px, as PNG.
    private fun photoOf(uri: android.net.Uri): ByteArray? {
        val side = com.wrenchware.messages.live.AvatarRows.SIDE
        val source = android.graphics.ImageDecoder.createSource(getApplication<Application>().contentResolver, uri)
        val bitmap = android.graphics.ImageDecoder.decodeBitmap(source) { decoder, info, _ ->
            decoder.allocator = android.graphics.ImageDecoder.ALLOCATOR_SOFTWARE
            val scale = minOf(1f, side.toFloat() / maxOf(info.size.width, info.size.height))
            if (scale < 1f) decoder.setTargetSize(maxOf(1, (info.size.width * scale).toInt()), maxOf(1, (info.size.height * scale).toInt()))
        }
        return try {
            java.io.ByteArrayOutputStream().also { if (!bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it)) return null }.toByteArray()
        } finally { bitmap.recycle() }
    }

    /** Whether Delete… is offered: not a merged conversation, and not Instagram, which deletes nothing from here (the PC's OffersDelete). */
    fun canDelete(chat: Chat) = !chat.merged && chat.members.singleOrNull()?.service.let { it != Service.Instagram && it != Service.Hermes }

    /** One person's Google Messages conversation: Google blocks a number, and its action reports it at the same time (the PC's OffersBlock). */
    fun canBlock(chat: Chat) = !chat.spam && !chat.merged && !chat.group && chat.members.singleOrNull()?.service == Service.GoogleMessages

    /** Deletes [id] from its service, once; false, with words said why, when it was refused or its outcome is unknown. */
    suspend fun deleteChat(id: String): Boolean = live?.deleteChat(id) ?: false

    /** Moves [id] out of spam (or into it) on its service; false, with words said why, when it did not take it. */
    suspend fun setSpam(id: String, spam: Boolean): Boolean = live?.setSpam(id, spam) ?: false

    /** The same two, from a sheet that closes as it asks: run on the store's own scope, so closing it cuts nothing short. */
    fun deleteSoon(id: String) { viewModelScope.launch { deleteChat(id) } }
    fun setSpamSoon(id: String, spam: Boolean) { viewModelScope.launch { setSpam(id, spam) } }

    fun snooze(id: String, until: java.time.Instant?) {
        live?.snooze(id, until)
    }

    /** The labels there are, in the order they were made. */
    fun labels(): List<LabelChoice> = live?.labels()?.map { LabelChoice(it.id, it.name, labelColourOf(it.color)) }.orEmpty()

    /** The ids of the labels [id] wears. */
    fun labelsOn(id: String): Set<String> = live?.labelsOn(id)?.toSet().orEmpty()

    /** How many conversations wear a label, for the question before it is deleted. */
    fun labelUses(labelId: String): Int = live?.labelUses(labelId) ?: 0

    fun setLabel(id: String, labelId: String, on: Boolean) {
        live?.setLabel(id, labelId, on)
    }

    fun createLabel(name: String, colour: LabelColour, applyTo: String?) {
        live?.createLabel(name, colour.name.lowercase(), applyTo)
    }

    fun renameLabel(labelId: String, name: String) {
        live?.renameLabel(labelId, name.trim())
    }

    fun recolourLabel(labelId: String, colour: LabelColour) {
        live?.recolourLabel(labelId, colour.name.lowercase())
    }

    /** Deletes a label: it comes off every conversation, here and on the PC. */
    fun deleteLabel(labelId: String) {
        live?.deleteLabel(labelId)
    }

    // ---- Settings ----

    /** Whether [service] is read privately, for every device. */
    fun readsPrivately(service: Service): Boolean = live?.readsPrivately(service) ?: false

    fun setPrivateReading(service: Service, private: Boolean) {
        live?.setPrivateReading(service, private)
    }

    private val looks = application.getSharedPreferences("looks", android.content.Context.MODE_PRIVATE)

    /** Whether conversations' pictures carry their service's badge (the PC's Show service badges, Ctrl+Shift+I): this phone's alone. */
    var serviceBadges by mutableStateOf(looks.getBoolean("badges", true))
        private set

    /** Save contacts from your PC (protocol 29): the Google account a PC's Add to contacts is saved into on this phone, or null while it is off. */
    var contactsAccount by mutableStateOf(com.wrenchware.messages.contacts.PhoneContactsSetting.read(application)?.account)
        private set

    /** Turns Save contacts from your PC on into [account], or off with null, and tells the server at once when connected (and otherwise at the next connection). */
    fun saveContactsFromPc(account: String?) {
        com.wrenchware.messages.contacts.PhoneContactsSetting.write(getApplication(), account)
        contactsAccount = account
        com.wrenchware.messages.push.PhoneDiary.write("contacts setting on=${account != null}")
        live?.contactsChanged()
    }

    fun showServiceBadges(show: Boolean) {
        serviceBadges = show
        looks.edit().putBoolean("badges", show).apply()
    }

    /** Receipts in words ("Delivered"), or Google's circles when off (the PC's Delivery status as text, words by default): this phone's alone. */
    var receiptsAsText by mutableStateOf(looks.getBoolean("receiptWords", true))
        private set

    fun showReceiptsAsText(words: Boolean) {
        receiptsAsText = words
        looks.edit().putBoolean("receiptWords", words).apply()
    }

    /** Light, dark or the phone's own choice: this phone's alone. */
    var theme by mutableStateOf(runCatching { Theme.valueOf(looks.getString("theme", null) ?: "") }.getOrDefault(Theme.System))
        private set

    fun chooseTheme(next: Theme) {
        theme = next
        looks.edit().putString("theme", next.name).apply()
        // Android keeps it for the app too, so its splash (held while the kept list is read) opens in the same light or dark as the screens after it.
        runCatching {
            getApplication<Application>().getSystemService(android.app.UiModeManager::class.java).setApplicationNightMode(when (next) {
                Theme.System -> android.app.UiModeManager.MODE_NIGHT_AUTO
                Theme.Light -> android.app.UiModeManager.MODE_NIGHT_NO
                Theme.Dark -> android.app.UiModeManager.MODE_NIGHT_YES
            })
        }
    }

    enum class Theme { System, Light, Dark }

    /** How much the photos, clips, recordings and files read from the server take on this phone. */
    // Both walk the cache folders, which hold thousands of files: off the main thread, where Settings asked them.
    suspend fun storedMedia(): Long = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { media.size() + pictureFiles.size() }

    suspend fun clearStoredMedia() = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
        media.forget()
        pictureFiles.forget()
    }

    /** Where the joined server is reached, as the person typed it or found it on the tailnet; null in the demo. */
    val serverAddress get() = (mode as? Mode.Live)?.server

    /** What another app shared, waiting for a conversation to be chosen: its words, its files read, and words for any that could not be. */
    class Shared(val text: String, val files: List<com.wrenchware.messages.model.OutgoingFile>, val problem: String?)

    /** A share waiting for its conversation (MessageLinkApp asks which); null when there is none. */
    var sharing by mutableStateOf<Shared?>(null)
        private set
    private val handed = HashMap<String, Shared>()

    /** Counts shares handed to a conversation, so one already open takes a second into its composer. */
    var handings by mutableStateOf(0)
        private set

    /**
     * Reads what another app shared, at once, while the activity may still read it; then asks for the conversation, or, when one of this app's
     * conversations was picked in Android's share sheet ([to]), opens that one with the share in its composer. One the list no longer has asks after all.
     */
    fun receiveShare(text: String, uris: List<android.net.Uri>, to: String? = null) {
        if (text.isBlank() && uris.isEmpty()) return
        viewModelScope.launch {
            val (files, problem) = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                com.wrenchware.messages.ui.conversation.readPicked(getApplication(), uris)
            }
            val shared = Shared(text, files, problem)
            // A share is most often a cold start, with the list not read yet: its conversation is waited for a while rather than
            // asked again in the sheet. Only while the list can still bring it: a shortcut to a conversation since deleted or left
            // would otherwise hold the sheet back ten seconds with nothing shown.
            fun opening() = mode is Mode.Opening || mode is Mode.Unopened || mode is Mode.Live && (loading || chats.isEmpty())
            val listed = to?.let { asked ->
                listIdOf(asked) ?: if (!opening()) null else kotlinx.coroutines.withTimeoutOrNull(SHARE_WAIT_MS) {
                    androidx.compose.runtime.snapshotFlow { listIdOf(asked) ?: if (opening()) null else "" }.first { it != null }
                }?.ifEmpty { null }
            }
            // A Hermes thread is never a share target, whatever names it.
            val id = listed?.takeIf { chat(it)?.hermes != true && !com.wrenchware.messages.live.isHermes(it) }
            if (id == null) sharing = shared else {
                handed[id] = shared
                handings++
                requestOpen(id, via = "share")
            }
        }
    }

    /** The share goes to [chatId]'s composer, where it waits for Send. */
    fun shareTo(chatId: String) {
        if (chat(chatId)?.hermes == true) return
        sharing?.let { handed[chatId] = it; handings++ }
        sharing = null
    }

    fun dropShare() {
        sharing = null
    }

    /** What was shared to [chatId], once. */
    fun takeShared(chatId: String): Shared? = handed.remove(chatId)

    /** A number another app asked to text (the dialer's Message, an sms: link), with any words it filled in; null when there is none. */
    class Texting(val number: String, val body: String)

    var texting by mutableStateOf<Texting?>(null)
        private set

    fun receiveTexting(number: String, body: String) {
        if (number.isNotBlank()) texting = Texting(number, body)
    }

    fun textingDone() { texting = null }

    /**
     * The Google Messages conversation with [to]'s number, the one already here or a new one (the server looks for it before starting one), with its
     * words waiting in the composer as a share's do. Null when it could not be opened: no Google Messages account, or the server said no.
     */
    suspend fun openTexting(to: Texting): String? {
        val google = directories().firstOrNull { it.service == Service.GoogleMessages && it.contacts?.canStart == true } ?: return null
        val started = startChat(ContactPerson(accountId = google.accountId, id = to.number, name = to.number, phone = to.number))
        val opened = (started as? LiveInbox.Started.Opened)?.id ?: return null
        // A conversation already in a merge opens as the merge, as the list shows it.
        val id = listIdOf(opened) ?: opened
        if (to.body.isNotBlank()) handed[id] = Shared(to.body, emptyList(), null)
        // Any app or web page can ask for this: the conversation opens, but is not marked read until the person touches or types in it.
        live?.holdRead(id)
        return id
    }

    /** The composer changed: typing for the person on the other side, as the PC sends it (LiveInbox.composing). */
    override fun composing(chatId: String, via: Member, text: String) {
        live?.touched(chatId)
        live?.composing(chatId, via, text)
    }

    /** The app emptied the composer (a send, an edit begun): no typing note still waiting goes (LiveInbox.composerCleared). */
    override fun composerCleared(chatId: String) {
        live?.composerCleared(chatId)
    }

    /** The service a merged conversation sends through, as chosen in Send using: kept for every device until something newer arrives elsewhere. */
    fun chooseRoute(mergeId: String, chatId: String?) {
        if (chatId == null) return
        live?.chooseRoute(mergeId, chatId)
    }

    /** "Always send with" [chatId] in merge [mergeId]; null takes the pin off. */
    fun pinRoute(mergeId: String, chatId: String?) {
        live?.pinRoute(mergeId, chatId)
    }

    // The "Always use" reminders confirmed on this phone (RouteConfirmation): kept here only, as one-way tags, never synced.
    private val routeReminders by lazy { getApplication<Application>().getSharedPreferences("route-reminders", android.content.Context.MODE_PRIVATE) }

    private fun keptRouteReminders(): List<String> = routeReminders.getString("seen", null)?.split('\n')?.filter { it.isNotEmpty() }.orEmpty()

    fun routeReminderSeen(key: String): Boolean = key in keptRouteReminders()

    fun markRouteReminderSeen(key: String) {
        val kept = keptRouteReminders()
        if (key in kept) return
        // A pin is a deliberate act; a few hundred cover years of them, and the oldest asking once more costs one tap.
        routeReminders.edit().putString("seen", (kept + key).takeLast(300).joinToString("\n")).apply()
    }

    /** Whether [id] can be merged with another conversation (one person, not spam, not merged already). */
    fun canMerge(id: String): Boolean = chat(id)?.canMerge == true

    fun merge(ids: List<String>, title: String) {
        live?.merge(ids, title)
    }

    fun addToMerge(mergeId: String, ids: List<String>) {
        live?.addToMerge(mergeId, ids)
    }

    fun removeFromMerge(mergeId: String, memberId: String) {
        live?.removeFromMerge(mergeId, memberId)
    }

    fun unmerge(mergeId: String) {
        live?.unmerge(mergeId)
    }

    override fun keepDraft(id: String) {
        live?.keepDraft(id)
    }

    override fun composerLeft(id: String) {
        live?.composerLeft(id)
    }

    /** The words being written in [id] and the message they answer, kept as the conversation's draft on every device. */
    override fun setDraft(id: String, text: String, reply: com.wrenchware.messages.model.DraftReply?, route: com.wrenchware.messages.live.ComposerRoute?) {
        live?.setDraft(id, text, reply, route)
    }

    override fun composerRoute(id: String, route: com.wrenchware.messages.live.ComposerRoute) {
        live?.composerRoute(id, route)
    }

    // ---- Star: the PC's Saved Messages, on the server's shared rows ----

    /** A message to show when its conversation opens (from Saved Messages): the list's id and the message's. */
    var openAt by mutableStateOf<Pair<String, String>?>(null)

    fun isSaved(listId: String, message: Message) = saved.has(listId, message)

    /** Stars or unstars [message] of the conversation the list shows as [listId]. */
    fun setSaved(listId: String, message: Message, on: Boolean) {
        live?.setSaved(listId, message.id, on)
    }

    /** Unstars a saved message from Saved Messages. */
    fun unsave(item: com.wrenchware.messages.model.SavedItem) {
        live?.unsave(item.key)
    }

    /** The conversations whose Google Voice history a merge holds already, which no other merge may take (as on the PC). */
    suspend fun mergedVoiceHistories(): Set<String> = live?.mergedVoiceHistories() ?: emptySet()

    suspend fun mergeOptions(id: String): com.wrenchware.messages.live.MergeChoices =
        live?.mergeOptions(id) ?: com.wrenchware.messages.live.MergeChoices(emptyList(), emptyList())

    /** Adds or takes away the person's own [emoji]; with [removeOnly] (the Reactions sheet) it is only ever taken away (LiveInbox.react). */
    fun react(chatId: String, messageId: String, emoji: String, removeOnly: Boolean = false) {
        live?.react(chatId, messageId, emoji, removeOnly)
    }

    // ---- Faces: the last one kept on the phone shows at once; the server's is read only when its source changed ----

    private val faces = com.wrenchware.messages.live.FaceCache(application)

    /** The face kept on the phone for [face]'s person, whatever source it came from; null for none. */
    suspend fun keptFace(face: com.wrenchware.messages.model.Face): ByteArray? = withContext(Dispatchers.IO) { faces.read(face.keepAs)?.second }

    /** The server's face when it differs from the one kept (read and kept now); null when the kept one is current or none can be read. */
    // Off the main thread throughout: an avatar asks from its composition, and a read's answer is JSON and Base64 to unpack.
    suspend fun freshFace(face: com.wrenchware.messages.model.Face): ByteArray? = withContext(Dispatchers.IO) {
        val kept = faces.read(face.keepAs)
        val inbox = live ?: return@withContext null
        // Each source in turn, as the PC tries them: one that cannot be read gives way to the next, and the one kept is the one that answered.
        var candidate: com.wrenchware.messages.model.Face? = face
        var tried = 0
        while (candidate != null) {
            if (kept?.first == candidate.source) return@withContext null
            tried++
            val bytes = inbox.picture(candidate.picture, inline = true)?.takeIf { isPicture(it) }
            if (bytes != null) { if (tried > 1) android.util.Log.i("MessageLink", "face answered by source=$tried"); faces.write(face.keepAs, candidate.source, bytes); return@withContext bytes }
            candidate = candidate.next
        }
        android.util.Log.i("MessageLink", "face unread sources=$tried")
        null
    }

    /** A picture the server holds; null when it cannot be read now. */
    // The phone's own bytes first, then the copy kept on the phone, then the server, which is kept for next time. Off the main thread throughout (the
    // viewer and the avatars ask from their compositions): a read's answer is JSON and Base64 to unpack, and the cached copy is a file.
    suspend fun picture(picture: Picture, inline: Boolean): ByteArray? = withContext(Dispatchers.IO) {
        val inbox = live ?: return@withContext null
        inbox.ownPicture(picture)?.let { return@withContext it }
        // A scheduled message's file (protocol 37) is read from the server each time and kept in memory only: it is not sent yet, and no copy of it is written here.
        if (isScheduled(picture))
            return@withContext if (picture.isVideo) null else networkReads.withPermit { inbox.picture(picture, inline) }
        if (picture.isVideo) return@withContext videoPosters.read(picture,
            thumbnail = { networkReads.withPermit { inbox.picture(picture, inline) } },
            original = { mediaFile(picture, save = true) })
        val key = picture.key + if (inline) "#inline" else ""
        // A preview Google holds while the phone has the whole photo is never kept: asked again, the server fetches the whole one (the PC never serves a
        // preview from its disk either, GoogleMediaBackend).
        val keep = picture.attachment.availability == null
        if (keep) pictureFiles.read(key)?.let { return@withContext it }
        // Only reads of the server take a turn, four at a time as the PC's; what the phone holds is never kept waiting behind them.
        networkReads.withPermit { inbox.picture(picture, inline) }
            ?.also { bytes -> if (keep && isPicture(bytes)) pictureFiles.write(key, bytes) }
    }

    private val networkReads = kotlinx.coroutines.sync.Semaphore(4)

    // Bytes that are no picture (an error page, a cut-off read) are not kept, or they would be drawn as nothing for good.
    private fun isPicture(bytes: ByteArray) =
        android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds = true }.also { android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size, it) }.outWidth > 0

    private val pictureFiles = com.wrenchware.messages.live.PictureFiles(application)

    private val media = com.wrenchware.messages.live.MediaFiles(application)
    private val videoPosters = com.wrenchware.messages.live.VideoPosters(media, pictureFiles)

    /** A message's file as the service hands it over (a recording, a clip, a photograph's original): what the screens play and save. */
    suspend fun originalOf(picture: Picture): java.io.File? = mediaFile(picture, save = true)

    /**
     * A recording to play and draw its waveform from: the copy kept on the phone, or a scheduled message's read into memory each time, as its pictures
     * are: it is not sent yet, and no copy of it is written here.
     */
    suspend fun recordingOf(picture: Picture): com.wrenchware.messages.model.Recording? =
        if (isScheduled(picture)) withContext(Dispatchers.IO) { live?.let { inbox -> networkReads.withPermit { inbox.picture(picture, inline = false) } } }
            ?.let { com.wrenchware.messages.model.Recording.InMemory(it) }
        else mediaFile(picture, save = true)?.let { com.wrenchware.messages.model.Recording.OnPhone(it) }

    private fun isScheduled(picture: Picture) = picture.attachment.id?.startsWith(com.wrenchware.messages.protocol.ScheduledFiles.PREFIX) == true

    /**
     * A message's file on this phone, read from the server the first time: with [save] as the service hands it over (a clip, a recording, a photograph's
     * original), otherwise the picture as drawn. Null when it cannot be read now.
     */
    // Off the main thread throughout (the viewer's Save, Share and Play ask from it): the file's name is a hash, and keeping the folder under its limit lists
    // and sorts every file in it.
    suspend fun mediaFile(picture: Picture, save: Boolean = true): java.io.File? = withContext(Dispatchers.IO) {
        val inbox = live ?: return@withContext null
        val file = media.fileOf(picture, save)
        // One download a file at a time: a voice note and the viewer asking at once would otherwise write the same partial file over each other.
        val gate = synchronized(downloads) { downloads.getOrPut(file.path) { kotlinx.coroutines.sync.Mutex() } }
        gate.withLock {
            if (file.length() > 0) { file.setLastModified(System.currentTimeMillis()); return@withLock file }
            // Each file has a folder of its own, so it can carry the sender's name (MediaFiles).
            file.parentFile?.mkdirs()
            if (!inbox.download(picture, file, save)) return@withLock null
            media.trim()
            file
        }
    }

    private val downloads = HashMap<String, kotlinx.coroutines.sync.Mutex>()

    /** Changes the words of a message of this account's, once (LiveInbox.editMessage). */
    suspend fun editMessage(chatId: String, messageId: String, original: String?, text: String): LiveInbox.Edited =
        live?.editMessage(chatId, messageId, original, text) ?: LiveInbox.Edited.Refused

    /** Deletes a message for this account or for everyone; false when the service did not take it (it says why). */
    suspend fun deleteMessage(chatId: String, messageId: String, forEveryone: Boolean): Boolean =
        live?.deleteMessage(chatId, messageId, forEveryone) ?: false

    /**
     * Deletes [ids] one after another here rather than on the screen, as [saveEdit] does: leaving the conversation would cancel the one in flight (put back on
     * this phone though it may have gone on the server) and never send the rest. Each refusal says itself; with [counted], how many did not go is said at the end.
     */
    fun deleteMessages(chatId: String, ids: List<String>, forEveryone: Boolean, counted: Boolean = true) {
        // The inbox asked, held for the whole batch: the server forgotten or joined again meanwhile, the rest go nowhere (another server's inbox would be
        // asked about this one's messages).
        val inbox = live ?: return
        viewModelScope.launch {
            val tally = deleteInTurn(ids, still = { live === inbox }) { id -> inbox.deleteMessage(chatId, id, forEveryone) }
            if (tally.notTried > 0) diary("delete batch stopped tried=${ids.size - tally.notTried} not_tried=${tally.notTried}")
            // Gone with its server, nothing is said: the screen it was asked from has gone too.
            if (!counted || tally.failed == 0 || tally.notTried > 0) return@launch
            val n = ids.size
            notices.emit(when {
                n == 1 -> "The message wasn't deleted."
                tally.failed == n -> "None of the $n messages were deleted."
                else -> "${tally.failed} of $n messages weren't deleted."
            })
        }
    }

    /**
     * What a message offers, from the server (messages.actionOptions): only what it names is offered, since unknown is unavailable. Null when the server
     * cannot be asked now.
     */
    suspend fun actionOptions(chatId: String, message: Message): MessageActionOptions? = live?.actionOptions(chatId, message.id)

    /** One account New chat can look in: its service, whether people can be found and messaged there, and whether it makes groups. */
    class Directory(val accountId: String, val service: Service, val contacts: ContactOptions?, val groups: GroupOptions?, val accountName: String? = null) { val title: String get() = accountName?.let { "${service.title} - $it" } ?: service.title }

    /** The server's accounts as New chat offers them, in the order Message Link lists services. The demo's find nobody: it has only its own conversations. */
    suspend fun directories(): List<Directory> {
        val inbox = live ?: return emptyList()
        val namedAccounts = inbox.accounts().associateBy { it.id }
        return kotlinx.coroutines.coroutineScope {
            inbox.directoryAccounts().mapNotNull { id ->
                // Hermes has no one to find: its profiles are its threads, never started from New chat.
                val service = com.wrenchware.messages.live.serviceOf(id)?.takeIf { it != Service.Hermes } ?: return@mapNotNull null
                async { Directory(id, service, inbox.contactOptions(id), inbox.groupOptions(id), namedAccounts[id]?.displayName) }
            }.map { it.await() }
        }.sortedBy { it.service.ordinal }
    }

    suspend fun findPeople(accountId: String, query: String): List<ContactPerson> = live?.findContacts(accountId, query) ?: emptyList()

    suspend fun frequentPeople(accountId: String): List<ContactPerson> = live?.frequent(accountId) ?: emptyList()

    suspend fun startChat(contact: ContactPerson): LiveInbox.Started = live?.startDirect(contact) ?: LiveInbox.Started.Failed(NO_SERVER)

    suspend fun startChatWithMessage(contact: ContactPerson, text: String): LiveInbox.Started =
        live?.startWithMessage(contact, text) ?: LiveInbox.Started.Failed(NO_SERVER)

    suspend fun createGroup(accountId: String, people: List<ContactPerson>, title: String): LiveInbox.Started =
        live?.createGroup(accountId, people, title) ?: LiveInbox.Started.Failed(NO_SERVER)

    /** The longest first message the server takes; 0 when it has not said. */
    val firstMessageLimit get() = live?.firstMessageLimit ?: 0

    /** Keeps [text] and [files] to send at [due] through [via]. Against a server, the server keeps it and sends it with this phone off. */
    override fun schedule(chatId: String, text: String, due: LocalDateTime, via: Member, replyTo: String?, files: List<com.wrenchware.messages.model.OutgoingFile>) {
        live?.schedule(chatId, text, due.atZone(java.time.ZoneId.systemDefault()).toInstant(), via, replyTo, files)
    }

    fun sendNow(chatId: String, messageId: String) {
        live?.sendScheduledNow(messageId)
    }

    /** Starts a Hermes thread over on a fresh session; the scrollback stays. Only against a server. */
    fun newHermesConversation(chatId: String) {
        live?.newHermesConversation(chatId)
    }

    /**
     * Answers a command Hermes holds, the message [messageId] in Hermes thread [chatId]: approve runs it once, otherwise it is denied. The request's state
     * after it, or null when nothing was settled (a notice says why). Only against a server; the demo has no Hermes.
     */
    suspend fun answerHermesApproval(chatId: String, messageId: String, approve: Boolean): String? = live?.answerHermesApproval(chatId, messageId, approve)

    /** Asks the server to send [text] to Hermes thread [chatId] on [days] at [minute] after midnight, its time; true when it was made. */
    suspend fun createRepeat(chatId: String, text: String, days: Int, minute: Int): Boolean = live?.createRepeat(chatId, text, days, minute) ?: false

    /** Stops the repeat [id]; true when the server took it off. */
    suspend fun cancelRepeat(id: String): Boolean = live?.cancelRepeat(id) ?: false

    fun cancelScheduled(chatId: String, messageId: String) {
        live?.cancelScheduled(messageId)
    }

    /** Takes a kept message back for the composer: no longer scheduled, its words, the message it answered and its files returned. Null when it could not be taken back. */
    suspend fun editScheduled(chatId: String, messageId: String): com.wrenchware.messages.live.TakenBack? = live?.editScheduled(messageId, chatId)

    /**
     * Tells Android the person wrote in this conversation (its shortcut is the list row's id, or for a merge the member's): the
     * share sheet's row of people is Android's ranking of whom the person writes to, and conversations this app never reports
     * stay below every other app's. An id with no shortcut is ignored, and the demo's made-up people are never reported.
     */
    private fun messaged(chatId: String, via: Member) {
        if (mode !is Mode.Live) return
        val context = getApplication<Application>()
        // Calls into Android's shortcut service, off the main thread: on it, they would come between Send and its message appearing.
        viewModelScope.launch(Dispatchers.IO) {
            for (id in setOfNotNull(chatId, via.chatId)) runCatching { androidx.core.content.pm.ShortcutManagerCompat.reportShortcutUsed(context, id) }
        }
    }

    /**
     * Sends drawn the moment Send is pressed (LiveInbox.Sending), by the conversation the list shows them in, until the inbox's own copy holds them under
     * the same ids; then that copy draws them and nothing on the screen changes. Kept at most [AHEAD_KEPT_MS], should the copy never come.
     */
    private var inboxChats: List<Chat> = emptyList()
    private val ahead = com.wrenchware.messages.live.DrawAhead(AHEAD_KEPT_MS)

    private fun drawAhead(listId: String, sending: com.wrenchware.messages.live.LiveInbox.Sending): List<String> {
        // The pictures above the field, already decoded, are the new tiles' first frame: the collage shows its photos at once rather than empty tiles
        // that fill a moment later, decoded again from the same bytes.
        for ((key, file) in sending.files) com.wrenchware.messages.ui.common.ChipPictures.of(file)?.let { com.wrenchware.messages.ui.common.DecodedPictures.seed(key, it) }
        if (sending.ahead.isNotEmpty()) {
            ahead.add(listId, sending.ahead, android.os.SystemClock.uptimeMillis())
            chats = withAhead(inboxChats)
            val inbox = live
            viewModelScope.launch {
                delay(AHEAD_KEPT_MS)
                if (live === inbox) chats = withAhead(inboxChats)
            }
        }
        return sending.ids
    }

    private fun withAhead(list: List<Chat>) = ahead.over(list, android.os.SystemClock.uptimeMillis())

    /** Sends files through [via], [caption] with them. Returns the new rows' ids. */
    override fun sendFiles(chatId: String, files: List<com.wrenchware.messages.model.OutgoingFile>, caption: String, via: Member): List<String> {
        messaged(chatId, via)
        val inbox = live ?: return emptyList()
        return drawAhead(chatId, inbox.sendFiles(chatId, files, caption, via))
    }

    /** Asks ahead what sending [files] through [via] will need to know (captions, an album), so Send shows its rows without waiting. */
    override fun prepareFiles(chatId: String, via: Member, files: List<com.wrenchware.messages.model.OutgoingFile>) { live?.prepareFiles(chatId, via, files) }

    /** Why [via] takes no [file], in the service's words; null when it does (the demo's server takes anything up to 16 MB). */
    override suspend fun fileRefusal(chatId: String, via: Member, file: com.wrenchware.messages.model.OutgoingFile): String? = live?.fileRefusal(chatId, via, file)
    override suspend fun fileRefusal(chatId: String, via: Member, file: com.wrenchware.messages.protocol.AttachmentMeta): String? = live?.fileRefusal(chatId, via, file)

    // Each conversation's composer (ComposerSession): held here, its files, Send later time and edit outlive the phone turning (which rebuilds the screen) and Back.
    private val composers = HashMap<String, com.wrenchware.messages.ui.conversation.ComposerSession>()
    fun composerOf(chatId: String) = composers.getOrPut(chatId) {
        com.wrenchware.messages.ui.conversation.ComposerSession(chatId, this, afterFrame = { mainThread.post(it) })
    }
    private val mainThread = android.os.Handler(android.os.Looper.getMainLooper())

    /** Saves an edit here rather than on the screen, so a turn of the phone neither cancels it nor loses what came of it. Refused, the words stay to be fixed. One that may have gone ends it, and is not asked again. */
    override fun saveEdit(chatId: String, edit: com.wrenchware.messages.model.MessageEdit, words: String) {
        val state = composerOf(chatId).edit
        if (state.value?.messageId != edit.messageId || state.value?.saving == true) return
        state.value = state.value?.copy(saving = true)
        viewModelScope.launch {
            val outcome = try { editMessage(chatId, edit.messageId, edit.original, words) } catch (e: Exception) { if (e is kotlinx.coroutines.CancellationException) throw e; LiveInbox.Edited.Unknown }
            state.value?.takeIf { it.messageId == edit.messageId }?.let { now ->
                state.value = if (outcome == LiveInbox.Edited.Refused) now.copy(saving = false) else now.copy(saving = false, finished = true)
            }
        }
    }

    /** Takes a send still showing May not have sent, or a Not sent one (its Remove), off this phone at the person's word. */
    fun dismissSend(localId: String) { live?.dismissSend(localId) }

    /** Retry on a Not sent row: the same message again from there, once per tap. */
    fun retrySend(localId: String) { live?.retrySend(localId) }

    /** Edit on a refused text's row: its words back in the conversation's draft. */
    fun editNotSent(localId: String) { live?.editNotSent(localId) }

    /** The Dismiss of the banner over the message box: the server's records it showed go, for every device. */
    fun dismissSendNotes(operationIds: List<String>) { live?.dismissSendNotes(operationIds) }

    /** Sends through [via]; returns the id the new message's row is shown under (empty with no inbox). */
    override fun send(chatId: String, text: String, via: Member, replyTo: String?): String {
        messaged(chatId, via)
        val inbox = live ?: return ""
        return drawAhead(chatId, inbox.send(chatId, text, via, replyTo)).single()
    }

    private companion object {
        /** The longest a send drawn ahead waits for the inbox's own copy of it (which comes within a frame or two) before it is let go. */
        const val AHEAD_KEPT_MS = 5_000L
        /** How long a share to a conversation (Android's direct share) waits for the list to have it, on a cold start, before the share sheet asks instead. */
        const val SHARE_WAIT_MS = 10_000L
        /**
         * How long Tailscale stays after the app leaves the screen (the connection itself goes when Android cuts the app's
         * network, within seconds). Three minutes covers a quick round trip to another app (a link, a photo) and saves
         * Tailscale's 1-2 s start on the way back; pushes bring the message itself, so a longer wait buys little.
         */
        const val BACKGROUND_GRACE_MS = 180_000L
        /** The grace's end this late came after Android let a frozen app run again. */
        const val THAWED_LATE_MS = 2_000L
        /** How long such a late end waits for the app to come to the front before letting the connection go. */
        const val THAWED_WAIT_MS = 1_000L
        /** How often the first screen looks at Tailscale while it starts or waits for the sign-in; it reads only the node's own memory. */
        const val TAILNET_POLL_MS = 500L
        /** Voicemails remembered as played. */
        const val HEARD_KEPT = 500
        /** What counts as an old call record: one from the last week is left as Voice has it, since it may still need a call back. */
        val OLD_CALLS: java.time.Duration = java.time.Duration.ofDays(7)
        /** With no inbox at all (nothing joined, and not the demo); nothing offers it then. */
        const val NO_SERVER = "New people are found on your Message Link Server."
        /** A minute of polls without Tailscale saying where it stands. */
        const val TAILNET_START_POLLS = 120
        const val ALREADY_JOINED = "This phone already has a Message Link Server. To join another, forget this one in Settings first."
        const val CODE_TOO_NEW = "Update Message Link to join this server."
        const val CODE_DAMAGED = "That code can't be read. Show it again on your server, then scan it again."
    }
}

/** Where the phone's own Tailscale stands on the first screen. [user] is the Tailscale login it is signed in as, shown and never logged. */
sealed interface TailnetStep {
    /** Not started: the screen offers Sign in to Tailscale. */
    data object Idle : TailnetStep
    data object Starting : TailnetStep
    /** Tailscale needs this phone signed in at [link], in the browser. */
    data class SignIn(val link: String) : TailnetStep
    /** The tailnet wants each new device approved in its admin console. */
    data object Unapproved : TailnetStep
    /** The tailnet uses Tailnet Lock: a signing device signs [nodeKey]. */
    data class Locked(val nodeKey: String?) : TailnetStep
    data class Looking(val user: String?) : TailnetStep
    /** The device called [server] is on the tailnet; [owner] is the Tailscale login it belongs to (null for a tagged one), shown and never logged. */
    data class Found(val user: String?, val server: String, val online: Boolean, val owner: String? = null) : TailnetStep
    data class NotFound(val user: String?, val server: String) : TailnetStep
    /** Tailscale would not start on this phone. */
    data object Failed : TailnetStep
}

/** The first screens, while no server is joined: the welcome, the places a server runs, joining one, and the camera that reads its code. */
enum class StartPage { Welcome, SetUp, Join, Scan }

/**
 * This phone's Tailscale as Settings shows it: the account, its machine name and address, how it reaches the server ([path], tailnet.go's words), and when
 * its key expires ([expires] null with [expiryOff] when it never does).
 */
data class TailscaleNow(
    val user: String?, val name: String?, val address: String?, val path: String, val expires: java.time.Instant?, val expiryOff: Boolean,
    val running: Boolean, val signedOut: Boolean,
)

/** Where a request to join stands, for the first screen. */
sealed interface JoinStep {
    data object Address : JoinStep
    data object Asking : JoinStep
    /** Waiting for the server's owner, who checks that their screen shows [code]. */
    data class Waiting(val code: String) : JoinStep
    /** Approved: the finish code is typed; [wrong] after one that did not match. */
    data class Finish(val wrong: Boolean) : JoinStep
}

/** A label to offer: its [id] on the server, name and colour. */
data class LabelChoice(val id: String, val name: String, val colour: LabelColour)

/** The PC's label colour keys (LabelColors), as the list draws them; an unknown one reads as red. */
fun labelColourOf(key: String): LabelColour = LabelColour.entries.firstOrNull { it.name.equals(key, ignoreCase = true) } ?: LabelColour.Red

/**
 * The diary's line for a conversation asked for (a tapped notification, a search result, a share) once the list had it and it
 * opened: how long it waited, whether the list had rows when it was asked for, whether it slid in (openSlides) and from where.
 */
internal fun openRequestLine(waitedMs: Long, listed: Boolean, animated: Boolean, via: String) =
    "open request waited_ms=$waitedMs listed=${if (listed) "yes" else "no"} animated=${if (animated) "yes" else "no"} via=$via"

/**
 * One search blank at a time for [times] (InboxStore's search_blank): begun when a search over more than 300 rows has nothing to
 * show until its matches come, and ended however it ends, a new filter cutting it short going on into the same blank. Each run is added as `shown` when
 * the list could be seen at its start or its end, `hidden` otherwise: blanks behind an open conversation or another app are no one's to see, and are
 * still counted so the line says how many there were. The main thread only.
 */
internal class SearchBlank(private val times: com.wrenchware.messages.live.Timings) {
    private var since = 0L
    private var going = false
    private var seen = false

    /** A blank shows from [nanos] (System.nanoTime), or one already showing goes on; [seen] whether the list could be seen now. */
    fun begin(nanos: Long, seen: Boolean) {
        if (!going) { going = true; since = nanos; this.seen = false }
        this.seen = this.seen || seen
    }

    /** The blank showing, if any, ended at [nanos] over [rows] conversations, [seen] whether the list could be seen now. */
    fun end(nanos: Long, rows: Int, seen: Boolean) {
        if (!going) return
        going = false
        times.add(nanos - since, rows, if (this.seen || seen) "shown" else "hidden")
    }
}

// What Remind me later holds across the list, handed on only as it changes: the list redraws far more often.
private suspend fun kotlinx.coroutines.flow.Flow<List<Chat>>.collectDistinctReminders(act: suspend (List<com.wrenchware.messages.live.KeptReminder>) -> Unit) {
    var last: List<com.wrenchware.messages.live.KeptReminder>? = null
    collect { list ->
        val wanted = list.mapNotNull { chat -> chat.snoozedUntil?.let { com.wrenchware.messages.live.KeptReminder(chat.id, chat.title, it) } }
        if (wanted != last) { last = wanted; act(wanted) }
    }
}
