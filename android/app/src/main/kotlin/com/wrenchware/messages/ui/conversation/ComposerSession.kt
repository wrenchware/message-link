package com.wrenchware.messages.ui.conversation

import androidx.compose.runtime.mutableStateOf
import com.wrenchware.messages.live.ComposerRoute
import com.wrenchware.messages.live.WordsBack
import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.DraftReply
import com.wrenchware.messages.model.Member
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.model.MessageEdit
import com.wrenchware.messages.model.OutgoingFile
import com.wrenchware.messages.model.Route
import com.wrenchware.messages.model.Service
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import java.time.LocalDateTime

/** What the composer asks of the inbox (InboxStore on the phone, a recording fake in the checks). */
interface ComposerPort {
    fun chat(id: String): Chat?
    /** The draft of [id] changed; [route]: what a merge's composer sends with as it changed (Drafts.set). */
    fun setDraft(id: String, text: String, reply: DraftReply? = null, route: ComposerRoute? = null)
    /** What merge [id]'s composer sends with changed to [route]: words typed while it had none are filed under the one it has now. */
    fun composerRoute(id: String, route: ComposerRoute)
    /** Shares the draft of [id] at once; an open composer's route still holds (Drafts.keep). */
    fun keepDraft(id: String)
    /** [id]'s composer is on no screen now: its draft is shared at once, and goes by no composer's route (Drafts.left). */
    fun composerLeft(id: String)
    fun composing(chatId: String, via: Member, text: String)
    fun composerCleared(chatId: String)
    fun send(chatId: String, text: String, via: Member, replyTo: String?): String
    fun sendFiles(chatId: String, files: List<OutgoingFile>, caption: String, via: Member): List<String>
    fun schedule(chatId: String, text: String, due: LocalDateTime, via: Member, replyTo: String?, files: List<OutgoingFile>)
    /** Send later takes photos and files too (a server of protocol 37); otherwise words only. */
    val schedulesFiles: Boolean
    fun saveEdit(chatId: String, edit: MessageEdit, words: String)
    suspend fun fileRefusal(chatId: String, via: Member, file: OutgoingFile): String?
    /** As [fileRefusal], for a file described without its bytes. */
    suspend fun fileRefusal(chatId: String, via: Member, file: com.wrenchware.messages.protocol.AttachmentMeta): String?
    fun prepareFiles(chatId: String, via: Member, files: List<OutgoingFile>)
}

/**
 * The composer's box as the screen keeps it in its saved state, which outlives Android ending the app: its words, and the message whose edit they are
 * ([editMark]), so an edit's words left in the box after the app ended are told from the draft.
 */
interface ComposerBox {
    val text: String
    fun put(text: String)
    var editMark: String?
}

/**
 * One conversation's composer: its words as shared and noted as typing, the reply and the route, an edit and what it set aside, words given back,
 * shares, files and their checks, Send later, and what Send does. Kept by InboxStore, so files, a Send later time and an edit outlive a turn of the phone
 * rather than going without a word; what a visit holds (the reply, the route, the words the app put in) starts again with each screen
 * ([visit]), from the draft as every device shares it. The screen binds its field ([ComposerBox]) and draws.
 */
