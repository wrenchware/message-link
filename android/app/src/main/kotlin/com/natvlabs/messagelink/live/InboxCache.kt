@file:OptIn(kotlinx.serialization.ExperimentalSerializationApi::class)

package com.natvlabs.messagelink.live

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedPosition
import com.natvlabs.messagelink.protocol.WireJson
import com.natvlabs.messagelink.protocol.hex
import kotlinx.coroutines.flow.update
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromStream
import kotlinx.serialization.json.encodeToStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.KeyStore
import java.time.Instant
import java.util.zip.GZIPInputStream
import java.util.zip.GZIPOutputStream
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * What the phone keeps of its inbox between runs, so opening shows the last list at once while the server is asked again. Changed with copy(...), so a
 * field added here is carried by every change that does not name it.
 */
@Serializable
data class Remembered(
    val chats: List<ChatSummary>,
    val shared: Map<String, JsonElement> = emptyMap(),
    val position: SharedPosition? = null,
    val profile: String? = null,
    val messengerScope: String? = null,
    /** Each shared row's rev, which a conditional write after a restart names. */
    val revs: Map<String, Long> = emptyMap(),
    /** The last event of the server's feed these rows have taken in: the next run resumes the feed there. Null while a whole read is owed. */
    val feed: com.natvlabs.messagelink.protocol.FeedPosition? = null,
    /** Conversations whose rows are owed a read (cut off with a connection, or changed by a replay not yet read through). */
    val owed: List<String> = emptyList(),
    /** Each account's one-way scope, which its saved messages are filed under (HostIdentity.SavedScopes): account id to scope. */
    val savedScopes: Map<String, String> = emptyMap(),
    /** List revision, committed with all its rows; independent of the event feed's epoch. */
    val listRevision: String? = null,
    /** Which write of the whole copy this is, and in a head the copy it was cut from: what the head adds counts only over that copy. */
    val copy: String? = null,
    /** In a head only: rows a push or a catch-up changed after the whole copy was written, newer here than there (InboxCache.keepPushed). */
    val pushed: List<String> = emptyList(),
)

/** A conversation's messages as kept on the phone, with where its next older page starts. */
@Serializable
data class KeptConversation(
    val messages: List<com.natvlabs.messagelink.protocol.ChatMessage>, val oldestCursor: String? = null, val hasMore: Boolean = false,
    /** Only the newest of a longer history: where its next older page begins is read again. */
    val trimmed: Boolean = false,
    /** What the list said was newest when its newest page was read (LiveInbox's Conversation.listedAs). */
    val listedAs: com.natvlabs.messagelink.protocol.ChatMessage? = null,
    /** The server's revision of this copy (protocol 24): it asks history.sync for only what changed since, and is whole from its newest down to its oldest. */
    val revision: String? = null,
    /** The records' shape this copy was written in ([keptShape]). */
    val shape: Int = 0,
    /**
     * Messages a push put in past [revision], with a gap before them the next sync fills (ThreadCopy.pushed): an open thread leaves them out while
     * connected, so the gap never fills in above them.
     */
    @KeptHere val ahead: List<String> = emptyList(),
) {
    /** This copy as read back: one written in another shape has no revision, so it is read whole again when opened ([keptShape]). */
    fun current(shape: Int = keptShape) = if (this.shape == shape) this else copy(revision = null)
}

/**
 * The names of every field a kept conversation holds, as one number. A field the app did not know when it wrote a copy is gone from that
 * copy, and asking the server what changed since never brings it back: a copy written before Marketplace cards carried their button draws
 * them without it, while the PC, which reads afresh, draws it. So a copy written in another shape is read again once, without anyone having
 * to remember to ask for it.
 */
internal val keptShape: Int by lazy { shapeOf(KeptConversation.serializer().descriptor) }

/**
 * A field of a kept copy the phone keeps of its own, which reading the copy again from the server would not bring: it is left out of [keptShape], so adding
 * one does not read every kept copy whole again (a read from nothing replaced up to 1000 kept messages with the server's newest page).
 */
@OptIn(kotlinx.serialization.ExperimentalSerializationApi::class)
@kotlinx.serialization.SerialInfo
@Target(AnnotationTarget.PROPERTY)
internal annotation class KeptHere

@OptIn(kotlinx.serialization.ExperimentalSerializationApi::class)
internal fun shapeOf(root: SerialDescriptor): Int {
    val seen = HashSet<String>()
    val names = ArrayList<String>()
    fun walk(descriptor: SerialDescriptor) {
        if (!seen.add(descriptor.serialName)) return
        for (index in 0 until descriptor.elementsCount) {
            if (descriptor.getElementAnnotations(index).any { it is KeptHere }) continue
            names += descriptor.serialName + "." + descriptor.getElementName(index)
            walk(descriptor.getElementDescriptor(index))
        }
    }
    walk(root)
    return names.sorted().hashCode()
}

/** A kept row found without opening the whole copy ([InboxMemory.rowOf]); [row] is null for a conversation the list does not keep. */
class KeptRow(val row: ChatSummary?)

