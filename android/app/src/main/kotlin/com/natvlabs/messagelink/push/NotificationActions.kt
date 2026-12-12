package com.natvlabs.messagelink.push

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import androidx.core.app.RemoteInput
import com.natvlabs.messagelink.live.InboxCache
import com.natvlabs.messagelink.live.OfflineInbox
import com.natvlabs.messagelink.live.ReadClears
import com.natvlabs.messagelink.live.ReadState
import com.natvlabs.messagelink.live.ServerStore
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import java.time.Instant

/**
 * Reply and Mark as read from a notification, without opening the app. A reply is written down and sent by a job of its
 * own (NotificationReplies), once under its own operation id and never again by itself: the receiver's ten seconds are
 * too few on a weak signal. Mark as read is one call (one per unread member for a merge in the car) on a connection of its own to the joined server (through the phone's
 * Tailscale for a server on the tailnet), within the receiver's time and never later: Google Voice marks the whole
 * thread, so a late read could take in what arrived since.
 */
class NotificationActions : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val chatId = intent.getStringExtra(Notifications.EXTRA_CHAT) ?: return
        val device = intent.getStringExtra(Notifications.EXTRA_DEVICE)
        // Reply's intent is mutable, so whoever sent it could have replaced its extras: only the words typed are taken from what was added to it.
        if (!NotificationIdentity.matches(intent.identifier, chatId, device)) {
            scope.launch { PhoneDiary.write("action refused reason=identity") }
            return
        }
        val pending = goAsync()
        val app = context.applicationContext
        scope.launch {
            // The diary's line, given where it came from (ActionLines), once the action is done.
            var line: ((String) -> String)? = null
            try {
                when (intent.action) {
                    REPLY -> {
                        val text = RemoteInput.getResultsFromIntent(intent)?.getCharSequence(Notifications.REPLY_KEY)?.toString()?.trim().orEmpty()
                        // Only begun here: the job says the rest, in the notification and the diary. Not written down, nothing is sent.
                        val failed = if (text.isEmpty()) null else runCatching { NotificationReplies.queue(app, chatId, text, device) }.getOrElse { NotificationReplies.NOT_QUEUED }
                        if (failed != null) {
                            val said = if (failed == NotificationReplies.MAYBE) "maybe" else "failed"
                            line = { via -> ActionLines.reply(said, 0, via) }
                            // In place of Sending…, which queue may have said already: left beside the failure, it would read as still going.
                            Notifications.note(app, chatId, failed, replacing = NotificationReplies.SENDING)
                        }
                    }
                    READ -> {
                        val messageId = intent.getStringExtra(Notifications.EXTRA_MESSAGE) ?: return@launch
                        val began = android.os.SystemClock.uptimeMillis()
                        val (ok, cleared) = read(app, chatId, listOf(ReadState.Ask(chatId, messageId)), device)
                        val ms = android.os.SystemClock.uptimeMillis() - began
                        line = { via -> ActionLines.read(ok, ms, via, cleared) }
                        if (ok) Notifications.read(app, chatId)
                        if (ok) catchUpAfter(app)
                    }
                }
            } finally {
                pending.finish()
                // Android Auto's own notification Reply and Mark as read come here as the phone's do; whether it was running
                // is asked only now, as its provider may have to start, and that must hold up neither the action, the
                // notification nor the receiver.
                line?.let { PhoneDiary.write(it(ActionLines.notificationVia(Notifications.inCar(app)))) }
            }
        }
    }

    companion object {
        const val REPLY = "com.natvlabs.messagelink.REPLY"
        const val READ = "com.natvlabs.messagelink.READ"
        // A receiver has about ten seconds; Tailscale wakes in one or two.
        private const val BUDGET_MS = 9_000L
        // Kept back from the clearing after a read for closing the connection inside the budget.
        private const val CLOSE_MS = 500L
        private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

        // The car's Reply (car/CarMessaging.kt). The car's service is bound rather than a receiver, so it is sent here (NotificationReplies.sendNow) with a
        // minute to connect and the same once-only rules. What the notification says of it afterwards, said to the diary with [via] beside it, so the car's
        // answer never waits on the diary's file.
        internal suspend fun reply(context: Context, chatId: String, text: String, via: String): String {
            val began = android.os.SystemClock.uptimeMillis()
            var outcome = "failed"
            val words = NotificationReplies.sendNow(context, chatId, text) { outcome = it }
            val ms = android.os.SystemClock.uptimeMillis() - began
            scope.launch { PhoneDiary.write(ActionLines.reply(outcome, ms, via)) }
            if (outcome == "sent" || outcome == "maybe") catchUpAfter(context.applicationContext)
            return words
        }

        // The car's Mark as read of [chatId], telling [asks] (every unread member of a merge), said to the diary as [reply] is.
        internal suspend fun markRead(context: Context, chatId: String, asks: List<ReadState.Ask>, via: String): Boolean {
            val began = android.os.SystemClock.uptimeMillis()
            val (ok, cleared) = read(context, chatId, asks)
            val ms = android.os.SystemClock.uptimeMillis() - began
            scope.launch { PhoneDiary.write(ActionLines.read(ok, ms, via, cleared)) }
            if (ok) catchUpAfter(context.applicationContext)
            return ok
        }

        /**
         * Reads the conversation a reply or read from here changed, and what else changed, into the phone's copy at once,
         * beside the action rather than holding up its notification. The server tells the phone of it only later, so the app
         * opened meanwhile would show the conversation as it was. Read only: nothing is marked read or sent. Gone with the
         * process if Android ends it.
         */
        internal fun catchUpAfter(context: Context) {
            scope.launch {
                // Bounded as a push's job is: a server that stalls a read would otherwise hold the catch-up's lock and the phone's node until the process
                // died, and every later push's catch-up would wait on it and time out having done nothing.
                val outcome = runCatching { withTimeoutOrNull(NotificationReplies.JOB_MS) { PushCatchUp.refresh(context) } ?: "timeout" }
                    .getOrElse { "failed type=${it.javaClass.simpleName}" }
                PhoneDiary.write("catch-up after action outcome=$outcome")
            }
        }

        // Words certainly not sent go to their conversation's draft: spoken in a car or typed in the shade, saying them again would be the only way back. The words
        // the notification adds, or nothing when they could not be kept. Never for one that may have gone: words in a draft read as unsent, and could go twice.
        // Only for the server they were sent to, and in Messenger under the account the list last knew: a thread has one id under each account, and they aren't another's to find.
        internal fun keptWords(context: Context, joined: com.natvlabs.messagelink.live.SavedServer?, chatId: String, text: String): String =
            restoreWords(context, joined, chatId, text).orEmpty()

        // As keptWords, and null when the words could not be written, so a notification reply's record stays to try again; [actionId]'s words are added
        // once, as a record that could not be let go puts them back again at the next start.
        internal fun restoreWords(
            context: Context, joined: com.natvlabs.messagelink.live.SavedServer?, chatId: String, text: String, actionId: String? = null,
        ): String? = runCatching {
            synchronized(com.natvlabs.messagelink.live.Pushed.gate) {
                val saved = ServerStore(context).read() ?: return ""
                if (joined == null || saved.deviceId != joined.deviceId || !saved.pin.contentEquals(joined.pin)) return ""
                val cache = com.natvlabs.messagelink.live.InboxCache(context, saved)
                val scope = OfflineInbox.of(cache)?.messengerScope
                if (chatId.startsWith("messenger:") && scope == null) return ""
                cache.writeReplies(com.natvlabs.messagelink.live.KeptReply.adding(cache.readReplies(), com.natvlabs.messagelink.live.KeptReply(chatId, text, scope, actionId)))
                com.natvlabs.messagelink.live.Pushed.live?.takeBackReplies()
            }
            " Your words are in its draft."
        }.getOrNull()

        // Mark as read is the person's own ask, so it tells the service even where reading is private, as the PC's notification does. Once, within the
        // receiver's budget, and never asked again later: a late read could take in what arrived since.
        // [device]: the server the notification was posted for (null from a notification that names none); joined to another since, nothing is marked.
        // Whether the read was taken, and once it was, what clearing its mark as unread and reminder did (ReadClears.clear): in the time the read leaves,
        // never holding the read up, and never making a taken read look refused. [asks]: what [chatId]'s read tells, which the car works out for a merge.
        private suspend fun read(context: Context, chatId: String, asks: List<ReadState.Ask>, device: String? = null): Pair<Boolean, ReadClears.Outcome?> {
            val began = android.os.SystemClock.uptimeMillis()
            var cleared: ReadClears.Outcome? = null
            var taken = false
            val ok = runCatching {
                if (device != null && ServerStore(context).read()?.deviceId != device) throw IllegalStateException("joined elsewhere")
                withServer(context) { connection ->
                    ReadState.readAsked(com.natvlabs.messagelink.live.ConnectionReads(connection), asks)
                    taken = true
                    cleared = clearOnRead(context, connection, chatId, BUDGET_MS - CLOSE_MS - (android.os.SystemClock.uptimeMillis() - began))
                }
            }.isSuccess
            // Taken, whatever became of the clearing or of closing the connection after it.
            return (ok || taken) to (cleared ?: if (taken) ReadClears.Outcome(0, "timeout") else null)
        }

        // From the phone's kept head: its profile, and the conversations that say what a merge holds.
        private suspend fun clearOnRead(context: Context, connection: Connection, chatId: String, leftMs: Long): ReadClears.Outcome = try {
            val inbox = ServerStore(context).read()?.let { OfflineInbox.of(InboxCache(context, it)) }
            val profile = inbox?.profile
            if (profile == null) ReadClears.Outcome(0, "no_profile")
            else withTimeoutOrNull(leftMs.coerceAtLeast(0)) {
                ReadClears.clear({ method, params, mutating -> connection.call(method, params, mutating = mutating) }, profile,
                    inbox.byId, chatId, Instant.now())
            } ?: ReadClears.Outcome(0, "timeout")
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            ReadClears.Outcome(0, "failed type=${e.javaClass.simpleName}")
        }

        private suspend fun <T> withServer(context: Context, call: suspend (Connection) -> T): T = withTimeout(BUDGET_MS) {
            val saved = ServerStore(context).read() ?: throw IllegalStateException("not joined")
            withServer(context, saved, call = call)
        }
    }
}

