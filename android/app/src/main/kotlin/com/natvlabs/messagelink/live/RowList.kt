package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.FeedPosition
import com.natvlabs.messagelink.protocol.HistoryFeedResult

/**
 * The conversation rows the phone holds, and how far through the server's one ordered feed (history.feed, protocol 25) they are. Read as a map; changed
 * only through what this says, so each change made here counts against a page read before it ([changedHere]), and where the feed stands is kept with the
 * rows only while nothing is owed. Called on LiveInbox's one thread only.
 */
internal class RowList private constructor(private val rows: LinkedHashMap<String, ChatSummary>) : Map<String, ChatSummary> by rows {
    constructor() : this(LinkedHashMap())

    /** How much of the list to read next: a whole read asked for while a newest page is read follows it. */
    enum class Read { Newest, Whole }

    /** What is kept with the rows (Remembered): where they stand in the feed, null while a whole read is owed, and what is still owed a read. */
    class Kept(val rows: List<ChatSummary>, val feed: FeedPosition?, val owed: List<String>, val revision: String?)

    // Counts the row changes made outside the list read, so a page read before a row changed never puts the older row back.
    private var tick = 0L
    private val touched = HashMap<String, Long>()
    /** Conversations whose read failed (a connection that went): read again at the next catch-up, and kept with the list until then. */
    private val owed = LinkedHashSet<String>()
    private var wanted: Read? = null
    /** A whole read of the list is owed (the feed started over, or an event was cut off): until it has been read, no position is kept with the list. */
    var wholeOwed = false
        private set
    /** The last event acted on, as kept with the list (null until there is one). */
    private var fed: FeedPosition? = null
    /** Set once the inbox cache has been read back whole: until then a copy kept would hold only its head. */
    private var recalled = false
    /** Set once a list has been read from the server: from then on the rows are the server's, and nothing kept goes back in. */
    var listedOnce = false
        private set
    /** Where the one feed stands: the list and every copy held or kept have taken what changed up to it. */
    var revision: String? = null
        private set
    /** The push read whose answer was not taken: its revision is not committed when its last answer comes. Null when none is being skipped. */
    private var skipped: Skipped? = null
    private data class Skipped(val since: String?)

    /** Whether there is a list to draw or keep (rows kept, or the first page read). */
    val hasList get() = rows.isNotEmpty() || listedOnce

    /** The version a read begins at: a row changed here after it is newer than what the read brings. */
    fun version() = tick

    /** [id]'s row changed here (a send, a deletion, an event): [row] as it is now, null for gone, which owes no read. Newer than any page read before it. */
    fun changedHere(id: String, row: ChatSummary?) {
        if (row == null) { rows.remove(id); owed -= id } else rows[id] = row
        touched[id] = ++tick
    }

    /** [id]'s read failed with the connection: read again at the next catch-up, even by the next run of the app. */
    fun owe(id: String) { owed += id }

    fun owed(): List<String> = owed.toList()

    /**
     * [id] read back: [row] as the server has it now, or null when it was refused or unreadable. Nothing more is owed either way; the row goes in unless a
     * change here is newer than [asked], the version the read began at (null for a read in order, which always goes in).
     */
    fun readBack(id: String, row: ChatSummary?, asked: Long?) {
        owed -= id
        if (row == null || asked != null && changedSince(id, asked)) return
        changedHere(id, row)
    }

    /**
     * One answer of the feed, read from [version]: its rows replace theirs and a row it removed leaves ([left] each), unless the row changed here since;
     * a row it brought that did is owed a read as it is now, since the feed's revision moves past it.
     */
    fun take(answer: HistoryFeedResult, version: Long, left: (String) -> Unit) {
        val skipped = ArrayList<String>()
        for (row in answer.rows) {
            if (changedSince(row.id, version)) { skipped += row.id; continue }
            rows[row.id] = row
            owed -= row.id
        }
        for (id in answer.removedRows) if (!changedSince(id, version)) gone(id, left)
        owed += skipped
    }