/**
 * A Send later ask as LiveInbox keeps it until the server answers: its operation (the row it makes is named after it), where it was written, and its words.
 * [files]: how many photos and files went with it; their bytes are kept apart (readStandInFiles). [mayBeClosed]: StandIn.mayBeClosed, kept so its create's journal
 * can't settle it after the app ends either.
 */
@Serializable
data class KeptStandIn(
    val operationId: String, val listId: String, val chatId: String, val text: String, val due: com.natvlabs.messagelink.protocol.Iso, val replyTo: String? = null,
    val files: Int = 0, val mayBeClosed: Boolean = false,
)

/**
 * What LiveInbox keeps of a send from before its draft goes until the server has answered for it: its words would otherwise exist only in memory.
 *
 * A text has one operation and [left] says whether it may have left the phone, written before it is asked of the server. One that never left is certainly not sent, whatever
 * the server says. One that may have is asked of the server's journal, whose not knowing an operation proves nothing (a restored server, or a request still on its way, also
 * answer that), so it stays "May not have sent" until something settles it or the person dismisses it. [known] are the rows that were never its copy.
 *
 * Files are kept as one send of [files] files, their bytes not kept: [operationIds] are the parts that may have left, of [parts] (0 until they were queued), and
 * [wordsOperation] is what carries [text], apart from the files when [wordsApart].
 */
@Serializable
data class KeptReply(val chatId: String, val text: String, val messengerScope: String? = null, val actionId: String? = null) {
    companion object {
        /** [now] with [reply], unless a notification reply's words under the same action id are there already. */
        fun adding(now: List<KeptReply>, reply: KeptReply): List<KeptReply> =
            if (reply.actionId != null && now.any { it.actionId == reply.actionId }) now else now + reply
    }
}

/**
 * A notification's Reply from its tap until it is settled (push/NotificationReplies.kt): sent by a job of its own, outside the receiver's few seconds.
 * [actionId] names this tap (the job's only input); [operationId] is the one send it may make. [deviceId] and [pin] are the joined server's then. [tappedAt]
 * is wall-clock ms. [state]: queued (nothing has left the phone), may_have_left (written just before the send was handed to a connection) or
 * not_sent (settled as not sent, and kept until its words are in the draft).
 */
@Serializable
data class KeptNotificationReply(
    val actionId: String, val operationId: String, val chatId: String, val text: String, val deviceId: String, val pin: String, val tappedAt: Long,
    val state: String,
)

@Serializable
data class KeptSend(
    val operationIds: List<String>, val listId: String, val chatId: String, val text: String, val at: com.natvlabs.messagelink.protocol.Iso,
    val replyTo: String? = null, val files: Int = 0, val left: Boolean = false, val known: List<String> = emptyList(),
    val parts: Int = 0, val wordsOperation: String? = null, val wordsApart: Boolean = false,
    /**
     * Words certainly not sent, with why (empty: nothing to say beyond Not sent): kept as their Not sent row, so a phone that ends the app keeps them rather
     * than losing them with the row. [refusedOnServer]: the server holds a record of the refusal (a refused: row), which Retry, Edit and Remove take away.
     * [sendLater]: words of a Send later, whose row has no Retry. [notSentFile]: instead of words, one photo or file of a Send later that will not go,
     * its bytes kept apart under its operation (readNotSentFiles), and its [fileName], [fileType], [fileSize], [fileWidth], [fileHeight] and
     * [fileSeconds], so its row is drawn from the record alone and the bytes are read only when it is drawn or opened, or said unreadable then.
     */
    val refused: String? = null, val refusedOnServer: Boolean = false, val sendLater: Boolean = false, val notSentFile: Boolean = false,
    val fileName: String? = null, val fileType: String? = null, val fileSize: Long = 0, val fileWidth: Int? = null, val fileHeight: Int? = null,
    val fileSeconds: Double? = null,
)

/** Remind me later as this phone keeps it for its reminder ([com.natvlabs.messagelink.push.Reminders]): a conversation, what to call it, and when. */
@Serializable
data class KeptReminder(val chatId: String, val title: String, val at: com.natvlabs.messagelink.protocol.Iso)

/** A kept file's still, read without its bytes: [bytes] is null for a file kept with none. */
class NotSentStill(val bytes: ByteArray?)

/** Counts writes of the kept list and kept conversations, from the screens or a push with the app closed: the car's list (car/) draws again on each. */
object KeptChanges {
    val count = kotlinx.coroutines.flow.MutableStateFlow(0L)
    fun changed() = count.update { it + 1 }
}

/** Where [LiveInbox] keeps [Remembered]: on the phone, [InboxCache]; nowhere in the checks on the PC. */
interface InboxMemory {
    /** The newest conversations only, with everything else kept: small enough to read while Android's splash is still up. */
    fun readHead(): Remembered?
    fun read(): Remembered?
    /** Keeps [remembered] whole, and its newest [HEAD_ROWS] apart as the head. */
    fun write(remembered: Remembered)
    fun forget()

    /** Shared rows changed here and not yet confirmed by the server (SharedWriter), kept so a change made just before the app ends still goes. */
    fun readPending(): List<SharedWriter.Kept> = emptyList()
    fun writePending(kept: List<SharedWriter.Kept>) {}