/**
 * The diary's lines for Reply and Mark as read from a notification or the car, once each has finished: what became of it, how
 * long it took and from where, never the words, the conversation or the message.
 */
internal object ActionLines {
    const val NOTIFICATION = "notification"
    /** The Car App Library's own list (car/CarMessaging.kt). */
    const val CAR = "car"
    /**
     * A notification's action while Android Auto was running: most often the car's own notification Reply or Mark as read, though a passenger's tap on the
     * phone itself says the same.
     */
    const val CAR_NOTIFICATION = "car_notification"

    /** Where a notification's action came from, [inCar] being Notifications.inCar asked afterwards. */
    fun notificationVia(inCar: Boolean) = if (inCar) CAR_NOTIFICATION else NOTIFICATION

    /** [outcome]: sent, maybe (handed over with no answer), refused (the server or the service said no) or failed (said not sent: the server could not be reached). */
    fun reply(outcome: String, ms: Long, via: String) = "action reply outcome=$outcome ms=$ms via=$via"

    /** [cleared]: what clearing the mark as unread and reminder did once the read was taken (ReadClears.clear), the rows written and why it stopped short. */
    fun read(ok: Boolean, ms: Long, via: String, cleared: ReadClears.Outcome? = null) = "action read ok=${if (ok) "yes" else "no"} ms=$ms via=$via" +
        (cleared?.let { " cleared=${it.cleared}" + (it.stopped?.let { why -> " stopped=$why" } ?: "") } ?: "")
}