class ComposerSession(
    private val chatId: String, private val port: ComposerPort, private val now: () -> LocalDateTime = LocalDateTime::now,
    /** Runs its work once the frame being applied is done (the main thread's next turn). */
    private val afterFrame: (() -> Unit) -> Unit,
) {
    /** Editing a message of this account's: its words are in the box, and what the box held is set aside and comes back however the edit ends. */
    val edit = mutableStateOf<MessageEdit?>(null)
    /** Files picked for the next send, until they are sent or taken away. Not across the app ending: the bytes are not kept on disk. */
    val attached = mutableStateOf<List<OutgoingFile>>(emptyList())
    /** When the next send goes (Send later), chosen with a long press on Send. */
    val schedule = mutableStateOf<LocalDateTime?>(null)
    /** The message the next send answers, kept with the draft as the PC keeps it. */
    val reply = mutableStateOf<DraftReply?>(null)
    private val route = mutableStateOf<Member?>(null)
    // The route was the person's (Send using, a reply's conversation, one given back), not the merge's own: kept while the merge's own waits.
    private var picked = false
    /**
     * The member the next send goes through; null in a merge whose route waits on its look-back with none picked (Chat.routeWait): nothing goes
     * until there is one, and Send says to choose a service in Send using, as the PC chooses none until then.
     */
    var via: Member?
        get() = route.value
        set(value) = takeRoute(value, picked = value != null)

    // A reply's conversation, held only while the reply is: cancelled, the route is the merge's own again, which while it waits is none.
    private fun hold(member: Member) = takeRoute(member, picked = false)

    // The one place the route changes. In a merge the drafts are told, so its draft is filed under the route the composer has, as the PC's composer
    // files its draft under the route it opens, and words typed while it had none are filed once it has one.
    private fun takeRoute(member: Member?, picked: Boolean) {
        val had = route.value?.chatId
        route.value = member
        this.picked = picked
        if (member?.chatId != had) draftRoute()?.let { port.composerRoute(chatId, it) }
    }

    // What the composer sends with, said with each change of its draft: in a merge, none while its route waits with none picked. Only while a
    // screen shows it: closed, its draft goes where a draft with no composer goes.
    private fun draftRoute(): ComposerRoute? {
        if (screens == 0 || latest()?.merged != true) return null
        val member = via ?: return ComposerRoute.Waiting
        return member.chatId?.let { ComposerRoute.Via(it) }
    }

    private var box: ComposerBox? = null
    private var shown: Chat? = null
    // Words the app put in (a draft given back, a share, a message taken back to edit) are shared as the draft but are not the person typing.
    private var putIn: String? = null
    // The words an edit set aside, as they came back: no change to the draft either.
    private var editEnded: String? = null
    // What the box held at the last change seen, to tell typing from words put in.
    private var typed = ""
    // The files each route already took, by the file itself: a chip added asks about itself alone, rather than every chip before it being asked again.
    private val filesTaken = HashMap<Triple<String?, Service, Route?>, MutableSet<OutgoingFile>>()

    // The conversation as the screen last drew it.
    private fun latest(): Chat? = shown

    /** The screen drew [chat]: what a reply, a route and words taken back are judged against. */
    fun drawn(chat: Chat) { shown = chat }

    /**
     * A screen showing [chat] with [box]: the reply saved with the draft (unless its conversation takes no message now, so the composer and its Cancel
     * stay) and its route, from the first frame.
     */
    fun visit(chat: Chat, box: ComposerBox) {
        this.box = box
        shown = chat
        putIn = null
        editEnded = null
        typed = box.text
        filesTaken.clear()
        reply.value = chat.draftReply?.takeIf { memberOf(it, chat)?.blocked == null }
        takeRoute(automatic(chat), picked = false)
    }

    // The screens showing this composer now. Counted rather than flagged: a screen made again (a turn of the phone, one pane to two) can show it before
    // the one it replaces goes, or go first in the same frame.
    private var screens = 0

    /**
     * A screen shows the composer (once it is on screen, after [visit]). The first says its route to the drafts, though it may be no change, as a leaving
     * may have ended the drafts' word on it.
     */
    fun opened() {
        if (screens++ == 0) draftRoute()?.let { port.composerRoute(chatId, it) }
    }

    /**
     * A screen showing the composer went. With none left once the frame is done, the composer has left: its draft is shared then, and the drafts no
     * longer go by its route. Decided after the frame, as a screen replacing this one in the same frame shows it only after this one goes: told at once,
     * a word given back between the two would be filed under the list's route.
     */
    fun left() {
        if (--screens == 0) afterFrame { if (screens == 0) port.composerLeft(chatId) }
    }

    /** [next] in the box, as the app's words. At once, and with no activity told when it empties it: a typing note waiting checks the words before it goes. */
    fun putText(next: String) {
        putIn = next
        box?.put(next)
        // Words put in are never passed to composing; without this, a typing note could go out after Send had emptied the box.
        if (next.isBlank()) port.composerCleared(chatId)
    }

    /** The route a send takes when nothing is being written: a reply's conversation, else the merge's own (MergedRoute); null while that waits. */
    fun automatic(chat: Chat): Member? = memberOf(reply.value, chat) ?: chat.sendRoute

    /**
     * The route follows the automatic one as it moves: held from the first frame, a merge opened before its messages were read would keep a route judged from
     * the list's previews alone. Not while something is written or attached, as the PC's AutomaticRouteMayMove holds it. While the merge's own waits on
     * its look-back, a route that was only the previews' guess goes, words or not, and one the person picked stays; with no route at all, the one that
     * comes is taken whatever is written.
     */
    fun follow(automatic: Member?, writing: Boolean) {
        when {
            automatic == null -> if (!picked) takeRoute(null, picked = false)
            route.value == null || !writing && attached.value.isEmpty() -> takeRoute(automatic, picked = false)
        }
    }

    /**
     * Words of a Send later the server would not keep, or of a refused message's Edit: after whatever was typed since. While a message is being edited
     * they are what the edit sets aside: put in the box, Save would have made them the message. A refused reply comes back as a reply,
     * through the conversation it was sent to: words alone, Send would make it a plain message, and in a merge it could go through another service.
     */
    fun wordsBack(back: WordsBack) {
        if (back.id != chatId) return
        val editing = edit.value
        if (editing != null) { edit.value = editing.copy(setAside = back.words); return }
        val chat = latest() ?: return
        putText(back.words)
        if (reply.value == null) back.reply?.takeIf { memberOf(it, chat)?.blocked == null }?.let { reply.value = it }
        memberOf(reply.value, chat)?.takeIf { it.blocked == null }?.let(::hold)
            ?: back.via?.let { id -> chat.members.firstOrNull { it.chatId == id } }?.takeIf { it.blocked == null }?.let { via = it }
    }

    /** A reply to [message], through the conversation it came in on; the words of why not when that conversation takes no message now. */
    fun answer(message: Message): String? {
        val preview = com.wrenchware.messages.ui.common.previewOf(message.copy(outgoing = false, sender = null), group = false)
        val chosen = DraftReply(message.id, preview, message.chatId)
        val member = latest()?.let { memberOf(chosen, it) }
        member?.blocked?.let { return it }
        reply.value = chosen
        member?.let(::hold)
        return null
    }

    /** The person cancelled the reply. */
    fun cancelReply() { reply.value = null }

    /** Edit on [message], whose words are [words]: the box is the edit now, and what it held is set aside. */
    fun beginEdit(message: Message, words: String) {
        if (edit.value != null) return
        edit.value = MessageEdit(message.id, words, box?.text.orEmpty(), reply.value)
        box?.editMark = message.id
        reply.value = null
        putText(words)
        // The box is the edit now, whose words are never typing.
        port.composerCleared(chatId)
    }

    /** The edit ends, however it ends: what the box held comes back, with its reply, and in a merge the conversation it was to go through. */
    fun endEdit() {
        val ended = edit.value ?: return
        edit.value = null
        box?.editMark = null
        editEnded = ended.setAside
        putText(ended.setAside)
        reply.value = ended.setAsideReply
        val now = port.chat(chatId) ?: latest() ?: return
        ended.setAsideVia?.takeIf { now.merged }?.let { id -> now.members.firstOrNull { it.chatId == id && it.blocked == null } }?.let { if (reply.value != null) hold(it) else via = it }
    }

    /**
     * The edit and the box only ever stand together. Back here after leaving: the box is the draft again, so the edit goes. Back after Android ended the
     * app: the box still has the edit's words and nothing knows it, so they go, for the draft.
     */
    fun settleEdit(chat: Chat) {
        val session = edit.value
        val mark = box?.editMark
        if (session != null && mark != session.messageId) { edit.value = null; box?.editMark = null }
        else if (session == null && mark != null) { box?.editMark = null; editEnded = chat.draft.orEmpty(); putText(chat.draft.orEmpty()) }
    }

    /** Save: the words why not when an edit can't be saved; an edit that changed nothing just ends. */
    fun saveEdit(): String? {
        val editing = edit.value ?: return null
        val words = box?.text.orEmpty().trim()
        if (editing.saving) return null
        if (words.isEmpty()) return EMPTY_EDIT
        if (words == editing.original.trim()) { endEdit(); return null }
        port.saveEdit(chatId, editing, words)
        return null
    }

    /**
     * The box or the reply changed to [now] and [answering]: shared as the draft (every device's), and the words noted as typing as they change, typed
     * here or put in by the keyboard. The edit going in, and the words set aside coming back, are no change to the draft: only what is typed outside an
     * edit is.
     */
    fun changed(now: String, answering: DraftReply?) {
        if (edit.value != null || now == putIn && now == editEnded) { editEnded = null; typed = now; return }
        port.setDraft(chatId, now, answering, draftRoute())
        if (now != typed && now != putIn) sender()?.let { port.composing(chatId, it, now) }
        typed = now
    }

    /** The member a send goes through as the conversation now lists it; null with no route yet. */
    fun sender(): Member? {
        val route = via ?: return null
        return latest()?.members?.firstOrNull { it.chatId == route.chatId && it.service == route.service } ?: route
    }

    /** What another app shared to this conversation, into the box (or what an edit set aside) after its words, its files with the chips. Its problem, if any. */
    fun share(text: String, files: List<OutgoingFile>, problem: String?): String? {
        val editing = edit.value
        val held = editing?.setAside ?: box?.text.orEmpty()
        val joined = if (held.isBlank()) text else held.trimEnd() + "\n" + text
        if (text.isNotBlank()) editing?.let { edit.value = it.copy(setAside = joined) } ?: putText(joined)
        attached.value = attached.value + files
        return problem
    }

    /** A file can't go as a reply, as on the PC: said as it is attached, rather than the reply dropped without a word at Send. */
    fun noFiles(): String? = if (reply.value != null) NO_REPLY_FILES else null

    /** What their send will need to know, asked while they wait here, so Send shows them at once. */
    fun prepareFiles() { via?.let { port.prepareFiles(chatId, it, attached.value) } }

    /**
     * Against a server below protocol 37 Send later carries words only, so a time and a file can't stand together. Dropped and said at once: left set, it
     * would hide while the file was here, the send would go now, and it would come back to hold the next message.
     */
    fun filesChanged(): String? {
        if (attached.value.isNotEmpty() && schedule.value != null && !port.schedulesFiles) { schedule.value = null; return SEND_LATER_WORDS_ONLY }
        return null
    }

    /**
     * Files with no other copy, with the files already here: those a Send later's Edit took back (one refused, or taken back for a screen that had left, is a Not sent row instead), or
     * what the app's own camera took, whose cache copy is gone once read.
     */
    fun attachKept(files: List<OutgoingFile>) {
        kept += files
        attached.value = attached.value + files.filter { file -> attached.value.none { it === file } }
    }

    // Files with no other copy ([attachKept]): kept by the field whatever the service says of them now (its reason is still said) until sent or taken off.
    // Each leaves this set as it leaves the field.
    private val kept: MutableSet<OutgoingFile> = java.util.Collections.newSetFromMap(java.util.IdentityHashMap())

    /**
     * The service's word on each file, asked once it shows by the field: a file it takes no further leaves again and says why, rather than failing after
     * Send. Asked before it shows, each photo appears a round trip late (325-450 ms over a 300 ms path, sample server --latency). Switching
     * services checks the chips against that service. The words for the first file taken off, if any.
     */
    suspend fun checkFiles(): String? {
        val files = attached.value
        // Every route's, before anything else: a file sent or taken off is held by nothing else, or its bytes would go only with the next file attached.
        filesTaken.values.forEach { set -> set.removeAll { file -> files.none { it === file } } }
        kept.removeAll { file -> files.none { it === file } }
        if (files.isEmpty()) return null
        // Asked once there is a route to ask about (the screen asks again as it comes).
        val route = via ?: return null
        val taken = filesTaken.getOrPut(Triple(route.chatId, route.service, route.route)) { java.util.Collections.newSetFromMap(java.util.IdentityHashMap()) }
        val asking = files.filter { it !in taken }
        if (asking.isEmpty()) return null
        val answers = kotlinx.coroutines.coroutineScope { asking.map { file -> async { file to port.fileRefusal(chatId, route, file) } }.awaitAll() }
        answers.forEach { (file, reason) -> if (reason == null) taken += file }
        val refusals = currentFileRefusals(route, via ?: return null, attached.value, answers)
        if (refusals.isEmpty()) return null
        attached.value = attached.value.filterNot { file -> file !in kept && refusals.any { it.first === file } }
        return refusals.first().second
    }

    /**
     * The largest camera clip the route's service takes, by the server's own word (attachments.filePermission, as [checkFiles] asks of each chip): the
     * camera offers Video only when there is one and stops a clip there, as a clip checkFiles took off would have no other copy. Asked of the
     * camera's most, then of half as much each time, one after another so most routes are asked once or twice; null when it takes none as large as
     * [SMALLEST_CLIP], or no answer came.
     */
    suspend fun clipLimit(): Long? {
        val route = via ?: return null
        var bytes = MAX_CLIP_BYTES
        while (bytes >= SMALLEST_CLIP) {
            if (port.fileRefusal(chatId, route, clip(bytes)) == null) return bytes
            bytes /= 2
        }
        return null
    }

    /** What Send does now, decided from the box, the files, the reply and the time chosen. */
    sealed interface Send {
        /** The edit was saved (or why not, in [problem]). */
        class Edited(val problem: String?) : Send
        /** Nothing goes; the words say why. */
        class Refused(val words: String) : Send
        /** Kept by the server for [due]. */
        class Later(val due: LocalDateTime) : Send
        /** Goes now. */
        data object Now : Send
    }

    fun decide(): Send {
        if (edit.value != null) return Send.Edited(saveEdit())
        if (via == null) return Send.Refused(CHOOSE_ROUTE)
        // Files that came while a reply was chosen (a share, a voice message): nothing goes until one of the two is let go.
        if (attached.value.isNotEmpty() && reply.value != null) return Send.Refused(NO_REPLY_SEND)
        val later = schedule.value ?: return Send.Now
        // A time chosen with files on a server that keeps words only: never sent now instead, which is not what was asked.
        if (attached.value.isNotEmpty() && !port.schedulesFiles) return Send.Refused(FILES_LATER_UNSUPPORTED)
        if (!later.isAfter(now())) return Send.Refused(PAST_TIME)
        return Send.Later(later)
    }

    /** Kept by the server for [due] with the files attached, and the composer emptied. The files come back if the server will not keep them. */
    fun sendLater(due: LocalDateTime) {
        val route = via ?: return
        port.schedule(chatId, box?.text.orEmpty().trim(), due, route, reply.value?.messageId, attached.value)
        putText(""); reply.value = null; attached.value = emptyList(); schedule.value = null
    }

    /** Sent now, and the composer emptied: the ids the new rows are shown under. */
    fun sendNow(): Set<String> {
        val text = box?.text.orEmpty().trim()
        val files = attached.value
        val route = via ?: return emptySet()
        val ids = if (files.isNotEmpty()) port.sendFiles(chatId, files, text, route).toSet() else setOf(port.send(chatId, text, route, reply.value?.messageId))
        putText(""); reply.value = null; attached.value = emptyList(); schedule.value = null
        return ids
    }

    /**
     * A Send later's Edit, its [words] taken back from the server with the message it answered and the conversation it was to go through: they come
     * back to the composer with its time ([due]), to change and schedule again, and with that reply and route unless a reply is chosen already. An edit
     * begun while the server was asked takes them with what it set aside, and they are kept as the draft at once: held only by the edit, they would be lost
     * if the app ended meanwhile. Its [files] join those attached. The words of why the reply can't come back, if any.
     */
    fun takeBack(words: String, answered: DraftReply?, chatOf: String?, due: LocalDateTime?, files: List<OutgoingFile> = emptyList()): String? {
        if (due != null && due.isAfter(now())) schedule.value = due
        attachKept(files)
        val chat = latest() ?: return null
        edit.value?.let { editing ->
            val next = editing.takingBack(words, answered?.takeIf { memberOf(it, chat)?.blocked == null }, chatOf)
            edit.value = next
            port.setDraft(chatId, next.setAside, next.setAsideReply, draftRoute())
            port.keepDraft(chatId)
            return null
        }
        putText(joinedWords(box?.text.orEmpty(), words))
        if (reply.value != null) return null
        val shown = answered?.let { r -> chat.messages.firstOrNull { it.id == r.messageId } }
        when {
            shown != null -> return answer(shown)
            answered != null && memberOf(answered, chat)?.blocked == null -> {
                reply.value = answered
                memberOf(answered, chat)?.let(::hold)
            }
            else -> chat.members.firstOrNull { it.chatId == chatOf && it.blocked == null }?.takeIf { chat.merged }?.let { via = it }
        }
        return null
    }

    /** The files and the Send later time go (the server was left or forgotten); an edit stays with its box. */
    fun dropFiles() {
        attached.value = emptyList()
        schedule.value = null
    }

    companion object {
        /** In a merged conversation a reply goes through the conversation its message came in on, leaving the route chosen as it was (the PC's SelectSendRoute). */
        fun memberOf(answering: DraftReply?, of: Chat): Member? =
            answering?.chatId?.takeIf { of.merged }?.let { id -> of.members.firstOrNull { it.chatId == id } }

        // What a camera clip says of itself to the server (CameraShots writes MP4), at [bytes].
        private fun clip(bytes: Long) = com.wrenchware.messages.protocol.AttachmentMeta("clip.mp4", "video/mp4", bytes)
        /** Below this a clip is too short to be worth Video: the camera offers none. */
        const val SMALLEST_CLIP = 4L * 1024 * 1024

        /** Send with no route yet: a merge whose look-back has not said where the person last wrote, in the PC's words. */
        const val CHOOSE_ROUTE = "Choose a service in Send using."
        const val NO_REPLY_FILES ="Cancel the reply to attach a file."
        const val NO_REPLY_SEND = "A file can't be sent as a reply. Cancel the reply first."
        const val EMPTY_EDIT = "An edit can't leave the message empty. Cancel to keep it as it is."
        const val PAST_TIME = "Choose a time that hasn't passed yet."
        const val FILES_LATER_UNSUPPORTED = "Message Link Server needs an update to send photos and files later. Clear the time to send them now."
        const val SEND_LATER_WORDS_ONLY = "Send later takes words only, so this will send right away."
    }
}