    /** Send later asks the server has not answered (LiveInbox's stand-ins), kept so their words survive the app ending before it does. */
    fun readStandIns(): List<KeptStandIn> = emptyList()
    fun writeStandIns(kept: List<KeptStandIn>) {}

    /**
     * A stand-in's photos and files, kept on the phone until the server confirms or the person cancels it, so Try again and Edit
     * still have them after the app ends. Null when none are kept for [operationId], or they can't be read whole.
     */
    fun readStandInFiles(operationId: String): List<com.natvlabs.messagelink.model.OutgoingFile>? = null
    fun writeStandInFiles(operationId: String, files: List<com.natvlabs.messagelink.model.OutgoingFile>) {}
    /** Every stand-in's files but [operationIds]' go. */
    fun keepStandInFiles(operationIds: Set<String>) {}

    /**
     * The photos and files of a Send later that will not go, kept with their Not sent rows (Sends) until the person removes them: one list an
     * operation, as a stand-in's are, on a shelf of their own. Null when none are kept for [operationId], or they can't be read whole.
     */
    fun readNotSentFiles(operationId: String): List<com.natvlabs.messagelink.model.OutgoingFile>? = null
    fun writeNotSentFiles(operationId: String, files: List<com.natvlabs.messagelink.model.OutgoingFile>) {}
    /** Every Not sent row's files but [operationIds]' go. */
    fun keepNotSentFiles(operationIds: Set<String>) {}
    /** Only the still of [operationId]'s file, without holding its bytes (a clip drawn); null when it can't be read. */
    fun readNotSentStill(operationId: String): NotSentStill? = readNotSentFiles(operationId)?.singleOrNull()?.let { NotSentStill(it.thumbnail) }
    /** Whether [operationId]'s file is on the shelf at all. */
    fun hasNotSentFiles(operationId: String): Boolean = true

    /** Sends the server has not answered for (LiveInbox's pending sends), kept so their words survive the app ending first. */
    fun readSends(): List<KeptSend> = emptyList()
    fun writeSends(kept: List<KeptSend>) {}

    /** Words of a notification or car reply that certainly did not go, kept until the app can put them in their draft. */
    fun readReplies(): List<KeptReply> = emptyList()
    fun writeReplies(kept: List<KeptReply>) {}

    /** A conversation's messages as last drawn, so opening it again draws them at once while the server's newest page is read (the PC's ConversationCache). */
    fun readConversation(chatId: String): KeptConversation? = null
    fun writeConversation(chatId: String, kept: KeptConversation) {}
    /** Whether a copy of [chatId] is kept, without reading it (the list's walk ahead, ThreadCopy.notKept). */
    fun keepsConversation(chatId: String): Boolean = false

    companion object {
        /** About two screens of rows, for the moment the app opens; the rest follow from the whole copy. */
        const val HEAD_ROWS = 120

        /** The newest [HEAD_ROWS] of [remembered] by the list's time, the rows the list shows first (InboxOrder), with its shared rows and position. */
        // A head cut from the whole copy: nothing is pushed onto it yet.
        fun headOf(remembered: Remembered) = remembered.copy(
            chats = remembered.chats.sortedByDescending { it.lastActivity ?: Instant.EPOCH }.take(HEAD_ROWS),
            pushed = emptyList(),
        )

        /** [head] with [row] in place of its own (or added), newest first, marked newer than the whole copy. Never trimmed: that would drop the row. */
        fun pushedOnto(head: Remembered, row: ChatSummary) = head.copy(
            chats = (head.chats.filter { it.id != row.id } + row).sortedByDescending { it.lastActivity ?: Instant.EPOCH },
            pushed = (head.pushed + row.id).distinct(),
        )

        /**
         * [chatId]'s kept row where the whole copy need not be opened for it: the [head]'s own, or for a row outside the head the one in [basis] (the
         * copy a catch-up read as it began) while the head is still of [basis]'s copy, since a row outside the head changes only by a whole write, which
         * makes a new copy. Null when neither can say (no basis, or the copy written again since): then only the whole copy can.
         */
        fun rowOf(head: Remembered?, basis: Remembered?, chatId: String): KeptRow? {
            head?.chats?.firstOrNull { it.id == chatId }?.let { return KeptRow(it) }
            if (head?.copy == null || basis == null || head.copy != basis.copy) return null
            return KeptRow(basis.chats.firstOrNull { it.id == chatId })
        }

        /**
         * [whole] as its [head] last left it: the rows pushed onto the head since, and the head's feed, shared rows and position, which a catch-up moves
         * in the head alone. The pushed rows are taken in as the whole copy's own, so nothing is marked pushed in it; the server's feed brings each row as
         * it is now when the list is next read. A head cut from another copy (a write cut off between the two files) adds nothing.
         */
        fun overlaid(whole: Remembered, head: Remembered?): Remembered {
            if (head?.copy == null || head.copy != whole.copy) return whole
            val rows = head.chats.filter { it.id in head.pushed }.associateBy { it.id }
            val chats = if (rows.isEmpty()) whole.chats else {
                val known = whole.chats.mapTo(HashSet()) { it.id }
                whole.chats.map { rows[it.id] ?: it } + rows.values.filter { it.id !in known }
            }
            return head.copy(chats = chats, listRevision = head.listRevision ?: whole.listRevision, copy = whole.copy, pushed = emptyList())
        }
    }
}