    /**
     * A read from [version] done, reaching [revision]. A start-over lists every row ([listed]): any other row has left ([left] each), unless it changed
     * here since.
     */
    fun finish(revision: String?, listed: Set<String>?, version: Long, left: (String) -> Unit) {
        listed?.let { all -> rows.keys.filter { it !in all && !changedSince(it, version) }.forEach { gone(it, left) } }
        this.revision = revision
    }

    /**
     * A push's read of the feed begins (PushTarget), at the version returned. It also ends what a read before it skipped: one cut off before its last
     * answer would otherwise hold back every later one.
     */
    fun pushRead(): Long {
        skipped = null
        return tick
    }

    /** An answer of the push read from [since] not taken: the rest of that read commits nothing; its [last] answer ends that. */
    fun pushSkipped(since: String?, last: Boolean) {
        skipped = if (last) null else Skipped(since)
    }

    /** The last answer of the push read from [since] taken: as [finish], unless one of that read's answers was not taken. */
    fun pushDone(since: String?, revision: String, listed: Set<String>?, version: Long, left: (String) -> Unit) {
        val held = skipped
        if (held == null || held.since != since) finish(revision, listed, version, left)
        skipped = null
    }

    /** A read of the list asked for: [Read.Whole] also owes one until it is done. */
    fun want(read: Read) {
        if (read == Read.Whole) wholeOwed = true
        if (wanted.let { it == null || read > it }) wanted = read
    }

    /** The read to make next, if one is wanted; asking takes it. */
    fun nextRead(): Read? = wanted.also { wanted = null }

    /** An event was cut off by the connection: everything is read again, and no position is kept until then. */
    fun cutOff() {
        wholeOwed = true
        wanted = Read.Whole
    }

    /** A list read is done: the rows are the server's, kept from here on with where the feed stands, unless another whole read was asked for meanwhile. */
    fun listed() {
        listedOnce = true
        if (wanted != Read.Whole) wholeOwed = false
    }

    /** The event at [at] was acted on: the next run of the app resumes after it. */
    fun acted(at: FeedPosition) { fed = at }

    /** Whether the events acted on reach [seq]. */
    fun reached(seq: Long) = (fed?.seq ?: 0) >= seq

    /**
     * Rows the last run kept, read back: its head, or the [whole] copy the kept revision belongs to, which replaces head rows not changed here since
     * (some may have been deleted). A row the feed or a change here brought is newer and stays. False, taking nothing, once a list has been read.
     */
    fun recall(kept: Remembered, whole: Boolean): Boolean {
        if (listedOnce) return false
        if (whole) {
            rows.keys.removeAll { it !in touched }
            revision = kept.listRevision
        }
        kept.chats.forEach { if (it.id !in rows && it.id !in touched) rows[it.id] = it }
        return true
    }

    /** Where [kept] stood in the feed, and what it still owed a read: the session resumes there, and the catch-up reads those. */
    fun resume(kept: Remembered) {
        owed += kept.owed
        if (fed == null) fed = kept.feed
    }

    /** The kept copy has been read back, or there is none to read. */
    fun recalled() { recalled = true }

    /**
     * What to keep now, with [alsoOwed] (reads under way) owed too; null when nothing should be written: no list yet, or only the kept head is back,
     * whose rest would be written over and never read again by a phone that resumes.
     */
    fun toKeep(alsoOwed: Collection<String>): Kept? {
        if (!hasList || !recalled && !listedOnce) return null
        return Kept(rows.values.toList(), if (wholeOwed) null else fed, (owed + alsoOwed).toList(), revision)
    }

    private fun changedSince(id: String, version: Long) = (touched[id] ?: Long.MIN_VALUE) > version

    // A row that left the list: no read is owed for it, and a page read before now does not bring it back.
    private fun gone(id: String, left: (String) -> Unit) {
        changedHere(id, null)
        left(id)
    }
}
