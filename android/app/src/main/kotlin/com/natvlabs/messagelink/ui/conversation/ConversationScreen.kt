package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.content.ClipData
import android.content.ClipboardManager
import android.net.Uri
import android.os.Build
import android.os.SystemClock
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.runtime.Immutable
import androidx.compose.ui.input.pointer.PointerEventPass
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.withTimeoutOrNull
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.BlurEffect
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.TileMode
import androidx.compose.ui.layout.LayoutCoordinates
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.layout.boundsInWindow
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.runtime.mutableStateMapOf
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animate
import androidx.compose.animation.expandVertically
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.AnimationVector1D
import androidx.compose.animation.core.spring
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.background
import androidx.compose.foundation.shape.CornerSize
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.ExtendedFloatingActionButton
import androidx.compose.material3.Icon
import androidx.compose.material3.animateFloatingActionButton
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.referentialEqualityPolicy
import androidx.compose.material3.LoadingIndicator
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.runtime.Stable
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.hapticfeedback.HapticFeedback
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.snapshots.Snapshot
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.flow.first
import androidx.compose.foundation.text.input.TextFieldState
import androidx.compose.foundation.text.input.setTextAndPlaceCursorAtEnd
import com.natvlabs.messagelink.ui.common.DecodedPictures
import com.natvlabs.messagelink.ui.common.LocalPictures
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.layout
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.contacts.SharedContact
import com.natvlabs.messagelink.ui.ChatActionsSheet
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Scheduled
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.MessageActionOptions
import com.natvlabs.messagelink.ui.common.ChatAvatar
import com.natvlabs.messagelink.ui.common.PersonAvatar
import com.natvlabs.messagelink.ui.common.ServiceGlyph
import com.natvlabs.messagelink.ui.common.Tip
import com.natvlabs.messagelink.ui.common.clockTime
import com.natvlabs.messagelink.ui.common.dayName
import com.natvlabs.messagelink.ui.common.scheduledWords
import com.natvlabs.messagelink.ui.common.statusWord
import com.natvlabs.messagelink.ui.theme.BubbleColours
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.LocalDark
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.sync.withLock
import java.time.Duration
import java.time.LocalDateTime
import kotlin.math.roundToInt

/** A spring that settles without overshoot, for anything in the thread that moves or opens. */
private fun <T> glide() = spring<T>(dampingRatio = Spring.DampingRatioNoBouncy, stiffness = Spring.StiffnessMediumLow)

// Immutable, so a row built again from equal messages (every publish makes new copies of every message) counts as unchanged and its composable skips.
@Immutable
internal sealed interface ThreadRow {
    val key: String
    /** Rows of one type reuse each other's compositions as they scroll in. */
    val contentType: String
    /**
     * A day's first message, or one after a gap, carries "Today · 5:40 PM" above it. Keyed by that message's id, which stays
     * as the server's copy of a send takes its place, not by its time, which moves a second or two then: keyed by time, the
     * line would go and grow back in.
     */
    data class When(val time: LocalDateTime, val newDay: Boolean, val first: String) : ThreadRow {
        override val key = "when-$first"; override val contentType get() = "when"
    }
    /** In a merged conversation, the service the messages from here on came by, where it changes from the message before: Google's "Texting with" note. */
    data class ServiceChange(val service: Service, val before: String) : ThreadRow { override val key = "service-$before"; override val contentType get() = "service" }
    /** A service's words about the conversation ("RCS chat with …"): centred, as the PC and Google's own apps draw them. */
    data class Note(val words: String, override val key: String, val action: Pair<String, String>? = null) : ThreadRow { override val contentType get() = "note" }
    /** A message, or photos sent together, with where it sits in its run, its heading (a group's sender), its sender's picture and the receipt it carries. */
    sealed interface Said : ThreadRow {
        val messages: List<Message>
        val corners: Corners
        val heading: String?
        val avatar: Boolean
        val status: Status?
    }
    /** [quoted]: the message it answers, where that is loaded. */
    data class Item(
        val message: Message, override val corners: Corners, override val heading: String?,
        override val avatar: Boolean, override val status: Status?, val quoted: Message? = null,
        /** The row's key: the message's id, or the stand-in's it took over from ([keyedFrom]). */
        val rowKey: String = message.id,
    ) : Said {
        override val key = rowKey
        override val messages get() = listOf(message)
        override val contentType get() = if (message.body is Body.Photo) "photo" else "text"
    }
    /** Photos sent together (PhotoGroups.kt), drawn as one block. Keyed by the first, as its row was before the others came, so it keeps its place. */
    data class Photos(
        override val messages: List<Message>, override val corners: Corners, override val heading: String?,
        override val avatar: Boolean, override val status: Status?, val rowKey: String = messages.first().id,
    ) : Said { override val key = rowKey; override val contentType get() = "photos" }
    /** A command Hermes holds for approval (protocol 32), drawn as a card with Approve and Deny while Hermes waits (Approvals.kt). */
    data class Approval(val message: Message, val rowKey: String = message.id) : ThreadRow { override val key = rowKey; override val contentType get() = "approval" }
    data class Scheduled(val message: Message) : ThreadRow { override val key = "scheduled-${message.id}"; override val contentType get() = "scheduled" }
    data object Typing : ThreadRow { override val key = "typing"; override val contentType get() = "typing" }
    /** The page didn't come while connected (Chat.loadFailed): words saying so at the bottom, with Try again. */
    data object LoadFailed : ThreadRow { override val key = "load-failed"; override val contentType get() = "load_failed" }
}

private fun joins(a: Message, b: Message) = a.outgoing == b.outgoing && a.sender?.id == b.sender?.id &&
    a.time.toLocalDate() == b.time.toLocalDate() && Duration.between(a.time, b.time).toMinutes() < 5 &&
    a.body !is Body.Call && b.body !is Body.Call && !a.line && !b.line && a.approval == null && b.approval == null && b.replyTo == null && a.service == b.service

/**
 * Notes the stand-in the thread ends with ([standIn]), and when it has gone, gives its row to the message that took its place: the newest, on the same side,
 * within [STAND_IN_WINDOW_SECONDS] of it ([carried], the message's id to the stand-in's). Anything else that replaces it (an older copy's newest, a message
 * from the other side) is a message of its own.
 */
internal fun carryStandIn(messages: List<Message>, standIn: Array<Message?>, carried: MutableMap<String, String>) {
    val newest = messages.lastOrNull { it.scheduledFor == null && !(it.sourceId ?: it.id).startsWith("local:") } ?: return
    if (com.natvlabs.messagelink.live.StandIns.isStandIn(newest.sourceId ?: newest.id)) { standIn[0] = newest; return }
    val was = standIn[0] ?: return
    if (messages.any { it.id == was.id }) return
    standIn[0] = null
    if (newest.id in carried || newest.outgoing != was.outgoing) return
    if (kotlin.math.abs(Duration.between(was.time, newest.time).seconds) <= STAND_IN_WINDOW_SECONDS) carried[newest.id] = was.id
}

// How far a message's own time may lie from the service's line that stood for it: Google's and Messenger's carry the conversation's last activity.
internal const val STAND_IN_WINDOW_SECONDS = 10L

/**
 * The thread's rows in reading order: when-lines and the messages in runs, photos sent together as one row, each keyed by
 * its message's own id, without the typing bubble. Built on the live inbox's thread for the open conversation (LiveInbox's
 * open rows), where a thread of 1000 messages took 4.7 ms of the main thread's frame on the emulator. The screen adds what
 * is its own: the typing bubble, and the keys of a stand-in's row ([keyedFrom]).
 *
 * No "New messages" line, as Google Messages draws none: placed from an unread count, which Google and Voice give only as
 * a flag, it would stand over the wrong messages.
 */
internal fun buildRows(chat: Chat): List<ThreadRow> {
    val messages = chat.messages.filter { it.scheduledFor == null }
    val rows = mutableListOf<ThreadRow>()
    // The messages answered, found once here rather than by each row as it draws.
    val answered = chat.messages.mapNotNullTo(HashSet()) { it.replyTo }
    val byId = chat.messages.filter { it.id in answered }.associateBy { it.id }
    val said = photoRuns(messages)
    // Whether what was said at i runs on into the next, as one run of bubbles.
    fun joinsNext(i: Int): Boolean {
        val end = said[i].last()
        val after = said.getOrNull(i + 1)?.first() ?: return false
        return joins(end, after) && Duration.between(end.time, after.time).toMinutes() < 30
    }
    // One receipt, in words, on the newest message sent (the PC's too): it goes once an answer has come after it, if it had arrived,
    // and stays while it says only Sent or Sending. A tap on a bubble shows its own (MessageRow's tapped). A system note or a deleted message carries none.
    val lastSent = said.indexOfLast { run -> run.last().let { it.outgoing && !it.note } }
    val replied = lastSent >= 0 && said.drop(lastSent + 1).any { run -> run.any { !it.outgoing && !it.note } }
    fun carries(i: Int): Boolean = i == lastSent && !(replied && said[i].last().status.arrived())
    said.forEachIndexed { i, run ->
        // A group meets its neighbours with its first photo above and its last below.
        val m = run.first()
        val end = run.last()
        val before = said.getOrNull(i - 1)?.last()
        val newDay = before == null || before.time.toLocalDate() != m.time.toLocalDate()
        val gap = before != null && Duration.between(before.time, m.time).toMinutes() >= 30
        // Not over the list's newest message alone, drawn before the conversation's own have come: it would stand at the
        // bottom and go as they come.
        if ((newDay || gap) && (before != null || chat.loaded)) rows += ThreadRow.When(m.time, newDay, m.id)
        // Where a merged conversation's messages change service, one line says which carries them from here; the first loaded message has none.
        if (chat.merged && before != null && before.service != m.service) rows += ThreadRow.ServiceChange(m.service, m.id)
        if (m.line) {
            rows += ThreadRow.Note((m.body as Body.Text).text, m.id, m.lineAction)
            return@forEachIndexed
        }
        if (m.approval != null) {
            rows += ThreadRow.Approval(m, m.id)
            return@forEachIndexed
        }
        val joinAbove = before != null && !newDay && !gap && joins(before, m)
        val joinBelow = joinsNext(i)
        val heading = when {
            m.outgoing || joinAbove -> null
            chat.group -> m.sender?.name
            else -> null
        }
        val corners = Corners(m.outgoing, joinAbove, joinBelow)
        val avatar = chat.group && !m.outgoing && !joinBelow
        // The receipt says what its message's status says (the PC's ReceiptRules, live/Mapping.kt); words that ask for attention (not sent, uncertain)
        // stay on whichever message they belong to. Photos sent together carry their newest photo's, below the block.
        val status = when {
            end.status?.asksAttention() == true -> end.status
            carries(i) -> end.status
            else -> null
        }
        rows += if (run.size == 1) ThreadRow.Item(m, corners, heading, avatar, status, m.replyTo?.let { byId[it] }, m.id)
        else ThreadRow.Photos(run, corners, heading, avatar, status, m.id)
    }
    chat.messages.filter { it.scheduledFor != null }.forEach { rows += ThreadRow.Scheduled(it) }
    return rows
}

/**
 * [rows] with each row a message took over from a stand-in keyed as the stand-in's was ([carried], the message's id to the stand-in's: carryStandIn), so it
 * changes in place; [rows] itself when there is none.
 */
internal fun keyedFrom(rows: List<ThreadRow>, carried: Map<String, String>): List<ThreadRow> {
    if (carried.isEmpty()) return rows
    return rows.map { row ->
        when (row) {
            is ThreadRow.When -> carried[row.first]?.let { row.copy(first = it) } ?: row
            is ThreadRow.Note -> carried[row.key]?.let { row.copy(key = it) } ?: row
            is ThreadRow.Approval -> carried[row.message.id]?.let { row.copy(rowKey = it) } ?: row
            is ThreadRow.Item -> carried[row.message.id]?.let { row.copy(rowKey = it) } ?: row
            is ThreadRow.Photos -> carried[row.messages.first().id]?.let { row.copy(rowKey = it) } ?: row
            else -> row
        }
    }
}

/**
 * A conversation as Google Messages lays one out, on the app's grid: bubbles end 16 dp from either edge, so the
 * composer's + and Send line up with them, and the header's back and More icons sit on the same margins.
 */