/**
 * The last list in the app's no-backup folder, sealed with an AES key that lives in the phone's keystore and never leaves it, as the server's token is
 * (ServerStore). It holds names and the newest message of each conversation, as the PC's protected state does. Bound to the joined device, so a list
 * from another server, or from before the phone joined again, opens nothing. Why it exists: the server's first page of the list waits on Google Messages
 * asking the paired phone for its conversations (3.6 s measured), which the PC hides behind its own copy too.
 */
class InboxCache(context: Context, private val server: SavedServer) : InboxMemory, KeptFeed {
    private val file = File(context.noBackupFilesDir, "inbox.bin")
    // The newest rows apart: reading 2,000 rows took long enough that the screen drew "Getting your conversations…" first, so Android's splash waits
    // on this one.
    private val head = File(context.noBackupFilesDir, "inbox-head.bin")

    override fun readHead(): Remembered? = open(head, "head")

    /**
     * What a push's catch-up reads on from: the head alone, which holds every field it uses (the whole copy, read for it, ran a phone out of
     * memory). The whole copy (as [read] overlays it) only when it was written after the head, a write cut off between the two: that head may be of
     * an older run of the server's history, or hold older shared rows. Writes seal the whole copy first; the rest touch the head alone.
     */
    fun readForCatchUp(): Remembered? = synchronized(LOCK) { if (file.lastModified() > head.lastModified()) read() else readHead() }

    override fun read(): Remembered? = synchronized(LOCK) { open(file, "all")?.let { InboxMemory.overlaid(it, open(head, "head")) } }

    // Kept from more than one place at once (as the list comes in, on leaving the screen, and by a push); one at a time across the process, as all use
    // the same temporary files. The whole copy first: the next run resumes the feed from the head's position, so a write cut off between the two leaves
    // a head that resumes too early (read twice) rather than past what the whole copy's rows hold (missed for good). Each write is a new copy, which
    // drops whatever a push had added to the head (the rows written here include it: they were read through it).
    override fun write(remembered: Remembered) {
        synchronized(LOCK) {
            val stamped = remembered.copy(copy = java.util.UUID.randomUUID().toString(), pushed = emptyList())
            seal(file, "all", stamped)
            seal(head, "head", InboxMemory.headOf(stamped))
        }
        KeptChanges.changed()
    }

    /**
     * What a push does with the app closed: [change] makes [chatId]'s kept row anew (given the row kept, or null for one not kept) and the message to put
     * among its kept messages, when it has some kept; null leaves either as it is. Nothing at all when no list is kept: the first opening reads everything.
     * Under the process's one lock, so the screens' own writes never interleave with it.
     *
     * Into the head and the conversation only. Reading and writing a whole copy of 15,000 rows for each push took 5 s and then ran the process out of
     * memory, so the next message went unkept and opening waited on the network for it.
     */
    fun keepPushed(chatId: String, change: (ChatSummary?) -> Pair<ChatSummary?, com.natvlabs.messagelink.protocol.ChatMessage?>): Pair<Boolean, Boolean> {
        synchronized(LOCK) {
            val newest = open(head, "head")
            // A conversation outside the head is owed a read instead: the catch-up scheduled with this push reads it from the feed. Decoding the whole
            // copy for it held the push for seconds with 15,000 rows.
            if (newest?.copy != null && InboxMemory.rowOf(newest, null, chatId) == null) {
                if (chatId !in newest.owed) seal(head, "head", newest.copy(owed = newest.owed + chatId))
                return false to false
            }
            val (row, message) = change(keptRow(newest, chatId) ?: return false to false)
            if (row != null) keepRow(newest, row)
            val kept = message?.let { readConversation(chatId) }
            if (kept != null) writeConversation(chatId, ThreadCopy.withMessage(kept, message))
            return (row != null) to (kept != null)
        }
    }

    /**
     * One answer of the one feed (protocol 25) read by a push with the app closed: its rows into the head (a row a push kept newer than it stays), the rows
     * that left out of the whole copy, and each change into the conversation's copy kept here when it has reached the change's start (one behind is synced
     * from its revision when opened). With [done], the revision every answer of that read reached, kept in the head for the next read to go on from. A
     * start-over (the server's store began again) is left to the screens: replacing every row here would mean writing the whole copy.
     */
    override fun keepFed(result: com.natvlabs.messagelink.protocol.HistoryFeedResult, done: Pair<String, Set<String>?>?) {
        if (result.reset || done?.second != null || result.next != null) return
        removeRows(result.removedRows.toSet())
        synchronized(LOCK) {
            var newest = open(head, "head") ?: return
            if (newest.copy == null) return
            // A row kept newer than the feed's stays (a push's, ahead of the server's row), but is owed a read: the revision kept below goes past the feed's
            // row, which may be the right one (its newest message deleted moves it back), and nothing else would read it again.
            val owing = ArrayList<String>()
            for (row in result.rows) {
                val was = newest.chats.firstOrNull { it.id == row.id }
                if (was != null && (was.lastActivity ?: java.time.Instant.EPOCH).isAfter(row.lastActivity ?: java.time.Instant.EPOCH)) { owing += row.id; continue }
                newest = InboxMemory.pushedOnto(newest, row)
            }
            if (owing.isNotEmpty()) newest = newest.copy(owed = (newest.owed + owing).distinct())
            for (change in result.changes) {
                val copy = readConversation(change.chatId) ?: continue
                writeConversation(change.chatId, ThreadCopy.taking(copy, change) ?: continue)
            }
            if (done != null) newest = newest.copy(listRevision = done.first)
            seal(head, "head", newest)
        }
        KeptChanges.changed()
    }


