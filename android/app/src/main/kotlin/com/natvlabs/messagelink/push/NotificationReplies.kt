package com.natvlabs.messagelink.push

import android.content.Context
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.OutOfQuotaPolicy
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import com.natvlabs.messagelink.live.InboxCache
import com.natvlabs.messagelink.live.Journal
import com.natvlabs.messagelink.live.Journaled
import com.natvlabs.messagelink.live.KeptNotificationReply
import com.natvlabs.messagelink.live.SavedServer
import com.natvlabs.messagelink.live.ServerStore
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.NotSent
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.OpStatusParams
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.SendTextParams
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.hex
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull

/**
 * One reply's send, from a notification (a job of its own, [NotificationReplyWorker]) or the car (in its own process, CarMessaging): sent at most once,
 * under the reply's one operation id, and never after [CONNECT_MS] from the tap. [Port] is what reaches the server; this is only the order of things, so a
 * check can run it.
 *
 * Queued (nothing has left the phone): it connects within what is left of [CONNECT_MS], writes may_have_left down immediately before the send is handed to
 * the connection, and sends once. An answer that does not come waits [SETTLE_WAIT_MS], then the server's journal is asked (ops.status) up to
 * [STATUS_TRIES] times. Found may_have_left (the process ended mid-send), it only asks. Never left (no connection in time) is certainly not sent.
 */
internal class ReplyRun(private val port: Port) {
    interface Port {
        /** Wall-clock ms, as the tap's time is kept. */
        fun now(): Long
        /** Writes the reply down as it is now; throws when it could not be kept. */
        fun keep(reply: KeptNotificationReply)
        /**
         * Opens a connection by [until] (wall-clock ms); then [leaving], and only if it says yes, hands the send over once under the reply's operation id.
         * [Answer.NotLeft] whenever nothing was handed over.
         */
        suspend fun send(reply: KeptNotificationReply, until: Long, leaving: () -> Boolean): Answer
        /** The server's journal for [operationId] on a connection of its own; null when it could not be asked. Never sends anything. */
        suspend fun status(operationId: String): OpStatus?
        suspend fun pause(ms: Long)
        /**
         * Asked immediately before the send is handed over: the phone is still joined to the server [reply] was typed for, and (for a notification's) its
         * record is still kept, so a Forget or a join to another server since the tap sends nothing.
         */
        fun current(reply: KeptNotificationReply): Boolean = true
    }

    sealed interface Answer {
        data object Sent : Answer
        class Refused(val message: String) : Answer
        /** Handed over, and no answer that says what became of it. */
        data object Lost : Answer
        data object NotLeft : Answer
    }

    sealed interface Outcome {
        data object Sent : Outcome
        class Refused(val message: String) : Outcome
        data object Maybe : Outcome
        data object NotSent : Outcome
    }

    /** Whether the send may have left the phone, for a run cut short: then it may have gone, and otherwise it certainly did not. */
    @Volatile var left = false
        private set

    suspend fun run(start: KeptNotificationReply): Outcome {
        // Said Not sent already, its words perhaps in the draft: never sent, nor asked about.
        if (start.state == NOT_SENT) return Outcome.NotSent
        if (start.state != QUEUED) {
            left = true
            return settle(start.operationId)
        }
        val until = start.tappedAt + CONNECT_MS
        // A clock now before the tap went back (set by hand, or a network time correction): the minute cannot be told, so it is over.
        fun late() = port.now().let { it >= until || it < start.tappedAt }
        if (late()) return Outcome.NotSent
        val answer = port.send(start, until) {
            // Past the deadline once connected (a frozen app can thaw late), joined elsewhere since, or the state could not be written: nothing goes.
            if (late() || !port.current(start)) return@send false
            if (runCatching { port.keep(start.copy(state = MAY_HAVE_LEFT)) }.isFailure) return@send false
            left = true
            // Again after the write, which can be held up: one written may_have_left and not handed over is asked about later, never sent.
            !late()
        }
        return when (answer) {
            Answer.Sent -> Outcome.Sent
            is Answer.Refused -> Outcome.Refused(answer.message)
            Answer.NotLeft -> Outcome.NotSent
            Answer.Lost -> { port.pause(SETTLE_WAIT_MS); settle(start.operationId) }
        }
    }

    private val journal = Journal(port::status, port::pause)