@Composable
fun ConversationScreen(store: InboxStore, chatId: String, showBack: Boolean, onBack: () -> Unit) {
    // Only this conversation, by identity: read whole, every change to the list (another conversation's message, its
    // typing) would compose this screen again. The inbox hands back the very row when nothing in it changed, and the
    // store the very thread drawn from it.
    val drawn by remember(chatId) { derivedStateOf(referentialEqualityPolicy()) { store.thread(chatId) } }
    val open = drawn ?: return
    val chat = open.chat
    val motion = MaterialTheme.motionScheme
    DisposableEffect(chatId) {
        store.opened(chatId)
        // Counted by the composer itself (it outlives the screen), as a screen made again can show it before this one goes.
        val composer = store.composerOf(chatId)
        composer.opened()
        // Leaving shares the draft once the frame is done (ComposerSession.left), rather than when typing would have paused.
        onDispose { composer.left(); store.closed(chatId) }
    }
    // The conversation's own settings: the same sheet as a long press in the list.
    var actions by remember { mutableStateOf(false) }
    // A Hermes thread's repeats sheet: null closed, empty its list, words a new repeat with them.
    var repeating by remember(chatId) { mutableStateOf<String?>(null) }

    // Words about a change made from here that did not go as asked; beside the list (two panes) the list shows them.
    val snackbars = remember { SnackbarHostState() }
    // The composer's words with its cursor (an emoji goes in at it), kept across a turn of the phone.
    val field = rememberSaveable(chatId, saver = TextFieldState.Saver) { TextFieldState(chat.draft ?: "") }
    // Its words are read where they are used (a send, a share), never here: read here, every keystroke would compose the whole screen again.
    // Editing a message of this account's, as the PC does, the box is the edit and never the draft, so nothing here is shared, noted as typing or sent. The
    // edit is held by the store and the box by the saved state, so a turn of the phone keeps the two together, and [editMarkSaved] tells them apart after
    // Android ended the app. The box alone surviving would be an edit's words ready to go out as a new message.
    var editMarkSaved by rememberSaveable(chatId) { mutableStateOf<String?>(null) }
    // The conversation's composer (ComposerSession), held by the store; this screen's visit begins with the reply and route saved with the draft.
    val composer = remember(chatId) {
        store.composerOf(chatId).also { session ->
            session.visit(chat, object : ComposerBox {
                override val text get() = field.text.toString()
                override fun put(text: String) = field.setTextAndPlaceCursorAtEnd(text)
                override var editMark: String?
                    get() = editMarkSaved
                    set(value) { editMarkSaved = value }
            })
        }
    }
    composer.drawn(chat)
    fun putText(next: String) = composer.putText(next)
    var reply by composer.reply
    val via = composer.via
    LaunchedEffect(chatId) { store.wordsBack.collect(composer::wordsBack) }
    val automatic = composer.automatic(chat)
    val writing by remember(chatId) { derivedStateOf { field.text.isNotEmpty() } }
    // Files picked for the next send. Read whole on picking (the picker's permission lasts only while this screen holds it), off the main thread.
    var attached by composer.attached
    LaunchedEffect(automatic?.chatId, automatic?.service, writing, attached.isEmpty()) { composer.follow(automatic, writing) }
    LaunchedEffect(attached, via?.chatId) { composer.prepareFiles() }
    var schedule by composer.schedule
    LaunchedEffect(attached.isEmpty()) { composer.filesChanged()?.let { snackbars.showSnackbar(it) } }
    val scope = rememberCoroutineScope()
    val editing by composer.edit
    val savingEdit = editing?.saving == true
    fun endEdit() = composer.endEdit()
    fun beginEdit(message: Message, words: String) = composer.beginEdit(message, words)
    LaunchedEffect(chatId) { composer.settleEdit(chat) }
    LaunchedEffect(editing?.finished) { if (editing?.finished == true) endEdit() }
    BackHandler(enabled = editing != null && !savingEdit) { endEdit() }
    // Send's change-of-service card (RouteConfirmation), while Send waits on it. What it asked about changing under it (the route, a reply chosen, an edit
    // begun, nothing left to send) closes it, and the next Send asks afresh.
    var routeAsk by remember(chatId) { mutableStateOf<RouteAsk?>(null) }
    val nothingToSend by remember(chatId) { derivedStateOf { field.text.isBlank() } }
    LaunchedEffect(via?.chatId, reply, editing != null, nothingToSend && attached.isEmpty()) {
        if (routeAsk?.route?.chatId != via?.chatId || reply != null || editing != null || nothingToSend && attached.isEmpty()) routeAsk = null
    }
    fun saveEdit() { composer.saveEdit()?.let { words -> scope.launch { snackbars.showSnackbar(words) } } }
    LaunchedEffect(field) { snapshotFlow { field.text.toString() to reply }.drop(1).collect { (now, answering) -> composer.changed(now, answering) } }
    // What another app shared to this conversation waits in the composer for Send.
    LaunchedEffect(chatId, store.sharing, store.handings) {
        val shared = store.takeShared(chatId) ?: return@LaunchedEffect
        composer.share(shared.text, shared.files, shared.problem)?.let { snackbars.showSnackbar(it) }
    }
    val context = LocalContext.current
    val pickScope = rememberCoroutineScope()
    fun refusesFiles(): Boolean {
        val why = composer.noFiles() ?: return false
        pickScope.launch { snackbars.showSnackbar(why) }
        return true
    }
    // [holder]: what grants the right to read the files (the keyboard's grant lives as long as it does), held until they have been read.
    // Cancelling the old check as the route changes also keeps a slow refusal from the previous route out.
    LaunchedEffect(attached, via?.chatId, via?.service, via?.route) { composer.checkFiles()?.let { snackbars.showSnackbar(it) } }
    // The largest clip the camera records here, or null for no Video: asked as the route settles, so Video is there as the camera opens, and asked
    // again each time it opens, as what the service takes can change meanwhile (Hermes's reports turned off).
    var clipLimit by remember(chatId) { mutableStateOf<Long?>(null) }
    var cameraOpens by remember(chatId) { mutableIntStateOf(0) }
    LaunchedEffect(via?.chatId, via?.service, via?.route) { clipLimit = null }
    LaunchedEffect(via?.chatId, via?.service, via?.route, cameraOpens) { clipLimit = composer.clipLimit() }
    // [then]: once they have been read (a camera's file is removed).
    // From the keyboard, [keyboard] is the types its clip named: what it handed over is logged, and a moving WebP made a GIF (KeyboardContent).
    fun addFiles(
        uris: List<Uri>, holder: Any? = null, then: (() -> Unit)? = null,
        keyboard: List<String>? = (holder as? androidx.compose.foundation.content.TransferableContent)?.clipMetadata?.clipDescription?.let { clip ->
            (0 until clip.mimeTypeCount).map { clip.getMimeType(it) }
        },
    ) {
        // What was picked can be picked again; a camera's shot ([then] set) can't, so it is attached all the same and Send
        // refuses it until the reply is cancelled. Removed here, it would be gone for good.
        if (uris.isNotEmpty() && refusesFiles() && then == null) return
        if (uris.isNotEmpty()) pickScope.launch {
            val (read, unreadable) = withContext(Dispatchers.IO) { readPicked(context, uris, keyboard).also { then?.invoke() } }
            java.lang.ref.Reference.reachabilityFence(holder)
            // Into the chips, whatever the service: checkFiles asks the server of each and takes off, with its reason, any it refuses (Hermes too).
            // A camera's shot is kept by the field instead, whatever the service says, as its cache copy is gone.
            if (then != null) composer.attachKept(read) else attached = attached + read
            unreadable?.let { pickScope.launch { snackbars.showSnackbar(it) } }
        }
    }
    // Debug builds: pictures handed in by adb as the keyboard would hand them (KeyboardHook), into the open conversation.
    if (context.applicationInfo.flags and android.content.pm.ApplicationInfo.FLAG_DEBUGGABLE != 0) LaunchedEffect(chatId) { KeyboardHook.received.collect { (uris, types) -> addFiles(uris, keyboard = types) } }
    val add: (List<Uri>) -> Unit = { uris -> addFiles(uris) }
    val photos = rememberLauncherForActivityResult(ActivityResultContracts.PickMultipleVisualMedia(MAX_PICKED), add)
    val files = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments(), add)
    // + → Contact: the phone's own contact picker, whose pick joins the chips as a contact card (SharedContact). Android 17's hands over the fields asked
    // for ([session]). Before it, the classic picker grants the contact's name only, so the contacts permission is asked for then, for the contact picked.
    var contactWaiting by rememberSaveable(chatId) { mutableStateOf<String?>(null) }
    fun addContact(uri: Uri, session: Boolean, needsPermission: (Uri) -> Unit) {
        if (refusesFiles()) return
        pickScope.launch {
            val read = withContext(Dispatchers.IO) {
                if (session) SharedContact.readSession(context.contentResolver, uri) else SharedContact.readPicked(context.contentResolver, uri)
            }
            when (read) {
                is SharedContact.Read.Card -> attached = attached + read.file
                SharedContact.Read.NeedsPermission -> needsPermission(uri)
                SharedContact.Read.Unreadable -> snackbars.showSnackbar(SharedContact.UNREADABLE)
            }
        }
    }
    val contactsAllowed = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        val uri = contactWaiting?.let(Uri::parse) ?: return@rememberLauncherForActivityResult
        contactWaiting = null
        if (allowed) addContact(uri, session = false) { pickScope.launch { snackbars.showSnackbar(SharedContact.UNREADABLE) } }
        else pickScope.launch { snackbars.showSnackbar(SharedContact.NEEDS_PERMISSION) }
    }
    val classicContact = rememberLauncherForActivityResult(ActivityResultContracts.PickContact()) { uri ->
        if (uri != null) addContact(uri, session = false) { picked -> contactWaiting = picked.toString(); contactsAllowed.launch(android.Manifest.permission.READ_CONTACTS) }
    }
    val pickedContact = rememberLauncherForActivityResult(SharedContact.PickOne()) { picked ->
        if (picked != null) addContact(picked, session = true) { pickScope.launch { snackbars.showSnackbar(SharedContact.UNREADABLE) } }
    }
    // The camera and photos screen's taps (CameraScreen): each photo read as it is tapped, one at a time so the chips keep the order of the picker's numbers, and
    // dropped again when it is unpicked there, even while it is still being read.
    val gallery = remember(chatId) { GalleryPicks() }
    val galleryReads = remember(chatId) { kotlinx.coroutines.sync.Mutex() }
    LaunchedEffect(gallery) { snapshotFlow { attached }.collect { gallery.keepOnly(it) } }
    fun pickFromGallery(uris: List<Uri>) {
        if (refusesFiles()) { gallery.clearChecks(uris); return }
        uris.forEach { gallery.reading[it] = Unit }
        pickScope.launch {
            for (uri in uris) galleryReads.withLock {
                if (uri !in gallery.reading) return@withLock
                val began = android.os.SystemClock.uptimeMillis()
                val (read, unreadable) = withContext(Dispatchers.IO) { readPicked(context, listOf(uri)) }
                val file = read.firstOrNull()
                // How long a tapped photo took to reach the composer: reading it, and nothing else.
                android.util.Log.i("MessageLink", "picked shown ms=${android.os.SystemClock.uptimeMillis() - began} bytes=${file?.bytes?.size ?: 0}")
                // Unpicked in the picker while it was read: it never joins.
                if (gallery.reading.remove(uri) == null) return@withLock
                if (file != null) {
                    gallery.read[uri] = file; attached = attached + file
                    // Refused, the check above takes it out of the chips and keepOnly takes its check out of the picker.
                } else { gallery.clearChecks(listOf(uri)); unreadable?.let { words -> pickScope.launch { snackbars.showSnackbar(words) } } }
            }
        }
    }
    fun unpickFromGallery(uris: List<Uri>) {
        uris.forEach { uri -> gallery.reading.remove(uri); gallery.read.remove(uri)?.let { file -> attached = attached.filterNot { it === file } } }
    }
    // The conversation's details, from a tap on its name.
    var details by remember(chatId) { mutableStateOf(false) }
    // The photo or clip open full screen (MediaViewer), by its message.
    var viewing by rememberSaveable(chatId) { mutableStateOf<String?>(null) }
    // The one it has on show as it is swiped through, whose place in the thread stays empty.
    var viewed by remember(chatId) { mutableStateOf<String?>(null) }
    // Where each photo sits on the screen, for the viewer to grow out of.
    val photoPlaces = remember(chatId) { HashMap<String, LayoutCoordinates>() }
    val tilePlaces = remember(chatId) { HashMap<String, LayoutCoordinates>() }
    var spotlight by remember { mutableStateOf<String?>(null) }
    // Built again only when what it is built from changes. The inbox publishes new copies of every conversation for a keystroke's draft, so the keys are
    // compared by value: equal messages keep the rows (and every row's composable skips).
    // The typing bubble opens and closes rather than popping, and the message that follows it takes its place in one
    // motion. Typing ends a moment before the message arrives, from the sample server and from the services alike, so when
    // it ends the bubble waits that moment: the message that comes meanwhile grows out of the bubble's height while the
    // dots fade. Taking the bubble away first would drop the thread by its height and the message would lift it again.
    // Nothing comes: it closes.
    val newestIncoming = remember(chat.messages) { chat.messages.lastOrNull { it.scheduledFor == null && !it.note }?.takeIf { !it.outgoing }?.id }
    val typing = remember(chatId) { TypingRow(chat.typing.firstOrNull(), newestIncoming) }
    val typer = chat.typing.firstOrNull()
    val typerKey = typer?.let { it to chat.typingStatus }
    // The bubble's height the message that replaces it starts from, this composition; 0 when none does.
    var handover = 0
    if (newestIncoming != typing.seenIncoming) {
        // In a group, only the message of the person typing takes the bubble's place; another's simply lands below it.
        val fromTyper = !chat.group || chat.messages.lastOrNull { it.id == newestIncoming }?.sender?.id == typing.person?.id
        if (newestIncoming != null && typing.shown && chat.fresh && fromTyper) {
            handover = typing.visibleHeight()
            typing.shown = false
            // The same typing still reported (the service may say it stopped only after the message) does not bring the bubble back.
            typing.answered = typerKey
        }
        typing.seenIncoming = newestIncoming
    }
    // A new step of what they are doing (Hermes moving on to another tool) is new typing: it opens the bubble again below what came.
    if (typerKey == null || typerKey != typing.answered) typing.answered = null
    if (typer != null && typing.answered == null && (!typing.shown || typing.person != typer)) { typing.shown = true; typing.person = typer }
    LaunchedEffect(typing, typer == null, typing.shown) {
        if (!typing.shown) { typing.open.snapTo(0f); return@LaunchedEffect }
        if (typer != null) { typing.open.animateTo(1f, glide()); return@LaunchedEffect }
        delay(TYPING_HANDOVER_MILLIS)
        typing.open.animateTo(0f, glide())
        typing.shown = false
    }
    // The service's line stands in for the newest message until the conversation's own come (live/StandIns): the message
    // that then takes its place keeps its row, so it changes in place rather than one bubble fading out as another grows in
    // at the bottom, which happened on 20 of 37 opens measured without it.
    val standIn = remember(chatId) { arrayOfNulls<Message>(1) }
    val carried = remember(chatId) { HashMap<String, String>() }
    // Built on the inbox's thread for this very row (InboxStore.OpenThread.rows); here only for one it built none for (a send drawn ahead of the inbox).
    val built = remember(chat.messages, chat.loaded, chat.group, chat.merged) { open.rows ?: buildRows(chat) }
    val rows = remember(built, typing.shown, chat.loadFailed) {
        carryStandIn(chat.messages, standIn, carried)
        keyedFrom(built, carried).let { if (typing.shown) it + ThreadRow.Typing else it }.let { if (chat.loadFailed) it + ThreadRow.LoadFailed else it }.asReversed()
    }
    val listState = rememberLazyListState()
    // A message that arrives at the bottom while the thread is at the bottom stays in view. The list keeps its first row in place by key, so a row
    // put in front of it (the list runs bottom up) lands below the edge; asked for here, during composition, the scroll is made in the same frame's
    // measure, so nothing jumps. From the server a send's own row arrives a frame after the send asked to stay at the bottom, so this is what keeps it.
    val newest = remember(chatId) { arrayOfNulls<String>(1) }
    // How many messages were waiting to go when one was just scheduled, until its row is in the list; -1 otherwise.
    val scheduling = remember(chatId) { intArrayOf(-1) }
    // A message that comes in at the bottom opens up as a send does, so the thread glides up by its height rather than
    // jumping in one frame. Only one that arrives while the thread is at the bottom and is the server's own: opening a
    // conversation, a page of history and the cached copy giving way to the server's all simply appear.
    val landing = remember(chatId) { mutableStateMapOf<String, Animatable<Float, AnimationVector1D>>() }
    // A landing message that replaces the typing bubble: the bubble's height it grows from.
    val handovers = remember(chatId) { HashMap<String, Int>() }
    // Rows that come in at the bottom with a new message (its "9:34 PM" line, a service change) open on its timeline: at
    // full height in its first frame, the thread would jump by a line before it glides.
    val companions = remember(chatId) { mutableStateMapOf<String, Opening>() }
    // One timeline for a send: the new message's row opens and the previous message's status line folds away on the
    // same frames, so the thread moves once. Two separate animations start a frame apart and the thread dips first.
    var arrival by remember { mutableFloatStateOf(1f) }
    // Rows are handed a way to read it, read as they measure and draw: handed the value, every row would compose again on every frame of a send.
    val arrivalNow: () -> Float = remember { { arrival } }
    // Every row the send made (photos sent together open as one block, keyed by their first).
    var arriving by remember(chatId) { mutableStateOf(emptySet<String>()) }
    // When Send was pressed, for the time its row took to be drawn ("send shown ms=" in the log): what a send feels like, measured, as the PC's
    // responsiveness log does. The row is the store's own, so a slow server cannot hold it back; this says if anything else does.
    val sendPressed = remember(chatId) { longArrayOf(0L) }
    // Timed on a scope of its own: the inbox's own copy of the send arrives a frame later and starts the effect again,
    // which would cut the wait short.
    val timing = rememberCoroutineScope()
    LaunchedEffect(rows) {
        val pressed = sendPressed[0]
        if (pressed == 0L || rows.none { it.key in arriving }) return@LaunchedEffect
        sendPressed[0] = 0L
        val count = arriving.size
        timing.launch {
            androidx.compose.runtime.withFrameNanos { }
            android.util.Log.i("MessageLink", "send shown ms=${android.os.SystemClock.uptimeMillis() - pressed} rows=$count")
        }
    }
    // The receipt that folds away, on the send's timeline, as a new message joins the run it ended and takes it.
    var leaving by remember(chatId) { mutableStateOf<Leaving?>(null) }
    val shown = remember(chatId) { arrayOfNulls<List<ThreadRow>>(1) }
    val shownLoaded = remember(chatId) { BooleanArray(1) }
    val started = remember(chatId) { ArrayList<String>() }
    // The newest of what was said: the typing bubble and messages waiting to go sit below it.
    val newestRow = rows.firstOrNull { it !is ThreadRow.Typing && it !is ThreadRow.Scheduled && it !is ThreadRow.LoadFailed }
    val newestKey = newestRow?.key
    // Not while a finger (or a fling) is moving the thread: asking for a scroll cancels the one in progress, and the
    // gesture would stop dead.
    fun atBottom() = Snapshot.withoutReadObservation {
        listState.firstVisibleItemIndex == 0 && listState.firstVisibleItemScrollOffset < 64 && !listState.isScrollInProgress
    }
    // The typing bubble, and a page's Try again, come in below the newest message: kept in view the same way, so they open at the bottom rather than
    // below the edge.
    val bottom = rows.firstOrNull()?.takeIf { it is ThreadRow.Typing || it is ThreadRow.LoadFailed }
    if (bottom != null && shown[0]?.firstOrNull() != bottom && shown[0] != null && atBottom()) listState.requestScrollToItem(0)
    if (newestKey != newest[0]) {
        val before = newest[0]
        if (before != null && atBottom()) {
            listState.requestScrollToItem(0)
            val landed = chat.fresh && newestRow is ThreadRow.Said && newestRow.messages.none { it.outgoing }
            // What a send or a landing has set is read without observing it: read here, the whole screen would compose again
            // as each begins and ends.
            val opens = if (landed) Animatable(0f) else null
            if (opens != null) {
                landing[newestKey!!] = opens
                if (handover > 0) handovers[newestKey] = handover
                started += newestKey
                // The receipt an answer takes off your last message folds away on the answer's glide, as one a send takes
                // does: gone in one frame, the thread would dip by its line before the answer rises.
                val dropped = shown[0]?.firstNotNullOfOrNull { row -> (row as? ThreadRow.Said)?.takeIf { it.status != null && !it.status!!.asksAttention() } }
                    ?.takeIf { had -> rows.none { it.key == had.key && (it as? ThreadRow.Said)?.status != null } }
                if (dropped != null && leaving == null) leaving = Leaving(dropped.messages.last().id, dropped.status!!, { opens.value }, newestKey)
            }
            val progress: (() -> Float)? = when {
                opens != null -> { { opens.value } }
                Snapshot.withoutReadObservation { newestKey in arriving } -> arrivalNow
                else -> null
            }
            if (progress != null) {
                val owner = newestKey!!
                val at = rows.indexOfFirst { it.key == before }
                if (at > 0) rows.subList(0, at).forEach { row ->
                    if (row is ThreadRow.When || row is ThreadRow.ServiceChange || row is ThreadRow.Note) companions[row.key] = Opening(owner, progress)
                }
                // An answer leaves the receipt where it is: every run of sent messages keeps its own (buildRows), as Google
                // Messages does.
            }
        }
        newest[0] = newestKey
    }
    // Every other message that comes in where the reader can see it opens on the same glide: a catch-up brings several at
    // once (the newest page over the copy kept on the phone, or what a stale row already showed the newest of), and those
    // above the newest would otherwise appear at full height in one frame, the thread jumping by them. A page that
    // replaces most of what was shown, or history coming in above, simply appears.
    val before = shown[0]
    // Only between two drawings of the conversation's own messages: the list's newest alone giving way to them is the conversation opening.
    if (before != null && before !== rows && before.isNotEmpty() && chat.loaded && shownLoaded[0]) {
        val had = before.mapTo(HashSet()) { it.key }
        val reach = Snapshot.withoutReadObservation { listState.layoutInfo.visibleItemsInfo.lastOrNull()?.index } ?: -1
        val came = rows.take(reach + 1).filter {
            it.key !in had && it !is ThreadRow.Typing && it !is ThreadRow.Scheduled && it !is ThreadRow.LoadFailed &&
                Snapshot.withoutReadObservation { it.key !in landing && it.key !in companions && it.key !in arriving }
        }
        // Each on its own timeline, all started on the same frame; a line (a when-line, a service change) opens itself.
        if (came.isNotEmpty() && came.size <= OPENING_TOGETHER) for (row in came) {
            val opens = Animatable(0f)
            landing[row.key] = opens
            if (row !is ThreadRow.Said) companions[row.key] = Opening(row.key, { opens.value })
            started += row.key
        }
    }
    shown[0] = rows
    shownLoaded[0] = chat.loaded
    // A message just scheduled comes in below everything else, where the list (kept in place by its first row's key) would
    // leave it under the edge. Scrolled to once its row is there, as an arriving message is above.
    if (scheduling[0] >= 0 && rows.count { it is ThreadRow.Scheduled } > scheduling[0]) {
        scheduling[0] = -1
        listState.requestScrollToItem(0)
    }
    // A landing runs here rather than in its row, so a row scrolled away mid-way still finishes it and lets go of what came with it.
    val landScope = rememberCoroutineScope()
    SideEffect {
        for (key in started) {
            val opens = landing[key] ?: continue
            landScope.launch {
                try { opens.animateTo(1f, glide()) } finally {
                    landing.remove(key); handovers.remove(key)
                    if (leaving?.owner == key) leaving = null
                    companions.keys.filter { companions[it]?.owner == key }.forEach { companions.remove(it) }
                }
            }
        }
        started.clear()
    }
    // The photos a few rows past the top of the screen are read and decoded before they scroll in, so they arrive drawn rather than popping in (the PC
    // keeps rows alive beyond the screen and decodes ahead of them). One at a time behind what is on screen, which asks first.
    val pictures = LocalPictures.current
    val prefetchDensity = LocalDensity.current
    val latestRows by rememberUpdatedState(rows)
    LaunchedEffect(chatId, pictures, prefetchDensity, chat.group) {
        val load = pictures ?: return@LaunchedEffect
        snapshotFlow { (listState.layoutInfo.visibleItemsInfo.lastOrNull()?.index ?: 0) to listState.layoutInfo.viewportSize.width }
            .distinctUntilChanged()
            .collectLatest { (last, viewport) ->
                if (viewport <= 0) return@collectLatest
                for (row in latestRows.drop(last + 1).take(AHEAD_ROWS)) {
                    val messages = (row as? ThreadRow.Said)?.messages.orEmpty().take(MaxTiles)
                    val width = with(prefetchDensity) {
                        val inset = Grid.margin * 2 + Grid.bubbleFarGap +
                            if (chat.group && messages.firstOrNull()?.outgoing == false) Grid.groupAvatar + 8.dp else 0.dp
                        minOf(Grid.photo.roundToPx(), viewport - inset.roundToPx()).coerceAtLeast(1)
                    }
                    val gap = with(prefetchDensity) { TileGap.roundToPx() }
                    if (row is ThreadRow.Photos && width <= gap * 2) continue
                    val tiles = if (row is ThreadRow.Photos) tileLayout(messages.size, width, gap) else null
                    for ((index, message) in messages.withIndex()) {
                        val photo = message.body as? Body.Photo ?: continue
                        val picture = photo.picture ?: continue
                        val space = tiles?.get(index)?.let { androidx.compose.ui.unit.IntSize(it.width, it.height) }
                            ?: com.natvlabs.messagelink.ui.common.photoSpace(width, photo.aspect)
                        DecodedPictures.prepare(picture, inline = true, load, want = space)
                    }
                }
            }
    }
    OpenAtSaved(store, chat, listState, indexOf = { id -> rows.indexOfFirst { it.key == id || (it is ThreadRow.Said && it.messages.any { m -> m.id == id || m.sourceId == id }) || (it is ThreadRow.Photos && it.messages.any { m -> m.id == id || m.sourceId == id }) } },
        light = { id -> spotlight = null; spotlight = id },
        onTooFar = { scope.launch { snackbars.showSnackbar("That message is further back. Keep scrolling up to reach it.") } })
    // Near the top of what is read (the list runs bottom up), the next older page is asked for.
    val older = chat.olderAvailable
    LaunchedEffect(chatId, older) {
        if (!older) return@LaunchedEffect
        snapshotFlow { listState.layoutInfo.visibleItemsInfo.lastOrNull()?.index to listState.layoutInfo.totalItemsCount }
            .collect { (last, total) -> if (last != null && last >= total - 4) store.loadOlder(chatId) }
    }
    // As Google Messages lays its chat out: the bar is a layer of its own on the deeper container colour, and the thread and composer sit on the
    // plain surface in a container whose top corners are the theme's largest, so the two read apart in light and dark alike.
    val surface = MaterialTheme.colorScheme.surface
    val bar = MaterialTheme.colorScheme.surfaceContainer
    val threadShape = MaterialTheme.shapes.extraLarge.copy(bottomStart = CornerSize(0), bottomEnd = CornerSize(0))
    // Google Messages' two swipes: left anywhere in the thread shows every message's time at the edge, right on a message starts a reply.
    val density = LocalDensity.current
    val reveal = remember(density) { Reveal(with(density) { RevealDistance.toPx() }) }
    val revealing by remember(reveal) { derivedStateOf { reveal.offset > 0f } }
    val haptics = LocalHapticFeedback.current
    val focusManager = androidx.compose.ui.platform.LocalFocusManager.current
    val latestChat by rememberUpdatedState(chat)
    // A quote's original being looked for in older pages: one at a time.
    var quoting by remember(chatId) { mutableStateOf(false) }
    // A tap on a sent message shows its receipt, and another puts it away; only the swipe shows the times.
    var tappedReceipt by remember(chatId) { mutableStateOf<String?>(null) }
    fun tapped(id: String) {
        if (latestChat.messages.firstOrNull { it.id == id }?.outgoing != true) return
        tappedReceipt = if (tappedReceipt == id) null else id
    }
    // A double tap likes the message with its service's own like, as /like does on the PC. It only adds, as Instagram's does: a message
    // already liked stays so. Its options are asked afresh, not from the menu's kept answer, which may predate a like just made and would take it away.
    val liking = remember { HashSet<String>() }
    fun liked(message: Message) {
        if (!liking.add(message.id)) return
        scope.launch {
            try {
                val options = store.actionOptions(chatId, message) ?: return@launch
                // Felt at the double tap itself (MessageContent).
                val key = likeOf(message.service, options) ?: return@launch
                OwnReactions.mark(message.id, key)
                store.react(chatId, message.id, key)
            } finally {
                liking.remove(message.id)
            }
        }
    }
    // A reply chosen: kept with the draft (one line of the message for when it is not loaded), and in a merged conversation sent through the conversation
    // its message came in on.
    fun answer(message: Message) {
        // Its conversation takes no message now: its provider's words, rather than a composer that cannot send.
        composer.answer(message)?.let { why -> scope.launch { snackbars.showSnackbar(why) } }
    }
    // What the server says each message offers, asked once for a press, the swipe or the pick that follows it, and kept a little while. Keyed by the
    // message as drawn, so a reaction or an edit since asks again; an answer that did not come (null) is never kept.
    val asked = remember(chatId) { HashMap<String, AskedOptions>() }
    fun optionsOf(message: Message): Deferred<MessageActionOptions?> {
        val now = SystemClock.uptimeMillis()
        asked[message.id]?.takeIf { it.message == message && now - it.at < OPTIONS_KEPT_MILLIS }?.let { return it.answer }
        val entry = AskedOptions(message, now)
        asked[message.id] = entry
        entry.answer = scope.async {
            store.actionOptions(chatId, message).also { if (it == null && asked[message.id] === entry) asked.remove(message.id) }
        }
        return entry.answer
    }
    // A swipe asks the server, as the long press does, whether the message takes a reply: unknown is unavailable.
    fun swipedToReply(id: String) {
        val message = latestChat.messages.firstOrNull { it.id == id } ?: return
        scope.launch {
            val options = optionsOf(message).await()
            when {
                options?.canReply == true -> answer(message)
                options == null -> snackbars.showSnackbar("Couldn't reply to this. Try again when Message Link Server is connected.")
                else -> snackbars.showSnackbar("${message.service.title} can't reply to this message.")
            }
        }
    }

    // The message held for Google Messages' long-press menu, and how far it has lifted (overshooting a little as it settles); the screen's own place,
    // for finding where in it a bubble sits.
    var lifted by remember(chatId) { mutableStateOf<Lifted?>(null) }
    // A delete waiting for its question: the message, and whether it goes for everyone.
    var deleting by remember(chatId) { mutableStateOf<Pair<Message, Boolean>?>(null) }
    // Google Messages' Select more: the messages picked (null when not picking), what the server says each offers (absent while it is asked, null when it
    // could not be), and a delete of the lot waiting for its question.
    var picked by remember(chatId) { mutableStateOf<Set<String>?>(null) }
    // A Not sent row's Retry, Edit and Remove (NotSent.kt). Edit puts the words in this conversation's draft, which the box then shows.
    val notSentActions = remember(store) { NotSentActions(retry = store::retrySend, edit = store::editNotSent, remove = store::dismissSend) }
    val pickedOptions = remember(chatId) { mutableStateMapOf<String, MessageActionOptions?>() }
    var deletingPicked by remember(chatId) { mutableStateOf<Pair<List<String>, Boolean>?>(null) }
    // The message whose Info sheet is open.
    var info by remember(chatId) { mutableStateOf<String?>(null) }
    // The message whose smile+ was tapped: every emoji slides up for it (EveryReactionSheet).
    var reactingWithAny by remember(chatId) { mutableStateOf<Message?>(null) }
    // The messages whose reactions' sheet is up, by id.
    var reactionsOf by rememberSaveable(chatId) { mutableStateOf<List<String>?>(null) }
    fun startPicking(message: Message, options: MessageActionOptions?) {
        pickedOptions.clear()
        pickedOptions[message.id] = options
        picked = setOf(message.id)
    }
    // A tap while picking: picks or unpicks; unpicking the last one leaves selection mode, as Google Messages does. What a newly picked message offers is
    // asked of the server as the long press asks it, and until it answers the deletes are not offered.
    fun togglePicked(message: Message) {
        val now = picked ?: return
        if (message.note) return
        if (message.id in now) {
            picked = (now - message.id).takeIf { it.isNotEmpty() }
            return
        }
        picked = now + message.id
        if (pickedOptions[message.id] == null) {
            pickedOptions.remove(message.id)
            scope.launch { pickedOptions[message.id] = optionsOf(message).await() }
        }
    }
    // Messages that went meanwhile (deleted elsewhere, taken back) are no longer picked.
    LaunchedEffect(chat.messages, picked) {
        val now = picked ?: return@LaunchedEffect
        val kept = now.filterTo(LinkedHashSet()) { id -> chat.messages.any { it.id == id } }
        if (kept.size != now.size) picked = kept.takeIf { it.isNotEmpty() }
    }
    BackHandler(enabled = picked != null) { picked = null }
    val lift = remember { Animatable(0f) }
    val host = remember { arrayOfNulls<LayoutCoordinates>(1) }
    val menuState = remember { BooleanArray(3) } // [0]: asking the server before opening, [1]: closing, [2]: a reaction chosen, closing shortly
    fun closeMenu() {
        val held = lifted
        if (held == null || menuState[1]) return
        menuState[1] = true
        // Back to where the message is now: a message that came meanwhile, or times that were out, moved it since it was lifted.
        val screen = host[0]?.takeIf { it.isAttached }
        held.anchor?.takeIf { it.isAttached && screen != null }?.let { held.from = screen!!.localBoundingBoxOf(it, clipBounds = false) }
        scope.launch {
            try { lift.animateTo(0f, spring(Spring.DampingRatioNoBouncy, Spring.StiffnessMedium)) } finally { lifted = null; menuState[1] = false; menuState[2] = false }
        }
    }
    fun copy(words: String) {
        context.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Message", words))
        // Android 13 and later show that something was copied themselves.
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) scope.launch { snackbars.showSnackbar("Copied") }
    }
    // A choice in the menu counts once: the menu takes taps while it puts itself down, and a second tap would react, or act, again.
    fun once(block: () -> Unit) { if (lifted != null && !menuState[1] && !menuState[2]) block() }
    // Only what the message really offers: Reply and the deletes where the server says so (unknown is unavailable), Copy and Forward where it has words
    // (Forward picks a conversation and puts them in its composer, as a share does), Star into the PC's Saved Messages (Starred.kt). Select more picks
    // this one and lets taps pick others; Info shows what the phone knows of it. Remind me later waits until the phone keeps it.
    fun actionsFor(message: Message, options: MessageActionOptions?) = buildList {
        if (options?.canReply == true) add(MessageAction(Symbols.Reply, "Reply", "message.reply") { once { answer(message); closeMenu() } })
        wordsOf(message)?.let { words ->
            if (options?.canEdit == true) add(MessageAction(Symbols.Edit, "Edit", "message.edit") { once { closeMenu(); beginEdit(message, words) } })
            add(MessageAction(Symbols.ContentCopy, "Copy", "message.copy") { once { copy(words); closeMenu() } })
            add(MessageAction(Symbols.Forward, "Forward", "message.forward") { once { closeMenu(); store.receiveShare(words, emptyList()) } })
        }
        starAction(store, chatId, message) { star -> once { star(); closeMenu() } }?.let(::add)
        // Nothing can be done about a send the server can't account for, or a file that did not go, but read it and take it off the screen: its words can
        // still be copied above.
        // A Not sent row has its own Remove beside it. An album or a file not confirmed yet may stand beside its own copy,
        // which nothing guesses it to be: it can be taken away too.
        val unconfirmedFile = message.status == Status.Unconfirmed && message.body.let { it is com.natvlabs.messagelink.model.Body.Photo || it is com.natvlabs.messagelink.model.Body.VoiceNote || it is com.natvlabs.messagelink.model.Body.File }
        if ((message.status == Status.Unknown || message.status == Status.Failed && message.notSent == null || unconfirmedFile) && message.id.startsWith("local:")) add(MessageAction(Symbols.Delete, "Dismiss", "message.dismiss") { once { closeMenu(); store.dismissSend(message.id) } })
        if (!message.note) add(MessageAction(Symbols.CheckCircleOutline, "Select more", "message.select") { once { closeMenu(); startPicking(message, options) } })
        add(MessageAction(Symbols.Info, "Info", "message.info") { once { closeMenu(); info = message.id } })
        if (options?.canDeleteForMe == true) add(MessageAction(Symbols.Delete, "Delete for me", "message.delete") { once { closeMenu(); deleting = message to false } })
        if (options?.canDeleteForEveryone == true) add(MessageAction(Symbols.Delete, "Delete for everyone", "message.deleteAll") { once { closeMenu(); deleting = message to true } })
    }
    fun openMenu(message: Message, at: LayoutCoordinates?, shape: Shape?, bubble: @Composable () -> Unit) {
        if (lifted != null || menuState[0]) return
        menuState[0] = true
        // The times put away first, so the message is lifted from (and put back to) its own place; the keyboard goes, so nothing typed behind the menu
        // reaches the composer (or tells the other person someone is typing).
        reveal.settling?.cancel()
        reveal.offset = 0f
        focusManager.clearFocus()
        scope.launch {
            // What the server says the message offers was asked when the finger settled on it (askAhead), so it is usually here by now. The message
            // lifts at once regardless, after a moment's wait at most: a server slow to answer (or away, reconnecting) never holds the press up. Only
            // what it has said is offered; what it says later joins the menu then, so nothing appears in it and then goes.
            val asking = optionsOf(message)
            val options = try { withTimeoutOrNull(OPTIONS_WAIT_MILLIS) { asking.await() } } finally { menuState[0] = false }
            val screen = host[0]?.takeIf { it.isAttached }
            val from = at?.takeIf { it.isAttached && screen != null }?.let { screen!!.localBoundingBoxOf(it, clipBounds = false) } ?: Rect.Zero
            fun offered(o: MessageActionOptions?) = offeredReactions(o)
            // The long press's own haptic (HapticFeedbackType.LongPress) came with the press, from the bubble's combinedClickable.
            val held = Lifted(message, offered(options), options?.removeReactions.orEmpty().toSet(), actionsFor(message, options), from, shape, bubble, at, options?.anyReaction == true)
            lifted = held
            if (options == null && !asking.isCompleted) launch {
                val late = asking.await() ?: return@launch
                if (lifted !== held || menuState[1]) return@launch
                held.reactions = offered(late)
                held.chosen = late.removeReactions.toSet()
                held.anyReaction = late.anyReaction
                held.actions = actionsFor(message, late)
            }
            lift.snapTo(0f)
            lift.animateTo(1f, spring(dampingRatio = 0.62f, stiffness = Spring.StiffnessMediumLow))
        }
    }

    if (showBack) LaunchedEffect(store) { store.notices.collect { snackbars.showSnackbar(it) } }
    Box(Modifier.fillMaxSize().onPlaced { host[0] = it }) {
        Scaffold(
            // Behind the long-press menu the conversation blurs, and is out of TalkBack's way.
            modifier = Modifier
                .graphicsLayer {
                    val radius = 20.dp.toPx() * lift.value.coerceIn(0f, 1f)
                    renderEffect = if (radius > 0.5f) BlurEffect(radius, radius, TileMode.Clamp) else null
                }
                .then(if (lifted != null) Modifier.clearAndSetSemantics {} else Modifier),
            containerColor = bar,
            contentWindowInsets = WindowInsets(0),
            snackbarHost = { SnackbarHost(snackbars) },
            topBar = {
                val picking = picked
                if (picking != null) {
                    val allow = pickedAllow(chat, picking, pickedOptions)
                    // In thread order, so the question and the deletes go top to bottom as the person reads them.
                    fun inOrder() = chat.messages.filter { it.id in picking }.map { it.id }
                    SelectionBar(
                        picking.size, allow, bar,
                        onClose = { picked = null },
                        onCopy = { allow.words?.let { copy(it) }; picked = null },
                        onForward = { val words = allow.words; picked = null; if (words != null) store.receiveShare(words, emptyList()) },
                        onDelete = { everyone -> deletingPicked = inOrder() to everyone },
                    )
                } else TopAppBar(
                    title = { Box(Modifier.clip(RoundedCornerShape(Grid.radius)).clickable { details = true }.testTag("thread.title")) { Header(chat, bar, onDetails = { details = true }) } },
                    navigationIcon = {
                        if (showBack) IconButton(onClick = onBack, Modifier.testTag("bar.back")) {
                            Icon(Symbols.ArrowBack, "Back")
                        }
                    },
                    actions = {
                        // Handed to the dialer, Google Meet, Messenger or Instagram; the service the conversation sends through comes first.
                        CallButtons(chat, chat.members.firstOrNull { it.chatId == via?.chatId } ?: via ?: chat.automaticRoute)
                        Tip("More", above = false) { IconButton(onClick = { actions = true }, Modifier.testTag("bar.more")) { Icon(Symbols.MoreVert, "More") } }
                    },
                    colors = TopAppBarDefaults.topAppBarColors(containerColor = bar, scrolledContainerColor = bar),
                )
            },
            // A touch in the messages or the composer, never the bar (Back), reads a conversation another app opened (LiveInbox.holdRead).
            bottomBar = { Column(Modifier.touches(chatId) { store.touched(chatId) }.background(surface)) {
                // Sends another device made here that were turned down or may not have gone, as the server keeps them for every device.
                if (chat.sendNotes.isNotEmpty() && picked == null) SendNotesBanner(chat.sendNotes, onDismiss = { store.dismissSendNotes(chat.sendNotes.map { it.operationId }) })
                // The member as the server last described it: whether it takes a message can change after the conversation opened.
                val current = via?.let { now -> chat.members.firstOrNull { it.chatId == now.chatId && it.service == now.service } ?: now }
                val reason = current?.blocked
                if (reason != null) {
                    // In the composer's place, the provider's own words for why it takes no message now (chats.sendPermission).
                    Text(
                        reason,
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        textAlign = TextAlign.Center,
                        modifier = Modifier.fillMaxWidth().background(surface).navigationBarsPadding().padding(horizontal = Grid.margin, vertical = 20.dp).testTag("composer.blocked"),
                    )
                } else {
                    // The keyboard's GIFs and stickers come in as the types KeyboardPictures names, so Gboard hands a GIF over as a GIF.
                    KeyboardPictures {
                        // Send, the card's Send and Send beside the field while the card shows: in a merged conversation the change-of-service card may
                        // ask first (RouteConfirmation), and what it asked about goes once it is answered.
                        // keep: the card's "Always use", written only once the message goes.
                        val send: (keep: Boolean) -> Unit = send@{ keep ->
                            // The route as the composer holds it now, which a draft given back can have moved since this screen last drew. A card for a
                            // route it has since left answers nothing: it goes, and the route the message would take now is asked about afresh.
                            val live = composer.via?.let { now -> chat.members.firstOrNull { it.chatId == now.chatId } ?: now }
                            val asked = routeAsk?.takeIf { it.route.chatId == live?.chatId }
                            routeAsk = null
                            if (editing == null && asked == null && live != null)
                                RouteConfirmation.ask(chat, live, reply != null, store::routeReminderSeen)?.let { routeAsk = it; return@send }
                            fun answered() {
                                asked?.reminderKey?.let(store::markRouteReminderSeen)
                                if (asked != null && keep) store.pinRoute(chat.id, asked.route.chatId)
                            }
                            when (val now = composer.decide()) {
                                is ComposerSession.Send.Edited -> { now.problem?.let { words -> scope.launch { snackbars.showSnackbar(words) } }; return@send }
                                is ComposerSession.Send.Refused -> { scope.launch { snackbars.showSnackbar(now.words) }; return@send }
                                is ComposerSession.Send.Later -> {
                                    answered()
                                    // Kept by the server; its row comes after everything else, so the thread goes to the bottom to show it.
                                    scheduling[0] = chat.messages.count { it.scheduledFor != null }
                                    composer.sendLater(now.due)
                                    return@send
                                }
                                ComposerSession.Send.Now -> answered()
                            }
                            // Keep the newest message as the list's anchor before it arrives, so the new one opens up from the
                            // bottom and pushes the rest up with it. Scrolling after the fact would move everything in one jump.
                            listState.requestScrollToItem(0)
                            // The receipt on the newest message sent folds away as the new one takes it, where it was on show (not yet answered, or
                            // answered before it arrived, or tapped); words that ask for attention stay where they are.
                            val shown = chat.messages.filter { it.scheduledFor == null }
                            val previous = shown.lastOrNull { it.outgoing && !it.note }
                            val answered = previous != null && shown.dropWhile { it !== previous }.any { !it.outgoing && !it.note }
                            leaving = previous?.status?.takeIf { !it.asksAttention() && (!(answered && it.arrived()) || tappedReceipt == previous.id) }
                                ?.let { Leaving(previous.id, it, arrivalNow, SEND_OWNER) }
                            tappedReceipt = null
                            arrival = 0f
                            sendPressed[0] = android.os.SystemClock.uptimeMillis()
                            arriving = composer.sendNow()
                            val sent = arriving
                            scope.launch {
                                animate(0f, 1f, animationSpec = glide()) { value, _ -> arrival = value }
                                arriving = emptySet()
                                if (leaving?.owner == SEND_OWNER) leaving = null
                                companions.keys.filter { companions[it]?.owner in sent }.forEach { companions.remove(it) }
                            }
                        }
                        Composer(
                            chat = chat, via = current, field = field,
                            onReceived = { uris, holder -> addFiles(uris, holder) },
                            // A merged conversation keeps the service chosen in Send using, for every device, until something newer arrives elsewhere.
                            onVia = { chosen -> composer.via = chosen; if (chat.merged) store.chooseRoute(chat.id, chosen.chatId) },
                            onPin = if (chat.merged) ({ pinTo -> store.pinRoute(chat.id, pinTo) }) else null,
                            replyTo = reply, onCancelReply = { reply = null },
                            editing = editing?.original, onCancelEdit = { endEdit() }, savingEdit = savingEdit,
                            onSend = { send(false) },
                            routeAsk = routeAsk,
                            onRouteSend = { keep -> send(keep) },
                            onRouteCancel = { routeAsk = null },
                            modifier = Modifier.background(surface).navigationBarsPadding().imePadding(),
                            attached = attached,
                            onPhotos = { if (!refusesFiles()) photos.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageAndVideo)) },
                            onFiles = { if (!refusesFiles()) files.launch(arrayOf("*/*")) },
                            onContact = {
                                if (!refusesFiles()) runCatching { if (SharedContact.systemPicker) pickedContact.launch(Unit) else classicContact.launch(null) }
                                    .onFailure { scope.launch { snackbars.showSnackbar(SharedContact.NO_PICKER) } }
                            },
                            gallery = gallery,
                            onGalleryPicked = ::pickFromGallery,
                            onGalleryUnpicked = ::unpickFromGallery,
                            // The app's own camera wrote it into its cache folder (CameraShots): read in as a picked one is, then removed.
                            onShot = { uri -> addFiles(listOf(uri), then = { CameraShots.remove(context, uri) }) },
                            clipLimit = clipLimit,
                            onCameraOpened = { cameraOpens++ },
                            onRemoveAttached = { file -> attached = attached.filterNot { it === file } },
                            onMoveAttached = { from, to -> if (from in attached.indices && to in attached.indices) attached = attached.toMutableList().apply { add(to, removeAt(from)) } },
                            schedule = schedule,
                            onSchedule = if (store.canSchedule) ({ schedule = it }) else null,
                            laterTakesFiles = store.canScheduleFiles,
                            // A voice message goes on its own, as on the PC: it waits in the tray until Send, with whatever else was picked set aside.
                            // Not to Hermes, whose server refuses a voice message: checkFiles would take a recording off, and it has no other copy.
                            onVoice = if (chat.hermes) null else ({ voice -> attached = listOf(voice); schedule = null }),
                            onRepeat = if (chat.hermes && store.canRepeat) ({ words -> repeating = words }) else null,
                            onNotice = { words -> scope.launch { snackbars.showSnackbar(words) } },
                        )
                    }
                }
            } },
        ) { padding ->
            BoxWithConstraints(Modifier.padding(padding).fillMaxSize().clip(threadShape).background(surface).touches(chatId) { store.touched(chatId) }) {
                val maxBubble = maxWidth - Grid.margin * 2 - Grid.bubbleFarGap
                androidx.compose.runtime.CompositionLocalProvider(
                    LocalPhotoPlaces provides photoPlaces, LocalReactionsTap provides (if (picked == null) ({ messages: List<Message> -> reactionsOf = messages.map { it.id } }) else null),
                    // Not while messages are being picked: a tap there picks.
                    LocalNotSentActions provides notSentActions.takeIf { picked == null },
                ) {
                ThreadLoading(chatId, waiting = !chat.loaded && !chat.loadFailed, Modifier.align(Alignment.Center))
                LazyColumn(
                    state = listState,
                    reverseLayout = true,
                    // The margins are each row's own, so a swipe that starts in them still reaches the row.
                    contentPadding = PaddingValues(vertical = 8.dp),
                    modifier = Modifier.fillMaxSize(),
                ) {
                    items(rows, key = { it.key }, contentType = { it.contentType }) { row ->
                        // A message that can be answered follows a swipe right; anything that cannot (a deleted message, a note) only the thread's swipe left.
                        // While messages are picked, no row replies.
                        val pull = if (row is ThreadRow.Said && row.messages.none { it.note } && picked == null) remember(row.key) { Pull() } else null
                        // Which photo of a group a swipe started on; the swipe reads the row as it is when it ends.
                        val spots = remember(row.key) { TileSpots() }
                        val current by rememberUpdatedState(row)
                        Box(
                            // No placement animation: rows move only because a row above or below changes height, and those heights
                            // already animate. A placement spring on top would trail behind them and the thread would dip before it
                            // rises. Only what arrives at the bottom fades in: a page of history landing, or older messages coming in
                            // above, simply appear, as the PC's do. Every row of a page fading in reads as a pop on opening a
                            // conversation.
                            Modifier.animateItem(
                                fadeInSpec = if (row.key == rows.firstOrNull()?.key && row.key !in handovers && row !is ThreadRow.Typing) motion.defaultEffectsSpec() else null,
                                placementSpec = null,
                                // The typing bubble closes itself, or the message that replaces it grows out of it; a fade on top would leave a ghost of it behind.
                                fadeOutSpec = if (row is ThreadRow.Typing) null else motion.fastEffectsSpec(),
                            )
                                .onPlaced { spots.row = it }
                                // A finger resting on a message asks what it offers, so its long press (or swipe) has the answer.
                                .then(if (row is ThreadRow.Said) Modifier.askAhead(row.key) { at ->
                                    (current as? ThreadRow.Said)?.let { said ->
                                        val id = spots.at(at, said.messages) ?: said.messages.last().id
                                        said.messages.firstOrNull { it.id == id }?.takeIf { lifted == null }?.let(::optionsOf)
                                    }
                                } else Modifier)
                                .threadSwipe(chatId, reveal, pull, haptics, scope) { at ->
                                    // The block is still pulled out as the finger lets go: the photos are found where they are now, by where it went down.
                                    val down = at + Offset(pull?.offset ?: 0f, 0f)
                                    (current as? ThreadRow.Said)?.let { said -> swipedToReply(spots.at(down, said.messages) ?: said.messages.last().id) }
                                }
                                .padding(horizontal = Grid.margin),
                        ) {
                            when (row) {
                                is ThreadRow.When -> Box(Modifier.opens(companions[row.key]?.progress)) { WhenLine(row) }
                                is ThreadRow.ServiceChange -> Box(Modifier.opens(companions[row.key]?.progress)) { ServiceLine(row.service) }
                                is ThreadRow.Note -> Box(Modifier.opens(companions[row.key]?.progress)) { NoteLine(row.words, row.action) }
                                is ThreadRow.Approval -> Box(Modifier.opens(companions[row.key]?.progress)) {
                                    ApprovalCard(row.message, maxBubble) { approve -> store.answerHermesApproval(row.message.chatId ?: chatId, row.message.sourceId ?: row.message.id, approve) }
                                }
                                is ThreadRow.Said -> MessageRow(
                                    chat.group,
                                    // The lock goes with the conversation the message came by: in a merged one only some of them are encrypted.
                                    row.messages.last().chatId?.let { id -> chat.members.any { it.chatId == id && it.encrypted } } ?: chat.encrypted,
                                    row, surface,
                                    maxBubble = if (chat.group && !row.messages.first().outgoing) maxBubble - Grid.groupAvatar - 8.dp else maxBubble,
                                    // The flashed and the lifted message only to the row that holds it, so the others skip as it changes.
                                    spotlight = spotlight?.takeIf { id -> row.messages.any { it.id == id } },
                                    // A row the send made opens; a photo joining a group already there only adds its tile.
                                    opening = if (row.key in arriving) arrivalNow else landing[row.key]?.let { opens -> { opens.value } },
                                    // Read with the landing, which is set in the same composition: the bubble's height it grows from, and its dots fading.
                                    openFrom = if (row.key in landing) handovers[row.key] ?: 0 else 0,
                                    folding = leaving?.takeIf { it.id == row.messages.last().id }?.status, fold = leaving?.takeIf { it.id == row.messages.last().id }?.progress ?: arrivalNow,
                                    reveal = reveal, times = revealing, pull = pull, spots = spots,
                                    // The photo the viewer has open is away from the thread too: the viewer closes into its place.
                                    lifted = (lifted?.message?.id ?: viewed)?.takeIf { id -> row.messages.any { it.id == id } },
                                    // Reactions animate once the conversation is the server's own, not as its page replaces the copy kept on the phone.
                                    live = chat.fresh,
                                    onLongPress = { message, at, shape, bubble -> openMenu(message, at, shape, bubble) },
                                    onQuote = { id ->
                                        // A quoted photo may be any photo of its group's row. Read through latestRows, so this is the same lambda
                                        // whatever arrives, and the rows it is handed to skip.
                                        fun indexOfQuote() = latestRows.indexOfFirst { it.key == id || (it is ThreadRow.Photos && it.messages.any { m -> m.id == id }) }
                                        val index = indexOfQuote()
                                        if (index >= 0) scope.launch {
                                            listState.animateScrollToItem(index)
                                            spotlight = null; spotlight = id
                                        } else if (!quoting) scope.launch {
                                            // Not loaded: looked for in a few older pages, as the PC does, only because it was tapped, and never where
                                            // Instagram is a member, whose every read is made on a real account with limits of its own.
                                            quoting = true
                                            try {
                                                var at = -1
                                                val pages = if (readsInstagram(latestChat)) 0 else QUOTE_PAGES
                                                for (page in 1..pages) {
                                                    if (!latestChat.olderAvailable) break
                                                    store.loadOlderAndWait(chatId)
                                                    at = withTimeoutOrNull(QUOTE_ROWS_MS) { snapshotFlow { indexOfQuote() }.first { it >= 0 } } ?: -1
                                                    if (at >= 0) break
                                                }
                                                if (at >= 0) {
                                                    listState.animateScrollToItem(at)
                                                    spotlight = null; spotlight = id
                                                } else snackbars.showSnackbar(QUOTE_NOT_LOADED)
                                            } finally {
                                                quoting = false
                                            }
                                        }
                                    },
                                    onOpen = { id -> viewing = id },
                                    onTap = ::tapped, onLike = ::liked, tapped = tappedReceipt == row.messages.last().id, receiptWords = store.receiptsAsText,
                                    picked = picked,
                                )
                                is ThreadRow.Scheduled -> ScheduledMessage(
                                    row.message, maxBubble,
                                    onOpen = { id -> viewing = id }, viewed = viewed,
                                    onSendNow = { store.sendNow(chatId, row.message.id) },
                                    onCancel = { store.cancelScheduled(chatId, row.message.id) },
                                    // Not while a sent message is being edited: its words would go into the edit's box, and Save would make
                                    // them the edited message.
                                    editable = editing == null,
                                    onEdit = edit@{
                                        if (editing != null) return@edit
                                        // Its words and files come back to the composer with its time, to change and schedule again, and with the message
                                        // it answered and the conversation it was to go through, unless a reply is chosen already.
                                        val due = row.message.scheduledFor
                                        scope.launch {
                                            val taken = store.editScheduled(chatId, row.message.id) ?: return@launch
                                            composer.takeBack(taken.text, taken.reply, taken.chatId, due, taken.files)?.let { why -> snackbars.showSnackbar(why) }
                                        }
                                    },
                                )
                                // Opens as an arriving message does, from its own side, and closes the same way when nothing follows it.
                                ThreadRow.Typing -> TypingBubble(chat.group, typing.person, Modifier.opens({ typing.open.value }, measured = { typing.height = it }, grows = true))
                                ThreadRow.LoadFailed -> LoadFailedLine { store.retryPage(chatId) }
                            }
                            // While picking, a tap (or a long press) anywhere on a message's row picks or unpicks it, and nothing in it opens or plays: a
                            // photo of a group is found by where the finger went down. The thread's swipe left for the times still works.
                            if (picked != null && row is ThreadRow.Said) {
                                val cover = remember { arrayOfNulls<LayoutCoordinates>(1) }
                                fun pickAt(at: Offset) {
                                    val said = current as? ThreadRow.Said ?: return
                                    val frame = spots.row?.takeIf { it.isAttached }
                                    val inRow = cover[0]?.takeIf { it.isAttached && frame != null }?.let { frame!!.localPositionOf(it, at) }
                                    val id = inRow?.let { spots.at(it, said.messages) } ?: said.messages.last().id
                                    said.messages.firstOrNull { it.id == id }?.let(::togglePicked)
                                }
                                Box(
                                    Modifier.matchParentSize().onPlaced { cover[0] = it }
                                        .pointerInput(row.key) { detectTapGestures(onTap = { pickAt(it) }, onLongPress = { pickAt(it) }) }
                                        .testTag("select.row"),
                                )
                            }
                        }
                    }
                }
                }
                // The PC's Jump to latest, once the thread is about a screen up from the newest (the list runs bottom up): Material's floating action
                // button, growing out of the corner above Send and back into it.
                val far by remember { derivedStateOf { listState.firstVisibleItemIndex > 0 && listState.firstVisibleItemIndex >= listState.layoutInfo.visibleItemsInfo.size } }
                // What came in meanwhile, which the button counts as the PC's does (NewArrivals): "Latest", or "3 new".
                val arrivals = remember(chatId) { NewArrivals() }
                var arrived by remember(chatId) { mutableIntStateOf(0) }
                LaunchedEffect(chat.messages, chat.fresh) { arrived = arrivals.update(chat.messages, live = chat.fresh, away = !atBottom()) }
                LaunchedEffect(chatId) {
                    snapshotFlow { listState.firstVisibleItemIndex == 0 && listState.firstVisibleItemScrollOffset < 64 }.collect { if (it) { arrivals.seen(); arrived = 0 } }
                }
                DatePill(listState, rows, Modifier.align(Alignment.TopCenter))
                // Placed by a box of its own: Tip hands its modifier to the tooltip's inner wrapper, where an alignment means nothing.
                Box(Modifier.align(Alignment.BottomEnd).padding(Grid.margin)) {
                    Tip("Jump to latest") {
                        ExtendedFloatingActionButton(
                            text = { Text(if (arrived == 0) "Latest" else "$arrived new") },
                            icon = { Icon(Symbols.ArrowDownward, null) },
                            onClick = { scope.launch { listState.animateScrollToItem(0) } },
                            modifier = Modifier.animateFloatingActionButton(visible = far, alignment = Alignment.BottomEnd).testTag("thread.latest")
                                .semantics { contentDescription = if (arrived == 0) "Jump to latest message" else "Jump to latest, $arrived new messages" },
                        )
                    }
                }
            }
        }
        lifted?.let { held ->
            MessageMenu(
                held, progress = { lift.value },
                // A small tick, as picking one of a row of choices feels; the menu stays up long enough for the pill's bounce to be seen. The thread's own
                // pill waits for the message to land back (ReactionChips' held), then springs in.
                onReact = { emoji ->
                    once {
                        menuState[2] = true
                        haptics.performHapticFeedback(HapticFeedbackType.SegmentTick)
                        OwnReactions.mark(held.message.id, emoji)
                        store.react(chatId, held.message.id, emoji)
                        scope.launch { delay(REACT_BOUNCE_MILLIS); if (lifted === held) closeMenu() }
                    }
                },
                // The menu goes down as every emoji comes up, as Google Messages' smile+ does.
                onMore = { once { reactingWithAny = held.message; closeMenu() } },
                onDismiss = { closeMenu() },
            )
        }
    }
    reactingWithAny?.let { message ->
        EveryReactionSheet(
            onPick = { emoji ->
                reactingWithAny = null
                haptics.performHapticFeedback(HapticFeedbackType.SegmentTick)
                OwnReactions.mark(message.id, emoji)
                store.react(chatId, message.id, emoji)
            },
            onDismiss = { reactingWithAny = null },
        )
    }

    if (actions) ChatActionsSheet(store, chat, onDismiss = { actions = false }, onLeave = onBack,
        onRepeats = if (chat.hermes && store.canRepeat) ({ actions = false; repeating = "" }) else null)
    // A Hermes thread's repeats: the list ([repeating] empty), or a new one with the composer's words (Send later's Repeat).
    repeating?.let { words ->
        RepeatsSheet(store, chat, prompt = words.ifEmpty { null }, onMade = { if (words.isNotEmpty()) putText("") }, onDismiss = { repeating = null })
    }
    // A photo opened from Details opens over the grid, growing out of its tile and going back into it, as the PC's gallery opens one.
    if (details) DetailsSheet(store, chat, chat.members.firstOrNull { it.chatId == via?.chatId } ?: via ?: chat.automaticRoute,
        onView = { viewing = it }, onMore = { details = false; actions = true }, onDismiss = { details = false }, places = tilePlaces, viewing = viewed)
    viewing?.let { id ->
        MediaViewer(store, chat, id, onClose = { viewing = null; viewed = null },
            placeOf = { m ->
                // On the screen: the sheet is a window of its own, which need not start where the viewer's does.
                (if (details) tilePlaces[m] else photoPlaces[m])?.takeIf { it.isAttached }
                    // As much of it as shows (a tile at the grid's edge is cut), moved from its own window to the screen.
                    ?.let { it.boundsInWindow().translate(it.localToScreen(androidx.compose.ui.geometry.Offset.Zero) - it.localToWindow(androidx.compose.ui.geometry.Offset.Zero)) }
                    ?.takeIf { it.width > 0f && it.height > 0f }
            },
            onShowing = { viewed = it },
            actions = ViewerActions(
                options = ::optionsOf,
                react = { message, emoji -> OwnReactions.mark(message.id, emoji); store.react(chatId, message.id, emoji) },
                delete = { message, everyone -> deleting = message to everyone },
                info = { message -> info = message.id },
            ))
    }
    // A delete is asked once more: for everyone it cannot be taken back, and the service tells the others.
    deleting?.let { (message, everyone) ->
        AlertDialog(
            onDismissRequest = { deleting = null },
            title = { Text(if (everyone) "Delete for everyone?" else "Delete this message?") },
            text = { Text(if (everyone) "It's taken back for everyone in the conversation." else "It goes from this conversation on your devices. The others still have it.") },
            confirmButton = { TextButton(onClick = { deleting = null; store.deleteMessages(chatId, listOf(message.id), everyone, counted = false) }, Modifier.testTag("message.delete.confirm")) { Text("Delete") } },
            dismissButton = { TextButton(onClick = { deleting = null }) { Text("Cancel") } },
        )
    }
    // The picked messages' delete, asked once for the lot. Each goes under its own operation, one after another; one whose outcome is not known is never
    // asked again by itself (the service's words for it come as a notice), and the ones that did not go are counted plainly at the end.
    deletingPicked?.let { (ids, everyone) ->
        val n = ids.size
        AlertDialog(
            onDismissRequest = { deletingPicked = null },
            title = { Text(if (n == 1) (if (everyone) "Delete for everyone?" else "Delete this message?") else if (everyone) "Delete $n messages for everyone?" else "Delete $n messages?") },
            text = {
                Text(
                    if (everyone) (if (n == 1) "It's taken back for everyone in the conversation." else "They're taken back for everyone in the conversation.")
                    else if (n == 1) "It goes from this conversation on your devices. The others still have it."
                    else "They go from this conversation on your devices. The others still have them.",
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    deletingPicked = null
                    picked = null
                    store.deleteMessages(chatId, ids, everyone)
                }, Modifier.testTag("select.delete.confirm")) { Text("Delete") }
            },
            dismissButton = { TextButton(onClick = { deletingPicked = null }) { Text("Cancel") } },
        )
    }
    info?.let { id -> chat.messages.firstOrNull { it.id == id }?.let { message -> MessageInfoSheet(chat, message, onDismiss = { info = null }) } }
    // Follows the messages as they change, so one taken away here leaves the sheet at once; gone with the last of them.
    reactionsOf?.let { ids ->
        val messages = chat.messages.filter { it.id in ids && it.reactions.isNotEmpty() }
        if (messages.isEmpty()) reactionsOf = null
        else {
            val removable by androidx.compose.runtime.produceState(emptyMap<String, Set<String>>(), ids) {
                value = messages.associate { message -> message.id to optionsOf(message).await()?.removeReactions.orEmpty().toSet() }
            }
            ReactionsSheet(messages, removable, onRemove = { messageId, emoji ->
                if (emoji in removable[messageId].orEmpty()) store.react(chatId, messageId, emoji, removeOnly = true)
            }, onDismiss = { reactionsOf = null })
        }
    }
}