    /**
     * A catch-up's place in the feed and the shared rows it read, into the head alone, when the head is still where [expected] (what it began from) was:
     * false when it moved, or when there is no head of a copy to put it in.
     */
    override fun keepAdvanced(expected: Remembered?, change: (Remembered) -> Remembered): Boolean {
        synchronized(LOCK) {
            val newest = open(head, "head") ?: return false
            if (newest.copy == null || newest.feed != expected?.feed || newest.position != expected?.position) return false
            val next = change(newest)
            // Only what a catch-up moves: its place in the feed and the shared rows.
            seal(head, "head", newest.copy(shared = next.shared, position = next.position, revs = next.revs, feed = next.feed))
        }
        KeptChanges.changed()
        return true
    }

    // The head's row is the newer of the two; one not among the newest rows is [basis]'s while the copy is the same (InboxMemory.rowOf), and otherwise
    // read from the whole copy.
    private fun keptRow(newest: Remembered?, chatId: String, basis: Remembered? = null): ChatSummary? =
        (InboxMemory.rowOf(newest, basis, chatId) ?: KeptRow(open(file, "all")?.chats?.firstOrNull { it.id == chatId })).row

    // A head with no copy mark has nothing to tie a pushed row to: the whole copy is written once more, which marks one.
    private fun keepRow(newest: Remembered?, row: ChatSummary) {
        if (newest?.copy != null) seal(head, "head", InboxMemory.pushedOnto(newest, row)).also { KeptChanges.changed() }
        else write(Pushed.replacing(read() ?: Remembered(emptyList()), row))
    }

    // Rows that left the list, out of the whole copy with their conversations' copies.
    private fun removeRows(ids: Set<String>) {
        if (ids.isEmpty()) return
        synchronized(LOCK) {
            val all = read() ?: return
            if (all.chats.none { it.id in ids }) return
            // Written as a new copy: the old one's mark and pushed rows go.
            write(all.copy(chats = all.chats.filter { it.id !in ids }, copy = null, pushed = emptyList()))
            ids.forEach { conversationFile(it).delete() }
        }
    }

    override fun forget() {
        replies.delete()
        notificationReplies.delete()
        head.delete()
        file.delete()
        pending.delete()
        standIns.delete()
        standInFiles.keep(emptySet())
        notSentFiles.keep(emptySet())
        sends.delete()
        reminders.delete()
        conversations.listFiles()?.forEach { it.delete() }
    }

    // Each opened conversation's messages (and the list's newest, kept ahead of opening), sealed as the list is and bound to its conversation, the
    // newest [KEPT_CONVERSATIONS] of them.
    private val conversations = File(context.noBackupFilesDir, "conversations").apply { mkdirs() }

    /** What a push's catch-up reads [chatId] from with no screens alive (PushCatchUp's read ahead): the cached copy's revision, null for its newest. */
    override fun aheadSince(chatId: String): String? = readConversation(chatId)?.takeIf { it.messages.isNotEmpty() }?.revision

    /** A push's read of [chatId] from [since] into the cached copy, made by it when none is kept (ThreadCopy.syncedKept). True when it was taken. */
    override fun keepAhead(chatId: String, since: String?, result: com.natvlabs.messagelink.protocol.HistorySyncResult): Boolean = synchronized(LOCK) {
        val next = ThreadCopy.syncedKept(readConversation(chatId), since, result) ?: return false
        writeConversation(chatId, next)
        true
    }

    override fun keepsConversation(chatId: String): Boolean = conversationFile(chatId).isFile

    override fun readConversation(chatId: String): KeptConversation? {
        val file = conversationFile(chatId)
        if (!file.isFile) return null
        return openText(file, "conversation|$chatId")?.let { runCatching { WireJson.decodeFromString(KeptConversation.serializer(), it).current() }.getOrNull() }
    }

    override fun writeConversation(chatId: String, kept: KeptConversation) {
        synchronized(LOCK) {
            sealText(conversationFile(chatId), "conversation|$chatId", WireJson.encodeToString(KeptConversation.serializer(), kept.copy(shape = keptShape)))
            val files = conversations.listFiles()?.filter { it.isFile && !it.name.endsWith(".tmp") } ?: return
            if (files.size > KEPT_CONVERSATIONS) files.sortedByDescending { it.lastModified() }.drop(KEPT_CONVERSATIONS).forEach { it.delete() }
        }
        KeptChanges.changed()
    }