    // Asked, never sent again: done or refused settles it; running or not known is asked again, and is "may not have gone" in the end.
    private suspend fun settle(operationId: String): Outcome = when (val said = journal.ask(operationId, STATUS_WAITS)) {
        is Journaled.Done -> Outcome.Sent
        is Journaled.Refused -> Outcome.Refused(said.message)
        Journaled.Unknown -> Outcome.Maybe
    }

    companion object {
        const val QUEUED = "queued"
        const val MAY_HAVE_LEFT = "may_have_left"
        /**
         * Settled as certainly not sent: written before its words go to the draft, and kept until they are there. Without
         * it, a record whose removal failed after its words went back would stay queued, and the next start would send
         * words the notification had said were not sent.
         */
        const val NOT_SENT = "not_sent"
        /** From the tap: past it the reply is not sent at all, and its words go to the draft. */
        const val CONNECT_MS = 60_000L
        /** How long a send handed over waits for its answer. */
        const val ANSWER_MS = 30_000L
        /** After an answer that did not come, before the journal is asked: the server may still be sending it. */
        const val SETTLE_WAIT_MS = 30_000L
        const val STATUS_TRIES = 4
        const val STATUS_SPACING_MS = 10_000L
        private val STATUS_WAITS = listOf(0L) + List(STATUS_TRIES - 1) { STATUS_SPACING_MS }
    }
}

/**
 * The notification replies kept on the phone (InboxCache.readNotificationReplies), as the receiver and each job change them: every read-and-write under one
 * lock across the process (each has its own InboxCache). Words certainly not sent go to the draft only from the one that takes their reply off the list
 * under that lock: a receiver that withdrew a reply and the job that then found it gone both put its words back. [Port] is what
 * reaches the files, WorkManager and the draft, so a check can run it.
 */
internal class ReplyQueue(private val port: Port) {
    interface Port {
        /** The replies kept; null when some are kept and could not be read (none kept is empty). */
        fun read(): List<KeptNotificationReply>?
        /** Throws when the list could not be kept as given. */
        fun write(kept: List<KeptNotificationReply>)
        /** Hands [actionId]'s job to WorkManager and waits for it to be kept; throws when that could not be told. */
        fun enqueue(actionId: String)
        /**
         * Puts [reply]'s words in its conversation's draft, once for its action id: what its notification adds of that; empty when there is nowhere for them
         * (joined elsewhere since); null when they could not be written, and its record stays for the next start to try again.
         */
        fun restore(reply: KeptNotificationReply): String?
    }

    sealed interface Begun {
        /** Its job has it, and says the rest. */
        data object Queued : Begun
        /** Certainly not sent: nothing kept and no job will send it. [draft]: what [Port.restore] said. */
        class NotQueued(val draft: String) : Begun
        /** Kept, perhaps with a job, and not known to be let go: it may still be sent. */
        data object Unsure : Begun
    }

    sealed interface Found {
        class Kept(val reply: KeptNotificationReply) : Found
        data object Gone : Found
        data object Unreadable : Found
    }

    sealed interface Released {
        /** Let go by its job: [draft] is what [Port.restore] said, empty when its words were not asked for. */
        class Owned(val draft: String) : Released
        /** Gone already: withdrawn by the receiver, which put its words back and said so. */
        data object Withdrawn : Released
        /** The list could not be read: the reply stays for the next start (NotificationReplies.reconcile). */
        data object Unreadable : Released
        /** Its not_sent could not be written: kept as it was and its words not put back, and queued it may still go at the next start. */
        data object Held : Released
    }

    /**
     * Writes [reply] down and begins its job, [begun] said in between (before the job can finish). Nothing written, or its job not known to be kept and the
     * reply let go while still queued, its words go to the draft.
     */
    fun queue(reply: KeptNotificationReply, begun: () -> Unit = {}): Begun {
        synchronized(LOCK) {
            // Not taken as empty: writing this one alone would replace replies kept and being sent.
            val now = port.read() ?: return Begun.NotQueued(port.restore(reply).orEmpty())
            try {
                port.write(now + reply)
            } catch (e: Exception) {
                return withdraw(reply, enqueued = false)
            }
        }
        runCatching(begun)
        if (runCatching { port.enqueue(reply.actionId) }.isSuccess) return Begun.Queued
        // Only the wait for WorkManager may have failed, with the job begun all the same: one that has taken the reply up (or settled it) says the rest.
        synchronized(LOCK) { return withdraw(reply, enqueued = true) }
    }