/** The words a message carries, for Copy; null for one that has none (a photo alone, a voice message, a call). */

internal fun wordsOf(message: Message): String? = when (val body = message.body) {
    is Body.Text -> body.text
    is Body.Photo -> body.caption
    is Body.Link -> body.text
    is Body.File -> body.text
    is Body.Code -> body.text
    is Body.Call, is Body.VoiceNote -> null
}?.takeIf { it.isNotBlank() }

@Composable
private fun Header(chat: Chat, ring: Color, onDetails: () -> Unit) {
    // A merge's linked conversations, counted. A text merged with only its own call record links one, which is nothing to
    // count: the PC's badge hides at one too.
    val linked = if (chat.merged && !chat.group) linkedCount(chat) else 0
    Row(verticalAlignment = Alignment.CenterVertically) {
        // Room above and below for the badge, which reaches past the circle: the bar's title slot would cut it off. Not the
        // merged link mark when the count beside the number shows it: two link marks a finger apart.
        ChatAvatar(chat, Grid.avatar, ring, Modifier.padding(vertical = 4.dp).testTag("bar.avatar"), showBadge = linked <= 1)
        Spacer(Modifier.width(12.dp))
        Column(Modifier.testTag("bar.title")) {
            Text(chat.title, style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
            val subtitle = headerLine(chat)
            Row(verticalAlignment = Alignment.CenterVertically) {
                if (chat.encrypted) {
                    Icon(Symbols.Lock, null, Modifier.size(12.dp), MaterialTheme.colorScheme.onSurfaceVariant)
                    Spacer(Modifier.width(4.dp))
                }
                Text(
                    if (chat.encrypted) "Private chat · $subtitle" else subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1, overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f, fill = false),
                )
                if (linked > 1) {
                    Spacer(Modifier.width(4.dp))
                    LinkedBadge(linked, onDetails)
                }
            }
        }
    }
}

