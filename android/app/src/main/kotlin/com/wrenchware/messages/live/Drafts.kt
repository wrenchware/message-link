package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.model.DraftReply
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonElement

/** The shared rows a draft is written to: the inbox's SharedWriter over its replica, or a fake. */
internal interface DraftWriter {
    /** The row as the phone holds it now, its own writes on their way included (Replica.get). */
    fun row(key: String): JsonElement?
    /** Last writer wins (SharedWriter.set); null deletes the row. */
    fun set(key: String, value: JsonElement?)
    /** A write of [key] is still on its way to the server. */
    fun pending(key: String): Boolean
    /** The server refused the last write of [key]. */
    fun refused(key: String): Boolean
    /** Sends what was written. */
    suspend fun flush()
}

/** What the inbox tells the drafts: whose they are, what the list shows, the messages it holds, and that a row's draft changed. */
internal interface DraftHost {
    /** The profile the shared rows are filed under; null until it is known. */
    val profile: String?
    /** The Messenger account's scope its conversations' drafts are filed under (DraftRows.key); null while it is not known. */
    val messengerScope: String?
    /** The shared rows as they are now. */
    fun view(): SharedView
    /** The provider conversations behind what the list shows as [id]: a merge's members, or the one conversation. */
    fun membersOf(id: String): List<String>
    /** The member a merge's draft is filed under with no route from its composer (MergedRoute); null when the merge is not known. */
    fun filingRoute(mergeId: String): String?
    /** The messages the phone holds of [chatId]. */
    fun held(chatId: String): List<ChatMessage>
    /** The id the thread shows a message of the server's under, and back. */
    fun shownId(real: String): String
    fun realOf(shown: String): String
    /** Only [id]'s draft changed: its row drawn again. */
    fun redraw(id: String)
    /** The whole list drawn again. */
    fun redrawAll()
    /** Waits until words can go back to a draft: whose draft it is, and what it holds, are known. */
    suspend fun ready()
    /** The queue of shared writes kept on the phone now; false when it could not be. */
    suspend fun keepWrites(): Boolean
}

/** What became of words given back to their draft ([DraftReturns.giveBack]). */
internal enum class DraftBack {
    /** In the draft, and the draft kept on the phone: whatever else held the words may let go of them now. */
    Kept,
    /** Not given: whose draft it is isn't known yet, so it can't be filed, and nothing changed. */
    NotFiled,
    /** In the draft, but the phone couldn't keep it: they are in memory alone there, so whatever else holds them keeps them too. */
    NotKept,
}

/** Words that did not go, back in their conversation's draft (Sends, Send later and notification replies alike). */
internal interface DraftReturns {
    /**
     * [text] back in the draft of the row it was sent from ([listId]), or of the one its conversation ([chatId]) is under now, after what the draft holds,
     * answering [reply] unless the draft answers a message already. [via]: the conversation it went through, which an open merged conversation's box goes
     * back to. Only a draft that can be filed takes them, and they are safe to let go of elsewhere only once it says [DraftBack.Kept].
     */
    suspend fun giveBack(listId: String, chatId: String, text: String, reply: DraftReply? = null, via: String? = null): DraftBack
    /** Waits until words can go back to a draft (whose draft it is, and what it holds, are known). */
    suspend fun ready()
}

/** A row's draft as the list shows it: its words, and the message they answer. */
data class ShownDraft(val text: String?, val reply: DraftReply?)

/**
 * Words put back in a draft ([Drafts.wordsBack]): the list id, the whole draft now, the message it answers, and [via], the conversation they were sent
 * through, which an open merged conversation's box goes back to (a refused message's Edit), so they don't go out through another service.
 */
data class WordsBack(val id: String, val words: String, val reply: DraftReply? = null, val via: String? = null)

/** What a merge's open composer sends with, said with each change of its draft. */
sealed interface ComposerRoute {
    /** Through [chatId]: the merge's own route, one picked, or a reply's conversation. */
    data class Via(val chatId: String) : ComposerRoute
    /** None yet: the merge's route waits on its look-back with none picked, as the PC's composer chooses none until then. */
    data object Waiting : ComposerRoute
}