    // Under LOCK. Only while still queued (nothing has left), and written not_sent first: its words then go to the draft, never while a job could send it.
    private fun withdraw(reply: KeptNotificationReply, enqueued: Boolean): Begun {
        val now = port.read() ?: return Begun.Unsure
        val kept = now.firstOrNull { it.actionId == reply.actionId }
            // Its job settled it already, or (never enqueued) the write never landed.
            ?: return if (enqueued) Begun.Queued else Begun.NotQueued(port.restore(reply).orEmpty())
        if (kept.state != ReplyRun.QUEUED) return Begun.Queued
        return handBack(now, kept)?.let { Begun.NotQueued(it) } ?: Begun.Unsure
    }

    /**
     * Under LOCK, [kept] certainly not sent: written not_sent, then its words to the draft, then let go. Null when not_sent could not be written (kept as it
     * was, so it may still go); otherwise what [Port.restore] said, empty when the words could not go back and the not_sent record stays for the next start
     * to try again. One that could not be let go stays not_sent, and the next start puts its words back again (once per action id while not yet filed).
     */
    private fun handBack(now: List<KeptNotificationReply>, kept: KeptNotificationReply): String? {
        val ended = kept.copy(state = ReplyRun.NOT_SENT)
        val marked = now.map { if (it.actionId == kept.actionId) ended else it }
        if (kept != ended) {
            try {
                port.write(marked)
            } catch (e: Exception) {
                return null
            }
        }
        val draft = port.restore(ended) ?: return ""
        runCatching { port.write(marked.filter { it.actionId != kept.actionId }) }
        return draft
    }

    fun find(actionId: String): Found = synchronized(LOCK) {
        val now = port.read() ?: return Found.Unreadable
        now.firstOrNull { it.actionId == actionId }?.let { Found.Kept(it) } ?: Found.Gone
    }

    /** Every reply kept; null when they could not be read. */
    fun all(): List<KeptNotificationReply>? = synchronized(LOCK) { port.read() }

    /** Whether [actionId]'s reply is still kept to be sent: false when withdrawn, settled (not_sent included), or the list could not be read. */
    fun isKept(actionId: String): Boolean = synchronized(LOCK) {
        port.read()?.any { it.actionId == actionId && it.state != ReplyRun.NOT_SENT } == true
    }

    /** Writes [kept] in place of its reply; throws when it is no longer kept to be sent (let go or settled meanwhile) or could not be written. */
    fun keep(kept: KeptNotificationReply) = synchronized(LOCK) {
        val now = checkNotNull(port.read()) { "The replies could not be read." }
        check(now.any { it.actionId == kept.actionId && it.state != ReplyRun.NOT_SENT }) { "The reply is no longer kept." }
        port.write(now.map { if (it.actionId == kept.actionId) kept else it })
    }

    /**
     * The job's end: [actionId]'s reply let go; when [restore] (certainly not sent), written not_sent and its words put in the draft first. The words go
     * before the record is let go, so a process ended in between does this again at its next start.
     */
    fun release(actionId: String, restore: Boolean): Released = synchronized(LOCK) {
        val now = port.read() ?: return Released.Unreadable
        val kept = now.firstOrNull { it.actionId == actionId } ?: return Released.Withdrawn
        if (!restore) {
            runCatching { port.write(now.filter { it.actionId != actionId }) }
            return Released.Owned("")
        }
        handBack(now, kept)?.let { Released.Owned(it) } ?: Released.Held
    }

    companion object {
        private val LOCK = Any()

        /**
         * What a job's notification says of [outcome] once [released]: certainly not sent, but not_sent not written (Held, or a list that could not be read),
         * a queued reply may still go at the next start, so it is said as may not have gone until not_sent is kept.
         */
        fun said(outcome: ReplyRun.Outcome, released: Released): ReplyRun.Outcome {
            val notSent = outcome is ReplyRun.Outcome.Refused || outcome == ReplyRun.Outcome.NotSent
            return if (notSent && (released == Released.Held || released == Released.Unreadable)) ReplyRun.Outcome.Maybe else outcome
        }
    }
}

/**
 * Reply from a notification, which is also how Android Auto's notification Reply arrives. The receiver has about ten
 * seconds, and on a weak signal Tailscale and the server can take longer, so a reply only begins there: it is written down
 * sealed ([InboxCache.writeNotificationReplies]), the notification says Sending…, and an expedited job
 * ([NotificationReplyWorker]) sends it ([ReplyRun]). WorkManager's input is the action's id alone, never the words.
 */
