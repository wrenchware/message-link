package com.wrenchware.messages.push

import com.wrenchware.messages.live.Remembered
import com.wrenchware.messages.live.Replica
import com.wrenchware.messages.live.OfflineInbox
import com.wrenchware.messages.protocol.*
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch
import kotlinx.serialization.json.decodeFromJsonElement

/**
 * A read-only catch-up, shared by the Firebase job and the JVM checks. What changed while the phone was away, the list's rows and
 * every conversation's messages together, is one read of the server's one ordered feed (history.feed) from where the list stood: no per-conversation read,
 * no list read whole, and no service read on the server, which answers from its own store. The event replay beside it is for the shared rows alone, so the
 * kept feed position can move on when the replay was taken in as the screens take it.
 */
internal object PushRefresh {
    suspend fun read(
        connection: Connection,
        kept: Remembered?,
        // Where the feed is read from: the screens' own revision when their inbox is alive, the kept list's otherwise.
        since: String?,
        // One answer of the feed into the list and the copies, with the revision its read began from; with the last answer of a read, the revision it reached
        // and, after a start-over, every row it listed (any other left the list).
        take: suspend (HistoryFeedResult, String?, Pair<String, Set<String>?>?) -> Unit,
        // After the catch-up, how long to stay on the connection reading what changes live: a reply sent from the PC right after a message arrives
        // comes as a normal-priority push, which Android holds back. 0 reads only what was missed.
        lingerMs: Long = 0,
        stillWanted: () -> Boolean = { true },
        // Fixed-format progress lines (PhoneDiary): the replay's size, the feed's, the move.
        step: (String) -> Unit = {},
        // Called once the replay has been read through, when it was taken in whole as the screens take it (shared commits applied in order, no resync, no
        // change of identity): the feed position the inbox cache may move to, and the shared rows as of it. Opening the app then has nothing to replay;
        // without it, opening replays every event the background catch-up already brought (106 in one measured case).
        advance: (suspend (FeedPosition, Replica) -> Unit)? = null,
        from: FeedPosition? = kept?.feed,
    ): Int = coroutineScope {
        // A connection that has not stated its presence counts as in front. Background reads must never suppress the next push, mark a conversation
        // read, resume an outbox, or change the server's private-reading preference.
        val inbox = kept?.let(::OfflineInbox)
        val privateReading = SharedKeys.PrivateReadingWords.filter { inbox?.readsPrivately(it) ?: true }
        connection.call(Methods.ClientState, paramsOf(ClientStateParams(false, false, privateReading, true)))
        val subscribed = connection.call(Methods.EventsSubscribe, paramsOf(EventsSubscribeParams(from?.seq, from?.epoch)), EventsSubscribed.serializer())
        val guard = Any()
        var whole = subscribed.resync
        // Something changed after the replay, while lingering: the feed is read again.
        var again = false
        var advanceable = advance != null && kept?.feed != null && kept.position != null && from == kept.feed
        val replica = if (advanceable) Replica(connection).also { it.seed(kept!!.shared, kept.position, kept.revs) } else null
        val replayed = CompletableDeferred<Unit>()
        if (subscribed.resync || from != null && from.seq >= subscribed.head) replayed.complete(Unit)
        // Keep draining while the feed is read, so a busy provider cannot overflow this connection's inbox.
        val reader = launch {
            try {
                for (frame in connection.events) {
                    if (frame.seq > subscribed.head && replayed.isCompleted) {
                        if (frame.kind == EventKinds.Realtime || frame.kind == EventKinds.History || frame.kind == EventKinds.Row) synchronized(guard) { again = true }
                        continue
                    }
                    // The replay's other kinds, as the screens take them (LiveInbox.frame): a shared commit applied in order, a state that changes nothing
                    // kept. Anything else leaves the position where it was, and the screens' own replay covers it.
                    when (frame.kind) {
                        EventKinds.Shared -> {
                            val change = frame.payload?.let { WireJson.decodeFromJsonElement(SharedChange.serializer(), it) }
                            if (change == null || replica == null || !replica.apply(change)) synchronized(guard) { advanceable = false }
                        }
                        EventKinds.State -> {
                            val identity = frame.payload?.let { WireJson.decodeFromJsonElement(HostState.serializer(), it) }?.identity
                            if (identity != null && (SharedKeys.profileOf(identity.localKey) != kept?.profile ||
                                    identity.savedScopes.filter { it.scope.isNotBlank() }.associate { it.accountId to it.scope } != kept?.savedScopes))
                                synchronized(guard) { advanceable = false }
                        }
                        EventKinds.Realtime -> {
                            val event = frame.payload?.let { WireJson.decodeFromJsonElement(RealtimeEvent.serializer(), it) }
                            if (event?.kind in setOf(RealtimeKind.Connected, RealtimeKind.ResyncRequired, RealtimeKind.Unknown)) synchronized(guard) { whole = true }
                        }
                        EventKinds.Resync -> synchronized(guard) { whole = true }
                        EventKinds.History, EventKinds.Row, EventKinds.Typing -> {}
                        else -> synchronized(guard) { advanceable = false }
                    }
                    if (frame.seq >= subscribed.head) replayed.complete(Unit)
                }
                replayed.completeExceptionally(ConnectionLost())
            } catch (e: Exception) {
                replayed.completeExceptionally(e)
                if (e is CancellationException) throw e
            }
        }
        // The feed from [revision], answer after answer, each taken as it comes; the revision reached and how many rows and changes it brought.
        // The revision to read on from next: where this read got, unless it was a start-over, which the taker may not have taken (a background one is
        // left to the screens): reading on from there would commit a list never given its start-over.
        suspend fun feed(revision: String?): Pair<String?, Int> {
            var at = revision
            var page: String? = null
            var listed: HashSet<String>? = null
            var items = 0
            while (stillWanted()) {
                val result = connection.call(Methods.HistoryFeed, paramsOf(HistoryFeedParams(if (page == null) at else null, page)), HistoryFeedResult.serializer())
                if (result.reset) listed = HashSet()
                listed?.addAll(result.rows.map { it.id })
                items += result.rows.size + result.changes.size + result.removedRows.size
                val last = result.next == null && !result.more
                take(result, revision, if (last) result.revision to listed else null)
                if (result.next != null) { page = result.next; continue }
                page = null
                at = result.revision
                if (!result.more) break
            }
            step("catch-up feed items=$items reset=${listed != null}")
            return (if (listed != null) revision else at) to items
        }
        try {
            replayed.await()
            step("catch-up replayed head=${subscribed.head} from=${from?.seq} resync=${subscribed.resync}")
            var (revision, count) = feed(since)
            // A place in another run of the server (it restarted) says nothing about this one.
            val through = FeedPosition(subscribed.epoch, if (from?.epoch == subscribed.epoch) maxOf(subscribed.head, from.seq) else subscribed.head)
            if (replica != null && synchronized(guard) { advanceable && !whole }) advance!!(through, replica)
            // Lingering: what changed since, read a second after it came, until the time is up or the screens have their own feed.
            val until = System.currentTimeMillis() + lingerMs
            while (lingerMs > 0 && stillWanted()) {
                val left = until - System.currentTimeMillis()
                if (left <= 0) break
                kotlinx.coroutines.delay(minOf(left, 1000))
                if (!synchronized(guard) { again.also { again = false } }) continue
                val (next, items) = feed(revision)
                revision = next
                count += items
            }
            count
        } finally { reader.cancel() }
    }
}