/**
 * Each conversation's draft on this phone, shared as the PC's ComposerDrafts writes them: 400 ms after typing pauses, at most one write a
 * conversation every 2 s, filed under the member a merge's composer sends with. The words typed here outrank the shared row until the row has them;
 * words a send took clear only the draft as it stood when Send was pressed; words that certainly did not go come back into it. On the inbox's own thread.
 */
internal class Drafts(
    private val writer: DraftWriter, private val host: DraftHost, private val scope: CoroutineScope,
    private val clock: () -> Long = System::currentTimeMillis,
) : DraftReturns {
    // The words typed here, by what the list shows.
    private val words = HashMap<String, String>()
    // Which edit of each draft the last set was: what a send clears is only the draft as it stood when Send was pressed.
    private val edits = HashMap<String, Int>()
    private val writes = HashMap<String, Job>()
    private val written = HashMap<String, Long>()
    // The message each draft held here answers (null: none), by what the list shows; one with neither words nor a reply is the shared row's again, as
    // its words are.
    private val replies = HashMap<String, DraftReply?>()
    // Drafts whose words have reached the writer, so the shared row (or the write on its way to it) holds them too, unlike one typed before the phone knew whose it was.
    private val filed = HashSet<String>()
    // The member each merge's draft was last filed under by this phone.
    private val filedUnder = HashMap<String, String>()
    // The route each merge's open composer last said it sends with. None said: the draft goes by the merge's route as the list knows it.
    private val composerRoutes = HashMap<String, ComposerRoute>()
    // Merges whose words typed here wait for the composer's route: filed under no member yet, as the PC's composer has none then.
    private val unrouted = HashSet<String>()

    /** Words of a Send later the server would not keep, back in their conversation's draft: the list id and the whole draft now. An open composer takes them. */
    val wordsBack: SharedFlow<WordsBack> get() = wordsBackFlow
    private val wordsBackFlow = MutableSharedFlow<WordsBack>(extraBufferCapacity = 4)

    /**
     * The words being written in what the list shows as [id], and the message they answer: shown at once, and shared once typing pauses. [route]: in a
     * merge, what its composer sends with; null when no composer says.
     */
    fun set(id: String, text: String, reply: DraftReply? = null, route: ComposerRoute? = null) {
        edits[id] = (edits[id] ?: 0) + 1
        filed.remove(id)
        if (text.isBlank()) words.remove(id) else words[id] = text
        hold(id, text, reply)
        if (route != null && isMerge(id)) composerRoutes[id] = route
        host.redraw(id)
        writes.remove(id)?.cancel()
        writes[id] = scope.launch {
            delay(PAUSE_MS)
            val since = clock() - (written[id] ?: 0)
            if (since < INTERVAL_MS) delay(INTERVAL_MS - since)
            write(id, text, reply, typed = true)
        }
    }

    /**
     * Shares the draft of [id] now (unmerged, or words must not live in memory alone, as a Send later taken back mid-edit): words that waited for a
     * merge's route are filed where its draft goes with no composer, rather than held on the phone alone. An open composer's word on its route stays: its
     * draft still goes where it sends.
     */
    fun keep(id: String) = share(id)

    /** [id]'s composer left (the last screen showing it went): its draft is shared now, as [keep] shares it, and its word on its route ends with it. */
    fun left(id: String) {
        share(id)
        composerRoutes.remove(id)
    }

    /**
     * The app goes behind and may not run again (swiped away, or ended by Android): every draft still to be shared, and words that waited for a merge's
     * route, are filed now as [keep] files them, so the writes' queue kept with the list holds them. The open composer's word on its route stays.
     */
    fun keepAll() {
        for (id in writes.filterValues { it.isActive }.keys + unrouted) share(id)
    }

    private fun share(id: String) {
        val waiting = writes.remove(id)
        if (waiting == null && id !in unrouted) return
        waiting?.cancel()
        write(id, words[id].orEmpty(), replies[id])
    }

    /**
     * What [mergeId]'s open composer sends with changed to [route] (its look-back ended, one was picked, a reply holds one, or none again): a write still
     * to come goes under it, and words that waited for a route are filed under the one it has now.
     */
    fun route(mergeId: String, route: ComposerRoute) {
        if (!isMerge(mergeId)) return
        composerRoutes[mergeId] = route
        if (route is ComposerRoute.Via && mergeId in unrouted && writes[mergeId]?.isActive != true) write(mergeId, words[mergeId].orEmpty(), replies[mergeId])
    }

    /** Which edit [id]'s draft is at, for [clearSent] to clear only that one. */
    fun edit(id: String): Int? = edits[id]

    /** The draft a send took its words from, unless it has been written in since Send was pressed ([edit]). Saving the send lets anything run, and the box is already empty and in use. */
    fun clearSent(id: String, edit: Int?) {
        if (edits[id] != edit) return
        clear(id)
    }

    /** [id]'s draft goes, on every device: its words went (a Send later the server keeps). */
    fun clear(id: String) {
        words.remove(id)
        writes.remove(id)?.cancel()
        write(id, "")
    }

    /** [id]'s draft as the list shows it: the words typed here, else the shared row's (a merge's from the member that has words). */
    fun shown(id: String, view: SharedView, members: List<String> = host.membersOf(id)): ShownDraft =
        ShownDraft(words[id] ?: members.firstNotNullOfOrNull { view.draft(it)?.text }, replyOf(id, members, view))

    // The words held here outrank the shared row only until the row has them. After that the row is the draft: another device sending those words, or writing longer ones,
    // has to show here, or Send would repeat what went and the next keystroke would write over what the other device wrote. Not the
    // open conversation's, whose box is the device being typed on, nor any that may still be on its way.
    /** The shared rows have changed: each draft they now hold is theirs again, but [visible]'s. */
    fun letGo(visible: String?) {
        if (words.isEmpty()) return
        val me = host.profile ?: return
        for (id in words.keys.toList()) {
            if (id == visible || id !in filed || writes[id]?.isActive == true) continue
            val keys = host.membersOf(id).map { DraftRows.key(me, it, host.messengerScope) }
            if (keys.isEmpty() || keys.any { it == null || writer.pending(it) || writer.refused(it) }) continue
            words.remove(id)
            replies.remove(id)
            filedUnder.remove(id)
            filed.remove(id)
            host.redraw(id)
        }
    }

    // Words can go back to a draft only once it is known whose draft it is and what the conversation's draft holds now, and the draft can be kept.
    override suspend fun ready() = host.ready()

    // The one way words come back: words given to a draft that can't be filed would live in memory alone (write returns early), and a draft
    // taking over from a send, a stand-in or a reply's record has to be on the phone before that record goes.
    override suspend fun giveBack(listId: String, chatId: String, text: String, reply: DraftReply?, via: String?): DraftBack {
        val home = home(listId, chatId)
        if (!canFile(home)) return DraftBack.NotFiled
        file(home, text, reply, via)
        return if (host.keepWrites()) DraftBack.Kept else DraftBack.NotKept
    }

    // Where words go back to: the list row they were sent from, or if their conversation is no longer in that merge, the row it is under now. Filed under a
    // merge it has left, they would next go through one of that merge's other conversations.
    private fun home(listId: String, chatId: String): String {
        val now = host.view().merges.firstOrNull { merge -> merge.members.any { it.id == chatId } }?.id
        return now ?: if (isMerge(listId)) chatId else listId
    }

    private fun canFile(id: String): Boolean {
        val me = host.profile ?: return false
        return host.membersOf(id).let { members -> members.isNotEmpty() && members.all { DraftRows.key(me, it, host.messengerScope) != null } }
    }

    // [reply]: the message the words answered, kept with them unless the draft answers one already.
    private fun file(id: String, text: String, reply: DraftReply?, via: String?) {
        val view = host.view()
        val now = shown(id, view).text
        // Already the draft: a send the app ended before clearing it for.
        val merged = if (now.isNullOrBlank() || now.trim() == text.trim()) text else now.trimEnd() + "\n" + text
        words[id] = merged
        writes.remove(id)?.cancel()
        write(id, merged, replyOf(id, host.membersOf(id), view) ?: reply)
        host.redrawAll()
        wordsBackFlow.tryEmit(WordsBack(id, merged, replyOf(id, host.membersOf(id), view) ?: reply, via))
    }

    private fun hold(id: String, text: String, reply: DraftReply?) {
        if (text.isBlank() && reply == null) replies.remove(id) else replies[id] = reply
    }

    // The message the draft of [id] answers: chosen here, else the shared row's (written here or on the PC), as the thread shows it. A merge's is the one
    // of its conversations whose draft has words, else the first with a reply.
    private fun replyOf(id: String, members: List<String>, view: SharedView): DraftReply? {
        if (replies.containsKey(id)) return replies[id]
        val (chatId, row) = sourceOf(members, view) ?: return null
        val replyId = row.replyId ?: return null
        return DraftReply(host.shownId(replyId), row.replyPreview ?: DraftRows.EARLIER_MESSAGE, chatId)
    }

    // The conversation whose draft row a merge shows (the PC keeps one a member): the first with words, else the first with a reply.
    private fun sourceOf(members: List<String>, view: SharedView): Pair<String, DraftRow>? {
        val rows = members.mapNotNull { member -> view.draftRow(member)?.let { member to it } }
        return rows.firstOrNull { it.second.text.isNotBlank() } ?: rows.firstOrNull()
    }

    // The message a reply answers, found in the conversations behind [id]: worded as the PC words it, and with the conversation it is in.
    private fun answered(id: String, reply: DraftReply): DraftReply {
        val real = host.realOf(reply.messageId)
        for (member in host.membersOf(id)) {
            val message = host.held(member).firstOrNull { it.id == real } ?: continue
            return reply.copy(preview = DraftRows.replyPreview(message), chatId = member)
        }
        return reply
    }

    // [typed]: the composer's own write as typing pauses, which waits for its route; any other write files the words now.
    private fun write(id: String, text: String, reply: DraftReply? = null, typed: Boolean = false) {
        val me = host.profile ?: return
        val scopeOf = host.messengerScope
        val answering = reply?.let { answered(id, it) }
        hold(id, text, answering)
        // A merge's draft is filed under the conversation its composer sends with, as the PC files it: the one a reply's message came in on (the PC's
        // composer moves there to reply), else the member its composer says, else the merge's route. While the composer's route waits on its look-back with
        // none picked, it sends with none, as the PC's chooses none then: typed words are not filed under the previews' guess, which could be another member
        // than the PC's, until it has one. Taking the words out is no filing and never waits: the draft goes from every device at once.
        val said = composerRoutes[id]
        if (typed && isMerge(id) && answering == null && text.isNotBlank() && said == ComposerRoute.Waiting) {
            unrouted += id
            return
        }
        val chatId = if (!isMerge(id)) id else answering?.chatId ?: (said as? ComposerRoute.Via)?.chatId?.takeIf { it in host.membersOf(id) } ?: host.filingRoute(id) ?: return
        val key = DraftRows.key(me, chatId, scopeOf) ?: return
        filed += id
        unrouted -= id
        // Moved to another of the merge's conversations (a reply came or went, the route moved): the row the shown draft came from goes, as its words
        // and reply are in this one now. The PC keeps a draft a member, so the other members' rows stay.
        val left = if (!isMerge(id)) emptyList() else {
            val from = filedUnder.put(id, chatId) ?: sourceOf(host.membersOf(id), host.view())?.first
            listOfNotNull(from).filter { it != chatId }.mapNotNull { DraftRows.key(me, it, scopeOf) }.filter { writer.row(it) != null }
        }
        left.forEach { writer.set(it, null) }
        val value = DraftRows.value(text, answering?.messageId?.let(host::realOf), answering?.preview)
        if (writer.row(key) != value) {
            written[id] = clock()
            writer.set(key, value)
        } else if (left.isEmpty()) return
        scope.launch { writer.flush() }
    }

    private fun isMerge(id: String) = id.startsWith("merged:")

    companion object {
        // ComposerDrafts: shared 400 ms after typing pauses, at most once every 2 s a conversation.
        const val PAUSE_MS = 400L
        const val INTERVAL_MS = 2_000L
    }
}