object NotificationReplies {
    private const val ACTION = "action"
    /** The longest a job runs, inside the three minutes Android gives an expedited one. */
    internal const val JOB_MS = 165_000L
    /** How long the receiver waits for WorkManager to keep the job, inside its ten seconds. */
    private const val ENQUEUE_MS = 4_000L
    private const val STATUS_MS = 15_000L
    internal const val SENDING = "Sending…"
    internal const val MAYBE = "Your reply may not have gone. Open Message Link to see."
    private const val UNREACHED = "Not sent: Message Link Server couldn't be reached."
    internal const val NOT_QUEUED = "$UNREACHED Open Message Link to try again."

    // The kept replies of [saved]'s server, through [cache].
    private fun queueOf(context: Context, saved: SavedServer, cache: InboxCache) = ReplyQueue(object : ReplyQueue.Port {
        override fun read() = cache.readNotificationReplies()
        override fun write(kept: List<KeptNotificationReply>) = cache.writeNotificationReplies(kept)
        // Waited for, inside the receiver's time: an enqueue that fails later would leave the reply with no job. One the process ends before is found at
        // the next start (reconcile).
        override fun enqueue(actionId: String) { startJob(context, actionId).result.get(ENQUEUE_MS, java.util.concurrent.TimeUnit.MILLISECONDS) }
        override fun restore(reply: KeptNotificationReply) = NotificationActions.restoreWords(context, saved, reply.chatId, reply.text, reply.actionId)
    })

    /**
     * Begins a reply tapped in [chatId]'s notification, posted while the phone was joined as [device] (null when the
     * notification does not say). Null when begun; otherwise what its notification says instead, when it could not be
     * written down and its job begun (nothing is sent then, and its words go to the draft), or the phone has joined another
     * server since the notification was posted.
     */
    internal fun queue(context: Context, chatId: String, text: String, device: String?): String? {
        val saved = ServerStore(context).read() ?: return NOT_QUEUED
        if (device != null && device != saved.deviceId) return NOT_QUEUED
        val cache = InboxCache(context, saved)
        val reply = KeptNotificationReply(ProtocolSession.newOperationId(), ProtocolSession.newOperationId(), chatId, text, saved.deviceId, hex(saved.pin),
            System.currentTimeMillis(), ReplyRun.QUEUED)
        // Sending… is said before the job can finish, so its outcome is never followed by this.
        return when (val begun = queueOf(context, saved, cache).queue(reply) { Notifications.note(context, chatId, SENDING) }) {
            ReplyQueue.Begun.Queued -> { PhoneDiary.write("action reply queued"); null }
            is ReplyQueue.Begun.NotQueued -> UNREACHED + begun.draft.ifEmpty { " Open Message Link to try again." }
            // A job may still send it.
            ReplyQueue.Begun.Unsure -> MAYBE
        }
    }

    private fun startJob(context: Context, actionId: String): androidx.work.Operation {
        val request = OneTimeWorkRequestBuilder<NotificationReplyWorker>()
            .setInputData(workDataOf(ACTION to actionId))
            .setExpedited(OutOfQuotaPolicy.RUN_AS_NON_EXPEDITED_WORK_REQUEST)
            .build()
        // KEEP passes over only a job still waiting or running for this action: one that ended lets a new one begin (reconcile).
        return WorkManager.getInstance(context).enqueueUniqueWork("notification-reply-$actionId", ExistingWorkPolicy.KEEP, request)
    }

    /**
     * At each start of the process: a reply kept with no job waiting or running for it (the process ended between writing it down and its job being kept,
     * or its job ended without letting it go) gets one. The job settles it as ever: queued past its minute is not sent and its words go to the draft;
     * may_have_left is only asked about.
     */
    internal fun reconcile(context: Context) {
        val saved = ServerStore(context).read() ?: return
        val cache = InboxCache(context, saved)
        val kept = runCatching { queueOf(context, saved, cache).all() }.getOrNull().orEmpty()
        if (kept.isEmpty()) return
        for (reply in kept) runCatching { startJob(context, reply.actionId) }
        PhoneDiary.write("action reply reconciled count=${kept.size}")
    }