    // A one-way name: the folder says nothing of who is in it.
    private fun conversationFile(chatId: String) = File(conversations, oneWay(chatId))

    private fun oneWay(text: String) = java.security.MessageDigest.getInstance("SHA-256").digest(text.toByteArray()).joinToString("") { "%02x".format(it) }

    // Unconfirmed shared writes, sealed as the list is: a draft or a pin made offline survives the app being swiped away.
    private val pending = File(context.noBackupFilesDir, "shared-pending.bin")

    override fun readPending(): List<SharedWriter.Kept> = openText(pending, "pending")?.let {
        runCatching { WireJson.decodeFromString(ListSerializer(SharedWriter.Kept.serializer()), it) }.getOrNull()
    } ?: emptyList()

    @Synchronized
    override fun writePending(kept: List<SharedWriter.Kept>) {
        if (kept.isEmpty()) { pending.delete(); return }
        sealText(pending, "pending", WireJson.encodeToString(ListSerializer(SharedWriter.Kept.serializer()), kept))
    }

    private val standIns = File(context.noBackupFilesDir, "scheduled-pending.bin")

    override fun readStandIns(): List<KeptStandIn> = openText(standIns, "stand-ins")?.let {
        runCatching { WireJson.decodeFromString(ListSerializer(KeptStandIn.serializer()), it) }.getOrNull()
    } ?: emptyList()

    @Synchronized
    override fun writeStandIns(kept: List<KeptStandIn>) {
        if (kept.isEmpty()) { standIns.delete(); return }
        sealText(standIns, "stand-ins", WireJson.encodeToString(ListSerializer(KeptStandIn.serializer()), kept))
    }

    private val standInFiles = FileShelf(File(context.noBackupFilesDir, "scheduled-files"), "stand-in-files")
    override fun readStandInFiles(operationId: String) = standInFiles.read(operationId)
    override fun writeStandInFiles(operationId: String, files: List<com.natvlabs.messagelink.model.OutgoingFile>) = standInFiles.write(operationId, files)
    override fun keepStandInFiles(operationIds: Set<String>) = standInFiles.keep(operationIds)

    // A shelf of its own: each shelf keeps only what its one caller names (Sends' rows here, SendLater's stand-ins there), and one caller's keep must
    // never take the other's files.
    private val notSentFiles = FileShelf(File(context.noBackupFilesDir, "not-sent-files"), "not-sent-files")
    override fun readNotSentFiles(operationId: String) = notSentFiles.read(operationId)
    override fun writeNotSentFiles(operationId: String, files: List<com.natvlabs.messagelink.model.OutgoingFile>) = notSentFiles.write(operationId, files)
    override fun keepNotSentFiles(operationIds: Set<String>) = notSentFiles.keep(operationIds)
    override fun readNotSentStill(operationId: String) = notSentFiles.readStill(operationId)
    override fun hasNotSentFiles(operationId: String) = notSentFiles.has(operationId)

    // One sealed file an operation, under a one-way name, sealed under [label]. Streamed through the seal, not zipped (photos and clips are already): a file
    // may be 100 MB, and held whole two or three times over as one text it could run the phone out of memory.
    private inner class FileShelf(private val dir: File, private val label: String) {
        init { dir.mkdirs() }

        private fun fileOf(operationId: String) = File(dir, oneWay(operationId))

        fun read(operationId: String): List<com.natvlabs.messagelink.model.OutgoingFile>? {
            val from = fileOf(operationId).takeIf { it.isFile } ?: return null
            return openStream(from, "$label|$operationId") { input ->
                val data = java.io.DataInputStream(input)
                List(data.readInt()) { readOne(data, keepBytes = true) }
            }
        }

        fun has(operationId: String) = fileOf(operationId).isFile

        // One file as [write] lays it out. Its bytes are read past through a small buffer rather than held when not [keepBytes]: a clip's can be 100 MB.
        private fun readOne(data: java.io.DataInputStream, keepBytes: Boolean): com.natvlabs.messagelink.model.OutgoingFile {
            val name = data.readUTF()
            val mime = data.readUTF()
            val width = data.readInt().takeIf { it >= 0 }
            val height = data.readInt().takeIf { it >= 0 }
            val voice = if (data.readBoolean()) data.readDouble() else null
            val length = data.readInt()
            val bytes = if (keepBytes) ByteArray(length).also { data.readFully(it) } else {
                val passing = ByteArray(64 * 1024)
                var left = length
                while (left > 0) {
                    val read = data.read(passing, 0, minOf(left, passing.size))
                    check(read > 0)
                    left -= read
                }
                ByteArray(0)
            }
            val thumbnail = data.readInt().takeIf { it >= 0 }?.let { ByteArray(it).also { t -> data.readFully(t) } }
            return com.natvlabs.messagelink.model.OutgoingFile(name, mime, bytes, width, height, voice, thumbnail, length.toLong())
        }

        // The first file's still, its bytes read past rather than held.
        fun readStill(operationId: String): NotSentStill? {
            val from = fileOf(operationId).takeIf { it.isFile } ?: return null
            return openStream(from, "$label|$operationId") { input ->
                val data = java.io.DataInputStream(input)
                check(data.readInt() > 0)
                NotSentStill(readOne(data, keepBytes = false).thumbnail)
            }
        }

        fun write(operationId: String, files: List<com.natvlabs.messagelink.model.OutgoingFile>) =
            sealStream(fileOf(operationId), "$label|$operationId") { out ->
                val data = java.io.DataOutputStream(out)
                data.writeInt(files.size)
                for (file in files) {
                    data.writeUTF(file.name)
                    data.writeUTF(file.mimeType)
                    data.writeInt(file.width ?: -1)
                    data.writeInt(file.height ?: -1)
                    data.writeBoolean(file.voiceSeconds != null)
                    file.voiceSeconds?.let { data.writeDouble(it) }
                    data.writeInt(file.bytes.size)
                    data.write(file.bytes)
                    data.writeInt(file.thumbnail?.size ?: -1)
                    file.thumbnail?.let { data.write(it) }
                }
                data.flush()
            }

        // Every operation's files but [operationIds]' go. A write cut off leaves a .tmp under the same one-way name: it goes with its operation.
        fun keep(operationIds: Set<String>) {
            val kept = operationIds.map { oneWay(it) }
            dir.listFiles()?.filter { file -> kept.none { file.name.startsWith(it) } }?.forEach { it.delete() }
        }
    }