/** "Today · 5:40 PM" on a new day (the PC's day names), or the time alone after a gap the same day. */
@Composable
private fun WhenLine(row: ThreadRow.When) {
    Text(
        if (row.newDay) "${dayName(row.time.toLocalDate(), com.natvlabs.messagelink.ui.common.LocalMinute.current.toLocalDate())} · ${clockTime(row.time)}" else clockTime(row.time),
        style = MaterialTheme.typography.labelMedium,
        color = MaterialTheme.colorScheme.onSurfaceVariant,
        textAlign = TextAlign.Center,
        modifier = Modifier.fillMaxWidth().padding(top = 20.dp, bottom = 4.dp),
    )
}

/** A page that didn't come while connected: said under the thread, with Try again, which asks once more each time it is tapped. */
@Composable
private fun LoadFailedLine(onRetry: () -> Unit) {
    Column(Modifier.fillMaxWidth().padding(vertical = 8.dp).testTag("thread.load_failed"), horizontalAlignment = Alignment.CenterHorizontally) {
        Text(LOAD_FAILED, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
        TextButton(onClick = onRetry, modifier = Modifier.testTag("thread.load_failed.retry")) { Text("Try again", style = MaterialTheme.typography.labelMedium) }
    }
}

internal const val LOAD_FAILED = "Couldn't load this conversation."

@Composable
private fun NoteLine(words: String, action: Pair<String, String>? = null) {
    if (action == null) {
        Text(
            words,
            style = MaterialTheme.typography.labelMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            textAlign = TextAlign.Center,
            modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp).testTag("thread.note"),
        )
        return
    }
    // A button the line carries, under it as Messenger puts "View buyer profile" beside it; it opens the browser.
    val links = androidx.compose.ui.platform.LocalUriHandler.current
    Column(Modifier.fillMaxWidth().padding(vertical = 8.dp).testTag("thread.note"), horizontalAlignment = Alignment.CenterHorizontally) {
        Text(words, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
        TextButton(onClick = { runCatching { links.openUri(action.second) } }, modifier = Modifier.testTag("thread.note.action")) {
            Text(action.first, style = MaterialTheme.typography.labelMedium)
        }
    }
}

/** The service a merged conversation's messages come by from here, centred as the time lines are: its glyph and name, as Google notes a switch to SMS. */
@Composable
private fun ServiceLine(service: Service) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.Center,
        modifier = Modifier.fillMaxWidth().padding(top = 20.dp, bottom = 4.dp).testTag("thread.service"),
    ) {
        ServiceGlyph(service, MaterialTheme.colorScheme.onSurfaceVariant, size = 14.dp)
        Spacer(Modifier.width(6.dp))
        Text(service.title, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

@Composable
private fun MessageRow(
    /**
     * The conversation is a group's, and this row's message came by an encrypted conversation (its time carries the lock): all the row needs of it, so
     * a new copy of the conversation does not compose the row again.
     */
    group: Boolean, encrypted: Boolean, row: ThreadRow.Said, thread: Color, maxBubble: Dp,
    /** The message a quote's tap went to, flashed where it is. */
    spotlight: String?,
    /** How far the row has opened, while it opens; the receipt folding away ([folding]) and how far it has gone ([fold]). Read as it lays out and draws. */
    opening: (() -> Float)?, folding: Status?, fold: () -> Float,
    /** The typing bubble's height this row grows from as it takes the bubble's place, its dots fading as it does; 0: it grows from nothing. */
    openFrom: Int = 0,
    /** The thread's swipe left, and whether the times are out; [pull]: this row's swipe right, null where it takes none; [spots]: a group's parts. */
    reveal: Reveal, times: Boolean, pull: Pull?, spots: TileSpots,
    /** The message the long-press menu holds up: its copy is drawn there, so its place here stays empty. */
    lifted: String?,
    /** The conversation is the server's own, so a reaction that changes is a change (ReactionChips). */
    live: Boolean,
    /** A long press: the message, where its bubble (or photo) sits, the shape its lift casts a shadow in, and that drawn again for the menu. */
    onLongPress: (Message, LayoutCoordinates?, Shape?, @Composable () -> Unit) -> Unit,
    onQuote: (String) -> Unit, onOpen: (String) -> Unit = {},
    /** A tap on the bubble, by its message (the row's newest): it shows or hides that message's receipt ([tapped]). */
    onTap: (String) -> Unit = {}, tapped: Boolean = false,
    /** A double tap on the bubble or a photo: it likes that message. */
    onLike: (Message) -> Unit = {},
    /** Receipts in words; Google's circles when false (Settings' Delivery status as text). */
    receiptWords: Boolean = true,
    /** The messages picked in selection mode, each drawn with a check; null when not picking. */
    picked: Set<String>? = null,
) {
    // A group is drawn as its newest photo for everything the photos share: who sent it, the time at the edge, the receipt.
    val m = row.messages.last()
    val tap = { onTap(m.id) }
    val photos = row as? ThreadRow.Photos
    val hidden = lifted == m.id && photos == null
    val fill = if (m.outgoing) BubbleColours.sent(m.service, m.route, LocalDark.current) else BubbleColours.received
    val ink = if (m.outgoing) BubbleColours.sentInk(fill) else BubbleColours.receivedInk
    val quoted = (row as? ThreadRow.Item)?.quoted
    // In a group, incoming bubbles start after the sender's picture; their headings start where their words do.
    val bubbleStart = if (group && !m.outgoing) Grid.groupAvatar + 8.dp else 0.dp
    // A run's receipt sits just below its last message, at its trailing edge, and changes in place (Sending to Sent, Delivered, Read). One a new
    // message took (it joined the run) folds away on that message's timeline, giving back its line's height; a row still carrying its own keeps it.
    val status = row.status ?: m.status?.takeIf { tapped && m.outgoing }
    val attention = status?.takeIf { it.asksAttention() }
    val own = status?.takeIf { attention == null }
    val receipt = own ?: folding?.takeIf { attention == null }
    val presence: () -> Float = if (own == null && folding != null) ({ 1f - fold() }) else ({ 1f })
    // The bubble with its reactions: here in the thread, and again (taking no presses, so its words can be selected) in the long-press menu.
    val placed = remember { arrayOfNulls<LayoutCoordinates>(1) }
    val emojiOnly = m.body is Body.Text && quoted == null && m.replyTo == null && bigEmoji(m.body.text)
    @Composable
    fun Stack(modifier: Modifier, press: (() -> Unit)?) = Column(horizontalAlignment = if (m.outgoing) Alignment.End else Alignment.Start, modifier = modifier) {
        // Drawn with none too, so the last one taken away can shrink out. On the far corner of their message and the near
        // one of yours, as Messages for Web and the PC place them, 4 dp in from its edge as on the PC, the badge's top 10 dp
        // over the bubble as Google Messages overlaps its own; wider than the message, they hang past it on the open side.
        val reactions: @Composable ColumnScope.() -> Unit = {
            ReactionChips(
                m.id, m.reactions, live = live && press != null, held = hidden,
                onTap = if (press != null) LocalReactionsTap.current?.let { tapped -> { tapped(listOf(m)) } } else null,
                modifier = Modifier.align(if (m.outgoing) Alignment.Start else Alignment.End).padding(horizontal = 2.dp).liftOnto(10),
            )
        }
        // A photo's words are narrower than the photo: the reactions go on the words' corner, drawn with them.
        val captioned = (m.body as? Body.Photo)?.caption != null
        MessageContent(
            m, row.corners, fill, ink, maxBubble, quoted, group, spotlight == m.id && press != null, press ?: {}, onQuote = { if (press != null) (quoted?.id ?: m.replyTo)?.let(onQuote) },
            onOpen = { onOpen(m.id) }, interactive = press != null, onTap = tap, onDoubleTap = { onLike(m) },
            captionReactions = if (captioned) reactions else null,
        )
        if (!captioned) reactions()
    }
    val press = { onLongPress(m, placed[0], if (emojiOnly) null else row.corners.whole) { Stack(Modifier, null) } }

    // A message being sent, or one arriving at the bottom, opens up: its row grows from nothing (clipped, so the bubble emerges from
    // the bottom edge rather than over the message above), and the thread above glides up as it does. One that replaces the typing bubble grows from
    // the bubble's height instead, the dots fading out where they were as the words fade in, so the two read as one bubble changing.
    Box(
        Modifier
            .layout { measurable, constraints ->
                val placeable = measurable.measure(constraints)
                val open = opening?.invoke() ?: 1f
                val height = (openFrom + (placeable.height - openFrom) * open).roundToInt().coerceAtLeast(0)
                layout(placeable.width, height) { placeable.place(0, height - placeable.height) }
            }
            .then(if (opening != null) Modifier.clipToBounds() else Modifier),
    ) {
    Column(
        horizontalAlignment = if (m.outgoing) Alignment.End else Alignment.Start,
        modifier = Modifier
            .graphicsLayer {
                val open = opening?.invoke() ?: 1f
                val s = 0.94f + 0.06f * open
                scaleX = s; scaleY = s
                // Taking the typing bubble's place, the words come in quicker, crossing the dots as they go.
                alpha = if (openFrom > 0) (open * 2f).coerceAtMost(1f) else open
                // From its own side: a received message grows out of the left, as a sent one does out of the right.
                transformOrigin = TransformOrigin(if (m.outgoing) 1f else 0f, 1f)
            }
            .fillMaxWidth().padding(top = if (row.corners.joinAbove) Grid.runGap else Grid.groupGap),
    ) {
        row.heading?.let { heading ->
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.padding(start = bubbleStart + Grid.bubblePadH, bottom = 4.dp),
            ) {
                Text(heading, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
        // Sent bubbles slide left by the whole of the swipe to make room for their time; received ones, already clear of it, only lean with it.
        val shift = Modifier.graphicsLayer { translationX = -reveal.offset * if (m.outgoing) 1f else 0.15f }
        Box(Modifier.fillMaxWidth(), contentAlignment = if (m.outgoing) Alignment.BottomEnd else Alignment.BottomStart) {
            // A picked message's check sits beside it on its open side, in the room every bubble leaves there (Grid.bubbleFarGap); a group's photos carry
            // theirs on their own tiles.
            val mark = photos == null && picked?.contains(m.id) == true
            Row(verticalAlignment = Alignment.Bottom, modifier = shift) {
                if (mark && m.outgoing) {
                    PickMark(Modifier.align(Alignment.CenterVertically), thread)
                    Spacer(Modifier.width(8.dp))
                }
                if (group && !m.outgoing) {
                    Box(Modifier.width(Grid.groupAvatar)) { if (row.avatar) m.sender?.let { PersonAvatar(it, Grid.groupAvatar) } }
                    Spacer(Modifier.width(8.dp))
                }
                Box {
                    // The reply arrow waits behind the bubble and grows into view as the bubble is pulled off it, filling once letting go would reply.
                    if (pull != null) Box(Modifier.matchParentSize(), contentAlignment = Alignment.CenterStart) { ReplyArrow(pull) }
                    // Photos sent together move as one block with the swipe; each of them lifts into the menu on its own.
                    if (photos != null) PhotoGroup(
                        photos.messages, row.corners, maxBubble, fill, ink, group, picked,
                        lifted = lifted, spotlight = spotlight, live = live, spots = spots, onOpen = onOpen, onTap = tap, onLongPress = onLongPress,
                        modifier = Modifier.graphicsLayer { translationX = pull?.offset ?: 0f }, onLike = onLike,
                    ) else Stack(
                        Modifier.onPlaced { placed[0] = it }.graphicsLayer {
                            translationX = pull?.offset ?: 0f
                            alpha = if (hidden) 0f else 1f
                        },
                        press,
                    )
                }
                if (mark && !m.outgoing) {
                    Spacer(Modifier.width(8.dp))
                    PickMark(Modifier.align(Alignment.CenterVertically), thread)
                }
            }
            if (times) EdgeTime(m, encrypted, reveal, Modifier.align(Alignment.CenterEnd))
        }
        // The receipt sits just below the message (and below its reactions), in the thread's quiet ink: in words, as the PC
        // writes them, or Google's circles with Delivery status as text off, in from the bubble's trailing edge. Its height
        // folds away with it, so the thread moves once rather than dropping when the send's animation ends; one status gives
        // way to the next in place.
        val below = shift.layout { measurable, constraints ->
            val placeable = measurable.measure(constraints)
            val p = presence().coerceIn(0f, 1f)
            val top = ReceiptGap.roundToPx()
            layout(placeable.width, ((placeable.height + top) * p).roundToInt()) { placeable.placeWithLayer(0, top) { alpha = p } }
        }
        if (receipt != null && receiptWords) androidx.compose.animation.Crossfade(
            receipt, label = "receipt", animationSpec = MaterialTheme.motionScheme.fastEffectsSpec(),
            modifier = below.padding(end = Grid.bubblePadH).testTag("status"),
        ) { said -> Text(statusWord(said), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        else if (receipt != null) ReceiptMark(receipt, below.padding(end = Grid.bubblePadH - 2.dp))
        // A send this phone made that was certainly not sent: Not sent with why, and Retry, Edit and Remove, where the message is.
        val notSent = m.notSent?.takeIf { attention == Status.Failed }
        if (notSent != null) NotSentUnder(notSent, maxBubble, shift)
        // Words that ask for attention stay below the message they belong to, in the error colour, as Google Messages shows a failure.
        else if (attention != null) Text(
            statusWord(attention), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.error,
            modifier = shift.padding(top = 4.dp).testTag("status"),
        )
        // Who has read this far, at the thread's right edge on anyone's message (the PC's ReadFaces): it moves with the swipe that shows the times.
        val readers = if (group) row.messages.flatMap { it.readBy }.distinctBy { it.id } else emptyList()
        if (readers.isNotEmpty()) ReadFaces(
            readers, m.chatId ?: "", m.id,
            Modifier.align(Alignment.End).graphicsLayer { translationX = -reveal.offset }.padding(top = 4.dp, end = 4.dp, bottom = 2.dp).testTag("read-faces"),
        )
    }
    if (openFrom > 0 && opening != null) TypingDots(
        MaterialTheme.colorScheme.onSurfaceVariant,
        Modifier.align(if (m.outgoing) Alignment.BottomEnd else Alignment.BottomStart).padding(start = bubbleStart)
            .graphicsLayer { alpha = (1f - opening() * 2.5f).coerceIn(0f, 1f) }.clearAndSetSemantics {},
    )
    }
}

/** Someone typing: their picture in a group, and the dots. */
@Composable
private fun TypingBubble(group: Boolean, person: com.natvlabs.messagelink.model.Person?, modifier: Modifier) {
    Row(verticalAlignment = Alignment.Bottom, modifier = modifier.fillMaxWidth().padding(top = Grid.groupGap)) {
        if (group) {
            Box(Modifier.width(Grid.groupAvatar)) { person?.let { PersonAvatar(it, Grid.groupAvatar) } }
            Spacer(Modifier.width(8.dp))
        }
        TypingDots(MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

/**
 * A row that opens on another's timeline ([progress], null: simply there): it grows from [from] px to its height, its content kept at the bottom and
 * clipped, so it emerges from the bottom edge as the thread above glides up. [grows]: it also fades and scales in from its start corner as a message
 * does. [measured] is told its full height each time it is measured.
 */
private fun Modifier.opens(progress: (() -> Float)?, from: Int = 0, measured: ((Int) -> Unit)? = null, grows: Boolean = false): Modifier {
    if (progress == null) return this
    return this
        .layout { measurable, constraints ->
            val placeable = measurable.measure(constraints)
            measured?.invoke(placeable.height)
            val open = progress().coerceIn(0f, 1f)
            val height = (from + (placeable.height - from) * open).roundToInt().coerceAtLeast(0)
            layout(placeable.width, height) { placeable.place(0, height - placeable.height) }
        }
        .clipToBounds()
        .graphicsLayer {
            val open = progress().coerceIn(0f, 1f)
            alpha = open
            if (grows) {
                val s = 0.94f + 0.06f * open
                scaleX = s; scaleY = s
                transformOrigin = TransformOrigin(0f, 1f)
            }
        }
}

/** Something that opens on a new message's timeline: the row ([owner]) it came with, and how far that has opened. */
private class Opening(val owner: String, val progress: () -> Float)

/** A receipt folding away as a new message takes it: the message it was on, what it said, how far it has gone, and what took it. */
private class Leaving(val id: String, val status: Status, val progress: () -> Float, val owner: String)

/** The typing bubble's state: whether it is in the thread, how far open, its full height when last measured, and whose it is. */
@Stable
private class TypingRow(typer: com.natvlabs.messagelink.model.Person?, var seenIncoming: String?) {
    var shown by mutableStateOf(typer != null)
    val open = Animatable(if (typer != null) 1f else 0f)
    var height = 0
    var person by mutableStateOf(typer)
    /** The typing a message has already answered (who, and what they were doing), so it does not open the bubble again. */
    var answered: Any? = null
    fun visibleHeight() = (height * open.value.coerceIn(0f, 1f)).roundToInt()
}

/** The [Leaving.owner] of a receipt a send folds away. */
private const val SEND_OWNER = "send"
/** How long the typing bubble waits after typing ends for the message to take its place, before it closes: typing ends a moment before the message comes. */
private const val TYPING_HANDOVER_MILLIS = 1500L
/** At most this many rows that came in at once open together; more is a page giving way to another, which simply appears. */
private const val OPENING_TOGETHER = 6

/**
 * The sign that a conversation with no copy on the phone is loading (Chat.loaded): its thread is empty until the page comes whole, and the sign shows only
 * once that has taken over [LOADING_SIGN_MILLIS], so a quick page comes with none.
 */
@Composable
internal fun ThreadLoading(chatId: String, waiting: Boolean, modifier: Modifier) {
    var slow by remember(chatId) { mutableStateOf(false) }
    LaunchedEffect(chatId, waiting) {
        slow = false
        if (waiting) { delay(LOADING_SIGN_MILLIS); slow = true }
    }
    if (waiting && slow) LoadingIndicator(modifier.testTag(THREAD_LOADING_TAG))
}

/** How long an empty thread waits for its page before showing it is loading: the Windows app's RevealLimit. */
internal const val LOADING_SIGN_MILLIS = 700L
internal const val THREAD_LOADING_TAG = "thread.loading"

/** A message's time at the thread's edge, after the lock in an encrypted conversation: drawn only while the thread is swiped left, sliding in with it. */
@Composable
private fun EdgeTime(message: Message, locked: Boolean, reveal: Reveal, modifier: Modifier) {
    val ink = MaterialTheme.colorScheme.onSurfaceVariant
    Row(
        verticalAlignment = Alignment.CenterVertically,
        // A glance for the eye, gone when the finger lifts; TalkBack is not walked through it.
        modifier = modifier.clearAndSetSemantics {}.graphicsLayer {
            val p = (reveal.offset / reveal.distance).coerceIn(0f, 1f)
            alpha = p
            translationX = (1f - p) * 24.dp.toPx()
        },
    ) {
        if (locked) {
            Icon(Symbols.Lock, null, Modifier.size(12.dp), ink)
            Spacer(Modifier.width(4.dp))
        }
        Text(clockTime(message.time), style = MaterialTheme.typography.labelSmall, color = ink)
    }
}

@Composable
private fun ReplyArrow(pull: Pull) {
    val rest = MaterialTheme.colorScheme.surfaceContainerHigh
    val armed = MaterialTheme.colorScheme.primaryContainer
    val ink = MaterialTheme.colorScheme.onSurfaceVariant
    Icon(
        Symbols.Reply, null, tint = ink,
        modifier = Modifier
            .padding(start = 4.dp)
            .size(32.dp)
            .graphicsLayer {
                val p = (pull.offset / ReplyThreshold.toPx()).coerceIn(0f, 1f)
                alpha = p
                scaleX = 0.5f + 0.5f * p; scaleY = scaleX
            }
            .drawBehind { drawCircle(if (pull.armed) armed else rest) }
            .padding(6.dp),
    )
}

/** How far a swipe left goes before it holds: the width of a time with its lock, and a gap. */
private val RevealDistance = 72.dp
/** How far a bubble is pulled right before letting go replies. */
private val ReplyThreshold = 64.dp
/** How long the menu stays up after a reaction is chosen: the pill's bounce, seen before the menu goes down. */
private const val REACT_BOUNCE_MILLIS = 180L

/** The thread's swipe left: how far it has gone, after resistance. Rows read it while drawing, so a drag redraws them without composing them again. */
@Stable
private class Reveal(val distance: Float) {
    var offset by mutableFloatStateOf(0f)
    var settling: Job? = null
}

/** One message's swipe right: how far the bubble has come, and whether letting go now replies. */
@Stable
private class Pull {
    var offset by mutableFloatStateOf(0f)
    var armed by mutableStateOf(false)
    var settling: Job? = null
}

/** Past its limit a swipe still follows the finger, at a fifth of the pace, so it holds without stopping dead. */
private fun resisted(travel: Float, limit: Float) = if (travel <= limit) travel else limit + (travel - limit) * 0.2f

/**
 * Both swipes, on one row (the margins included): the first move decides which. Left, or any move while the times are still out, slides the thread's times
 * in; right on a message that takes one pulls it towards a reply, with the threshold's tick, and letting go past it replies. Both spring back. A vertical
 * move is left to the list, a long press to the bubble, and a swipe from the screen's edge to the system's back. [onReply] is told where in the row the
 * finger went down, for the photo of a group it started on.
 */
private fun Modifier.threadSwipe(
    key: String, reveal: Reveal, pull: Pull?, haptics: HapticFeedback, scope: CoroutineScope, onReply: (Offset) -> Unit,
) = pointerInput(key, reveal, pull) {
    val threshold = ReplyThreshold.toPx()
    var travel = 0f
    var decided = false
    var replying = false
    var start = Offset.Zero
    // [ended]: let go, not taken away by the system (a cancel past the threshold is no reply).
    fun settle(ended: Boolean) {
        val pulled = pull
        if (replying && pulled != null) {
            if (pulled.armed && ended) onReply(start)
            pulled.armed = false
            pulled.settling = scope.launch {
                animate(pulled.offset, 0f, animationSpec = spring(Spring.DampingRatioLowBouncy, Spring.StiffnessMedium)) { v, _ -> pulled.offset = v }
            }
        } else if (reveal.offset > 0f) {
            reveal.settling = scope.launch {
                animate(reveal.offset, 0f, animationSpec = spring(Spring.DampingRatioNoBouncy, Spring.StiffnessMediumLow)) { v, _ -> reveal.offset = v }
            }
        }
    }
    detectHorizontalDragGestures(
        onDragStart = { at ->
            decided = false
            start = at
            reveal.settling?.cancel()
            pull?.settling?.cancel()
        },
        onDragEnd = { settle(ended = true) },
        onDragCancel = { settle(ended = false) },
    ) { change, dx ->
        if (!decided) {
            decided = true
            replying = dx > 0 && pull != null && reveal.offset == 0f
            travel = if (replying) pull!!.offset else -reveal.offset
            // The drag starts once past the touch slop, with what lies beyond it as its first move: back by both to where the finger went down.
            start = Offset(start.x - (viewConfiguration.touchSlop + kotlin.math.abs(dx)) * kotlin.math.sign(dx), start.y)
        }
        change.consume()
        travel += dx
        if (replying) {
            val pulled = pull!!
            val past = travel >= threshold
            if (past != pulled.armed) {
                pulled.armed = past
                if (past) haptics.performHapticFeedback(HapticFeedbackType.GestureThresholdActivate)
            }
            pulled.offset = resisted(travel.coerceAtLeast(0f), threshold)
        } else reveal.offset = resisted((-travel).coerceAtLeast(0f), reveal.distance)
    }
}

/** Tells [onTouch] each time a finger comes down here (a tap, a scroll, the composer). It only watches; every gesture still reaches what is under it. */
private fun Modifier.touches(key: String, onTouch: () -> Unit) = pointerInput(key) {
    awaitEachGesture {
        awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
        onTouch()
    }
}

/**
 * Tells [onRest] where a finger came down once it has rested there [ASK_AHEAD_MILLIS] without lifting or moving off: a long press (or a swipe from rest)
 * may follow. A tap, or a scroll that starts on the row, is past before then. It only watches; every gesture still reaches the row and the list.
 */
private fun Modifier.askAhead(key: String, onRest: (Offset) -> Unit) = pointerInput(key) {
    awaitEachGesture {
        val down = awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
        val ended = withTimeoutOrNull(ASK_AHEAD_MILLIS) {
            while (true) {
                val change = awaitPointerEvent(PointerEventPass.Initial).changes.firstOrNull { it.id == down.id } ?: break
                if (!change.pressed || (change.position - down.position).getDistance() > viewConfiguration.touchSlop) break
            }
        }
        if (ended == null) onRest(down.position)
    }
}

/** Lifts the reaction pills onto the bubble's lower edge, taking up only what shows below it. */
private fun Modifier.liftOnto(by: Int) = layout { measurable, constraints ->
    val placeable = measurable.measure(constraints)
    val lift = by.dp.roundToPx()
    layout(placeable.width, (placeable.height - lift).coerceAtLeast(0)) { placeable.place(0, -lift) }
}

/** [words] after what [now] holds, on a line of their own. */
internal fun joinedWords(now: String, words: String) = if (now.isBlank()) words else now.trimEnd() + "\n" + words

/**
 * A Send later taken back while a message is edited: its words join what the edit set aside, with [answered] and its conversation unless a reply was set
 * aside already, else [route], the conversation it was to go through, as the composer takes one back outside an edit.
 */
internal fun com.natvlabs.messagelink.model.MessageEdit.takingBack(words: String, answered: com.natvlabs.messagelink.model.DraftReply?, route: String?) =
    copy(
        setAside = joinedWords(setAside, words),
        setAsideReply = setAsideReply ?: answered,
        setAsideVia = if (setAsideReply != null) setAsideVia else answered?.chatId ?: route ?: setAsideVia,
    )

/** A message waiting to go: the PC's "Scheduled for 8:00 PM" with Send now, Edit and Cancel. */
@Composable
private fun ScheduledMessage(
    message: Message, maxBubble: Dp, onSendNow: () -> Unit, onCancel: () -> Unit, editable: Boolean, onEdit: () -> Unit,
    /** A photo or clip of it, opened full screen as a sent one is; [viewed], the one on show there, whose place stays empty. */
    onOpen: (String) -> Unit, viewed: String?,
) {
    // Outlined in the accent rather than the sent bubble's container, which in dark sits too near the thread to mark an edge.
    val colour = MaterialTheme.colorScheme.primary
    val shape = Corners(outgoing = true, joinAbove = false, joinBelow = false).whole
    val notSent = message.scheduled != Scheduled.Waiting && message.scheduled != Scheduled.Scheduling && message.scheduled != Scheduled.Sending
    Column(horizontalAlignment = Alignment.End, modifier = Modifier.fillMaxWidth().padding(top = Grid.groupGap)) {
        // Its photos and files first, drawn as a sending message's are (photos that go together as one block), then its words.
        if (message.scheduledFiles.isNotEmpty()) {
            val fill = BubbleColours.sent(message.service, message.route, LocalDark.current)
            val fileInk = BubbleColours.sentInk(fill)
            val corners = Corners(outgoing = true, joinAbove = false, joinBelow = false)
            Column(horizontalAlignment = Alignment.End, verticalArrangement = Arrangement.spacedBy(Grid.runGap), modifier = Modifier.testTag("scheduled.files")) {
                photoRuns(message.scheduledFiles).forEach { run ->
                    if (run.size > 1) PhotoGroup(run, corners, maxBubble, fill, fileInk, group = false, picked = null, lifted = viewed, spotlight = null, live = false,
                        spots = null, onOpen = onOpen, onTap = {}, onLongPress = { _, _, _, _ -> })
                    else Box(Modifier.graphicsLayer { alpha = if (viewed == run.single().id) 0f else 1f }) {
                        MessageContent(run.single(), corners, fill, fileInk, maxBubble, quoted = null, group = false, highlight = false, onLongPress = {}, onQuote = {},
                            onOpen = { onOpen(run.single().id) })
                    }
                }
            }
        }
        val words = (message.body as? Body.Text)?.text.orEmpty()
        if (words.isNotEmpty() || message.scheduledFiles.isEmpty()) Surface(
            color = colour.copy(alpha = 0.14f),
            shape = shape,
            border = BorderStroke(1.5.dp, if (notSent) MaterialTheme.colorScheme.error else colour),
            modifier = Modifier.widthIn(max = maxBubble).padding(top = if (message.scheduledFiles.isEmpty()) 0.dp else Grid.runGap),
        ) {
            Text(
                words,
                style = MaterialTheme.typography.bodyLarge,
                modifier = Modifier.padding(horizontal = Grid.bubblePadH, vertical = Grid.bubblePadV),
            )
        }
        val ink = if (notSent) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(top = 6.dp).widthIn(max = maxBubble)) {
            Icon(if (notSent) Symbols.ErrorOutline else Symbols.Schedule, null, Modifier.size(14.dp), ink)
            Spacer(Modifier.width(4.dp))
            Text(scheduledWords(message), style = MaterialTheme.typography.labelSmall, color = ink)
        }
        // Nothing to do while it is asked of the server or on its way: the server holds it then, and nothing takes it back.
        if (message.scheduled == Scheduled.Scheduling || message.scheduled == Scheduled.Sending) return@Column
        // A text button's label sits 12 dp inside it; the row reaches out by that much so the last label ends on
        // the margin like the bubble above it.
        Row(Modifier.layout { measurable, constraints ->
            val inset = 12.dp.roundToPx()
            val placeable = measurable.measure(constraints.copy(maxWidth = constraints.maxWidth + inset))
            layout(placeable.width - inset, placeable.height) { placeable.place(0, 0) }
        }) {
            TextButton(onClick = onCancel) { Text("Cancel") }
            TextButton(onClick = onEdit, enabled = editable) { Text("Edit") }
            // One the server never confirmed is asked for again under its first request, so it is made once.
            TextButton(onClick = onSendNow) { Text(if (message.scheduled == Scheduled.Unconfirmed) "Try again" else "Send now") }
        }
    }
}

// How many rows past the top of the screen have their photos made ready.
private const val AHEAD_ROWS = 8

/** What the server was asked a message offers, and when; [answer] is null when it could not say. */
private class AskedOptions(val message: Message, val at: Long) {
    lateinit var answer: Deferred<MessageActionOptions?>
}

/** How long an answer about what a message offers is used again: a press, then its swipe or pick, ask once. */
private const val OPTIONS_KEPT_MILLIS = 10_000L
/** How long a long press waits for that answer, if it is not in yet, before the message lifts without it. */
private const val OPTIONS_WAIT_MILLIS = 150L
/** How long a finger rests still on a message before what it offers is asked: past a tap, and a scroll's start, well before the long press. */
private const val ASK_AHEAD_MILLIS = 120L

/**
 * The service's own like, as the PC's /like picks it: ❤️ on Instagram, 👍 elsewhere, or the first reaction offered where that one is not. Null when it is
 * already this person's, or nothing can be added. Its own first: a service may list a reaction as one to add even while it is this person's (the
 * sample server lists all six), and react takes away one it is. Compared without the emoji variation selector, which services write either way.
 */
internal fun likeOf(service: Service, options: MessageActionOptions): String? {
    val preferred = if (service == Service.Instagram) "❤️" else "👍"
    fun bare(emoji: String) = emoji.replace("️", "")
    if (options.removeReactions.any { bare(it) == bare(preferred) }) return null
    return options.addReactions.firstOrNull { bare(it) == bare(preferred) } ?: options.addReactions.firstOrNull { it !in options.removeReactions }
}

/**
 * Whether reading [chat]'s older pages could ask Instagram: one of its conversations is Instagram's, read-only ones included (a merge sends through
 * its others but pages them all). Instagram's every read is made on a real account with limits of its own.
 */
private fun readsInstagram(chat: Chat) =
    (chat.sourceChatIds + chat.id).any { com.natvlabs.messagelink.live.serviceOf(it) == Service.Instagram } || chat.members.any { it.service == Service.Instagram }

/** Older pages a tapped quote's original is looked for in, and how long each page's rows are waited for. */
private const val QUOTE_PAGES = 3
private const val QUOTE_ROWS_MS = 1_500L
const val QUOTE_NOT_LOADED = "The original message isn't loaded. Scroll up to load earlier messages."

/** The quick reactions, in the order the menu shows them; a server may offer others after them. */
private val QuickReactions = listOf("❤️", "😂", "😮", "😢", "🙏", "👍")

/**
 * The reactions a message offers, the long-press menu's and the photo viewer's: only what it names (messages.actionOptions), since a route that cannot
 * carry one would deliver it as a text. Those already on it, to take away, are among them.
 */
internal fun offeredReactions(o: MessageActionOptions?): List<String> =
    o?.let { (QuickReactions + it.addReactions + it.removeReactions).distinct().filter { e -> e in it.addReactions || e in it.removeReactions } }.orEmpty()