    /** The job for [actionId]: sends or asks after the reply kept under it, says what became of it in its notification and the diary, and lets it go. */
    internal suspend fun settle(context: Context, actionId: String) {
        val saved = ServerStore(context).read() ?: return PhoneDiary.write("action reply dropped reason=gone")
        val queue = queueOf(context, saved, InboxCache(context, saved))
        val reply = when (val found = queue.find(actionId)) {
            is ReplyQueue.Found.Kept -> found.reply
            ReplyQueue.Found.Gone -> return PhoneDiary.write("action reply dropped reason=gone")
            // Kept still, as far as anyone can tell, and not taken as gone: the next start's job asks again and settles it (queued past its minute is not
            // sent, and its words go to the draft).
            ReplyQueue.Found.Unreadable -> return PhoneDiary.write("action reply unreadable")
        }
        // Joined again since the tap: the words belong to the server they were typed for.
        if (reply.deviceId != saved.deviceId || reply.pin != hex(saved.pin)) {
            queue.release(actionId, restore = false)
            return PhoneDiary.write("action reply dropped reason=server")
        }
        // Said Not sent already: only its words are still to go to the draft, or its record to be let go.
        if (reply.state == ReplyRun.NOT_SENT) {
            val back = (queue.release(actionId, restore = true) as? ReplyQueue.Released.Owned)?.draft.orEmpty().isNotEmpty()
            return PhoneDiary.write("action reply restored draft=$back")
        }
        if (reply.state != ReplyRun.QUEUED) PhoneDiary.write("action reply resumed state=${reply.state}")
        // Let go of meanwhile (Forget, the receiver withdrew it, or another job settled it): nothing is written back, and nothing is sent (current).
        val port = ServerPort(context, saved, keeper = { kept -> queue.keep(kept) }, kept = { queue.isKept(actionId) })
        val outcome = bounded(context, saved, ReplyRun(port), reply)
        // Words certainly not sent go to the draft from whoever takes the record: withdrawn by the receiver, it said so and put them back already.
        val notSent = outcome is ReplyRun.Outcome.Refused || outcome == ReplyRun.Outcome.NotSent
        val released = queue.release(actionId, restore = notSent)
        val draft = when (released) {
            is ReplyQueue.Released.Owned -> released.draft
            ReplyQueue.Released.Withdrawn -> return PhoneDiary.write("action reply withdrawn")
            // Not let go, nor its words put back: the next start's job does both.
            ReplyQueue.Released.Unreadable, ReplyQueue.Released.Held -> ""
        }
        val (words, said) = wordsOf(reply, ReplyQueue.said(outcome, released), draft)
        Notifications.note(context, reply.chatId, words, replacing = SENDING)
        PhoneDiary.write(ActionLines.reply(said, System.currentTimeMillis() - reply.tappedAt, ActionLines.notificationVia(Notifications.inCar(context))))
        if (outcome == ReplyRun.Outcome.Sent || outcome == ReplyRun.Outcome.Maybe) NotificationActions.catchUpAfter(context)
    }

    /**
     * The car's Reply (CarMessaging), in its own process: the same once-only send and the same rules as a notification's, with nothing written down, as no job
     * picks it up again. What the car and the notification say of it; [said] hears the diary's word.
     */
    internal suspend fun sendNow(context: Context, chatId: String, text: String, said: (String) -> Unit): String {
        val saved = ServerStore(context).read() ?: return "$UNREACHED Open Message Link to try again.".also { said("failed") }
        val reply = KeptNotificationReply(ProtocolSession.newOperationId(), ProtocolSession.newOperationId(), chatId, text, saved.deviceId, hex(saved.pin),
            System.currentTimeMillis(), ReplyRun.QUEUED)
        val outcome = bounded(context, saved, ReplyRun(ServerPort(context, saved, keeper = {})), reply)
        val notSent = outcome is ReplyRun.Outcome.Refused || outcome == ReplyRun.Outcome.NotSent
        val (words, word) = wordsOf(reply, outcome, if (notSent) NotificationActions.keptWords(context, saved, reply.chatId, reply.text) else "")
        said(word)
        return words
    }

    // The run within the job's bound, holding the phone's node throughout (a status asked after a pause would otherwise start it again). Cut short, a send
    // that may have left may have gone; otherwise it certainly did not.
    private suspend fun bounded(context: Context, saved: SavedServer, run: ReplyRun, reply: KeptNotificationReply): ReplyRun.Outcome {
        val outcome = try {
            withTimeoutOrNull(JOB_MS) { holdingTunnel(context, saved) { run.run(reply) } }
        } catch (e: Exception) {
            if (e is CancellationException && e !is TimeoutCancellationException) throw e
            PhoneDiary.write("action reply failed type=${e.javaClass.simpleName}")
            null
        }
        return outcome ?: if (run.left) ReplyRun.Outcome.Maybe else ReplyRun.Outcome.NotSent
    }