    private val sends = File(context.noBackupFilesDir, "sends-pending.bin")

    override fun readSends(): List<KeptSend> = openText(sends, "sends")?.let {
        runCatching { WireJson.decodeFromString(ListSerializer(KeptSend.serializer()), it) }.getOrNull()
    } ?: emptyList()

    @Synchronized
    override fun writeSends(kept: List<KeptSend>) {
        if (kept.isEmpty()) { sends.delete(); return }
        // Its caller clears a draft on the strength of this: a file not replaced throws (replace).
        sealText(sends, "sends", WireJson.encodeToString(ListSerializer(KeptSend.serializer()), kept))
    }

    private val replies = File(context.noBackupFilesDir, "replies-not-sent.bin")

    override fun readReplies(): List<KeptReply> = openText(replies, "replies")?.let {
        runCatching { WireJson.decodeFromString(ListSerializer(KeptReply.serializer()), it) }.getOrNull()
    } ?: emptyList()

    @Synchronized
    override fun writeReplies(kept: List<KeptReply>) {
        if (kept.isEmpty()) { replies.delete(); return }
        sealText(replies, "replies", WireJson.encodeToString(ListSerializer(KeptReply.serializer()), kept))
    }

    // Notification replies not yet settled, sealed as the rest: their words never go into WorkManager's input or a log.
    private val notificationReplies = File(context.noBackupFilesDir, "notification-replies.bin")

    /**
     * The replies kept; empty when none are, null when some are kept and could not be read. Taken as none, a reply written next replaced them, and one being
     * asked about read as gone.
     */
    fun readNotificationReplies(): List<KeptNotificationReply>? {
        if (!notificationReplies.exists()) return emptyList()
        return openText(notificationReplies, "notification-replies")?.let {
            runCatching { WireJson.decodeFromString(ListSerializer(KeptNotificationReply.serializer()), it) }.getOrNull()
        }
    }

    /**
     * Throws when the list was not kept: the reply's state is written before its send leaves, and a send must not go on a state not kept. Read back to tell:
     * a rename that failed while the old file could not be deleted left the old list in place, and the file was there all the same.
     */
    fun writeNotificationReplies(kept: List<KeptNotificationReply>) {
        if (kept.isEmpty()) {
            notificationReplies.delete()
            check(!notificationReplies.exists()) { "The replies were not let go." }
            return
        }
        sealText(notificationReplies, "notification-replies", WireJson.encodeToString(ListSerializer(KeptNotificationReply.serializer()), kept))
        check(readNotificationReplies() == kept) { "The reply was not kept." }
    }

    private val reminders = File(context.noBackupFilesDir, "reminders.bin")

    fun readReminders(): List<KeptReminder> = openText(reminders, "reminders")?.let {
        runCatching { WireJson.decodeFromString(ListSerializer(KeptReminder.serializer()), it) }.getOrNull()
    } ?: emptyList()

    @Synchronized
    fun writeReminders(kept: List<KeptReminder>) {
        if (kept.isEmpty()) { reminders.delete(); return }
        sealText(reminders, "reminders", WireJson.encodeToString(ListSerializer(KeptReminder.serializer()), kept))
    }