    // What the notification says, and the diary's word (ActionLines.reply). [draft]: what putting words that certainly did not go in the draft added
    // (NotificationActions.keptWords), empty when they were not put there.
    private fun wordsOf(reply: KeptNotificationReply, outcome: ReplyRun.Outcome, draft: String): Pair<String, String> = when (outcome) {
        ReplyRun.Outcome.Sent -> reply.text to "sent"
        ReplyRun.Outcome.Maybe -> MAYBE to "maybe"
        is ReplyRun.Outcome.Refused -> ("Not sent: ${outcome.message.ifBlank { "the service didn't take it" }}" + draft) to "refused"
        ReplyRun.Outcome.NotSent -> (UNREACHED + draft.ifEmpty { " Open Message Link to try again." }) to "failed"
    }

    // The server as the run sees it: a connection of its own for the send, and one for each status asked.
    private class ServerPort(
        private val context: Context, private val saved: SavedServer, private val keeper: (KeptNotificationReply) -> Unit,
        /** Whether the reply's record is still kept (a car's reply has none). */
        private val kept: () -> Boolean = { true },
    ) : ReplyRun.Port {
        override fun now() = System.currentTimeMillis()

        override fun keep(reply: KeptNotificationReply) = keeper(reply)

        override fun current(reply: KeptNotificationReply): Boolean {
            val now = ServerStore(context).read() ?: return false
            return now.deviceId == reply.deviceId && hex(now.pin) == reply.pin && kept()
        }

        override suspend fun send(reply: KeptNotificationReply, until: Long, leaving: () -> Boolean): ReplyRun.Answer {
            val connection = try {
                withTimeout((until - now()).coerceAtLeast(1)) { openServer(context, saved) }
            } catch (e: Exception) {
                if (e is CancellationException && e !is TimeoutCancellationException) throw e
                return ReplyRun.Answer.NotLeft
            }
            try {
                if (!leaving()) return ReplyRun.Answer.NotLeft
                // A job stopped while that was written sends nothing: written may_have_left, it is only asked about when it runs again.
                kotlin.coroutines.coroutineContext.ensureActive()
                return try {
                    withTimeout(ReplyRun.ANSWER_MS) {
                        connection.call(Methods.MessagesSend, paramsOf(SendTextParams(reply.operationId, reply.chatId, reply.text)), SendReceipt.serializer(), mutating = true)
                    }
                    ReplyRun.Answer.Sent
                } catch (e: NotSent) {
                    // Never written to the connection: certainly not sent.
                    ReplyRun.Answer.NotLeft
                } catch (e: ServerRefused) {
                    when {
                        e.error.done -> ReplyRun.Answer.Sent
                        e.error.uncertain -> ReplyRun.Answer.Lost
                        else -> ReplyRun.Answer.Refused(e.error.message)
                    }
                } catch (e: Exception) {
                    if (e is CancellationException && e !is TimeoutCancellationException) throw e
                    // The connection ended, no answer in time, or one that could not be read: handed over, so it may have gone.
                    ReplyRun.Answer.Lost
                }
            } finally {
                connection.close()
            }
        }

        override suspend fun status(operationId: String): OpStatus? = try {
            withTimeoutOrNull(STATUS_MS) { withServer(context, saved) { it.call(Methods.OpsStatus, paramsOf(OpStatusParams(operationId)), OpStatus.serializer()) } }
        } catch (e: Exception) {
            if (e is CancellationException && e !is TimeoutCancellationException) throw e
            null
        }

        override suspend fun pause(ms: Long) = delay(ms)
    }
}

/**
 * A notification's reply, sent outside the receiver ([NotificationReplies.settle]). Expedited where Android allows; stopped by Android before it finishes, it
 * runs again and finds the reply as it was written down: queued is sent only within its minute, and may_have_left is only asked about.
 */
class NotificationReplyWorker(context: Context, parameters: WorkerParameters) : CoroutineWorker(context, parameters) {
    override suspend fun doWork(): Result {
        val action = inputData.getString("action") ?: return Result.success()
        NotificationReplies.settle(applicationContext, action)
        return Result.success()
    }
}