    private fun openText(from: File, part: String): String? = try {
        val bytes = from.readBytes()
        val cipher = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes, 0, IV_LENGTH))
            updateAAD(bound(part))
        }
        GZIPInputStream(cipher.doFinal(bytes, IV_LENGTH, bytes.size - IV_LENGTH).inputStream()).use { it.readBytes() }.decodeToString()
    } catch (e: Exception) {
        null
    }

    private fun open(from: File, part: String): Remembered? = try {
        val clock = System.nanoTime()
        fun lap() = (System.nanoTime() - clock) / 1_000_000
        val bytes = from.readBytes()
        val read = lap()
        val secret = key()
        val keyed = lap()
        val cipher = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.DECRYPT_MODE, secret, GCMParameterSpec(128, bytes, 0, IV_LENGTH))
            updateAAD(bound(part))
        }
        val plain = cipher.doFinal(bytes, IV_LENGTH, bytes.size - IV_LENGTH)
        val opened = lap()
        // The whole copy unzipped as it is decoded: as one text a 15,000-row copy was tens of megabytes on top of the rows it made, and the process ran
        // out of memory reading it (15,000 sample rows held 35 MB less). The head stays one text: it is small, the splash waits on it, and a cold
        // stream read of it took 0.5-0.9 s against 0.4-0.7 s on the debug emulator.
        val remembered = GZIPInputStream(plain.inputStream(), STREAM_BUFFER).use {
            if (part == "head") WireJson.decodeFromString(Remembered.serializer(), it.readBytes().decodeToString())
            else WireJson.decodeFromStream(Remembered.serializer(), it)
        }
        // Where opening the kept list spends its time, in fixed words: the splash waits on the head.
        android.util.Log.i("MessageLink", "kept open part=$part bytes=${bytes.size} read_ms=$read key_ms=${keyed - read} decrypt_ms=${opened - keyed} " +
            "decode_ms=${lap() - opened} heap_mb=${heapMb()}")
        remembered
    } catch (e: Exception) {
        null
    }

    // Encoded straight into the zip, for the same reason as open.
    private fun seal(to: File, part: String, remembered: Remembered) = sealPlain(to, part,
        ByteArrayOutputStream().also { out -> GZIPOutputStream(out, STREAM_BUFFER).use { WireJson.encodeToStream(Remembered.serializer(), remembered, it) } }.toByteArray())

    private fun sealText(to: File, part: String, text: String) =
        sealPlain(to, part, ByteArrayOutputStream().also { out -> GZIPOutputStream(out).use { it.write(text.toByteArray()) } }.toByteArray())

    private fun sealPlain(to: File, part: String, plain: ByteArray) {
        val cipher = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.ENCRYPT_MODE, key())
            updateAAD(bound(part))
        }
        val sealed = cipher.iv + cipher.doFinal(plain)
        replace(to) { it.write(sealed) }
    }

    // A stand-in's files, sealed a piece at a time (SealedPieces).
    private fun pieces(part: String) = SealedPieces(
        sealer = { Cipher.getInstance(TRANSFORMATION).apply { init(Cipher.ENCRYPT_MODE, key()) } },
        opener = { iv -> Cipher.getInstance(TRANSFORMATION).apply { init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv)) } },
        bound = bound(part),
    )

    private fun sealStream(to: File, part: String, write: (java.io.OutputStream) -> Unit) = replace(to) { file ->
        val out = java.io.BufferedOutputStream(file, STREAM_BUFFER)
        pieces(part).seal(out, write)
        out.flush()
    }

    private fun <T> openStream(from: File, part: String, read: (java.io.InputStream) -> T): T? = try {
        java.io.BufferedInputStream(java.io.FileInputStream(from), STREAM_BUFFER).use { pieces(part).open(it, read) }
    } catch (e: Exception) {
        null
    }

    // [to] written whole or not at all.
    private fun replace(to: File, write: (java.io.FileOutputStream) -> Unit) {
        // Its own name: two copies of this cache (the screens' and a job's) writing one file at once each truncated the other's, and one rename then
        // found nothing to move. Still .tmp, which the folder's readers pass over.
        val temporary = File(to.parentFile, to.name + "." + java.util.UUID.randomUUID() + ".tmp")
        try {
            java.io.FileOutputStream(temporary).use { out ->
                write(out)
                out.fd.sync()
            }
            if (!temporary.renameTo(to)) {
                to.delete()
                // Not replaced is a failure the caller sees: a record let go because its words were kept (KeptQueue) must not be let go on nothing.
                if (!temporary.renameTo(to)) throw java.io.IOException("not replaced")
            }
        } finally {
            temporary.delete()
        }
    }

    // Bound to the joined device, and to which of the two it is, so neither can stand in for the other.
    private fun bound(part: String) = "messages-inbox-cache-v1|$part|${server.deviceId}|${hex(server.pin).lowercase()}".toByteArray()

    private fun key(): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply {
            init(
                KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build(),
            )
        }.generateKey()
    }

    private companion object {
        /** One writer at a time across the process: the screens' inbox and a push each have an InboxCache of their own. */
        val LOCK = Any()
        const val ALIAS = "messages.inbox.cache"
        // More than the PC keeps (SqlitePrivateStateStore trims its copies to the newest 64): the list keeps its newest ThreadCopy.KEEP_AHEAD ahead of
        // opening them, with room beside them for older ones opened, so writing the newest never pushes out another of the newest.
        const val KEPT_CONVERSATIONS = 300
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val IV_LENGTH = 12
        const val STREAM_BUFFER = 64 * 1024
    }
}

/** The process's Java heap in use, in megabytes: a phone with a 256 MB heap ran out on the kept list's reads and writes. */
internal fun heapMb() = Runtime.getRuntime().let { (it.totalMemory() - it.freeMemory()) / (1024 * 1024) }
