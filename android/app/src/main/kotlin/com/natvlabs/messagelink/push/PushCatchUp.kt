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
import com.natvlabs.messagelink.live.Pushed
import com.natvlabs.messagelink.live.PushTarget
import com.natvlabs.messagelink.live.Remembered
import com.natvlabs.messagelink.live.ServerStore
import com.natvlabs.messagelink.live.serviceOf
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.HistorySyncParams
import com.natvlabs.messagelink.protocol.HistorySyncResult
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** Firebase delivery starts one bounded catch-up, even for a whole text or a read withdrawal. No standing socket or foreground service. */
object PushCatchUp {
    private const val WORK = "push-catch-up"
    private const val PAYLOAD = "p"
    private const val SEQUENCE = "sequence"
    private const val URGENT = "urgent"
    private const val LINGER = "linger"
    private const val OWED = "owed"
    internal const val SCHEDULED = "scheduled"
    // Inside the 3 minutes Android 12+ gives an expedited job, with room for the catch-up itself (PushCatchUpWorker's timeout).
    internal const val LINGER_MS = 120_000L
    private val running = Mutex()

    // The queue over this app's private preferences, which hold only sealed pushes. Used only inside synchronized(this).
    private fun queue(context: Context): CatchUpQueue {
        val preferences = context.getSharedPreferences(WORK, Context.MODE_PRIVATE)
        val state = object : CatchUpQueue.State {
            override var sequence: Long
                get() = preferences.getLong(SEQUENCE, 0)
                set(value) { preferences.edit().putLong(SEQUENCE, value).commit() }
            override var urgent: Boolean
                get() = preferences.getBoolean(URGENT, false)
                set(value) { preferences.edit().putBoolean(URGENT, value).commit() }
            override var linger: Boolean
                get() = preferences.getBoolean(LINGER, false)
                set(value) { preferences.edit().putBoolean(LINGER, value).commit() }
            // Base64, so a line break never falls inside one.
            override var owed: List<String>
                get() = preferences.getString(OWED, null)?.split('\n')?.filter { it.isNotEmpty() }.orEmpty()
                set(value) { preferences.edit().putString(OWED, value.joinToString("\n")).commit() }
        }
        return CatchUpQueue(state, enqueue = { job ->
            val request = OneTimeWorkRequestBuilder<PushCatchUpWorker>()
                .setInputData(workDataOf(PAYLOAD to job.sealedPush, SEQUENCE to job.sequence, SCHEDULED to System.currentTimeMillis(), URGENT to job.urgent))
                .apply { if (job.expedite) setExpedited(OutOfQuotaPolicy.RUN_AS_NON_EXPEDITED_WORK_REQUEST) }
                .build()
            WorkManager.getInstance(context).enqueueUniqueWork(WORK, ExistingWorkPolicy.REPLACE, request)
        }, chatOf = { sealed -> PhonePushes.open(context, sealed)?.chatId?.takeIf(::readsAhead) })
    }

    /** [message]: an incoming message's push, whose read-ahead and linger the job owes until the newest job finishes (CatchUpQueue). */
    fun schedule(context: Context, sealedPush: String, urgent: Boolean, message: Boolean) {
        // WorkManager's input is the already encrypted Firebase payload, never a name, chat id or message. Replace so an urgent arrival cannot wait
        // behind a normal-priority read withdrawal that Android deferred. The replacement resumes from the same cursor and keeps completed reads.
        // A PC read commonly follows the arrival immediately. It must not replace the expedited message job with a deferred ordinary one, nor drop
        // what the message's job owed.
        synchronized(this) {
            val job = queue(context).schedule(sealedPush, urgent, message)
            PhoneDiary.write("catch-up scheduled seq=${job.sequence} expedited=${job.expedite}")
        }
    }

    private fun latest(context: Context, sequence: Long) = synchronized(this) { queue(context).latest(sequence) }

    internal fun finished(context: Context, input: androidx.work.Data) = synchronized(this) {
        // A job replaced by a newer push (REPLACE stops it) leaves that push's contacts notice, read-ahead and linger: its own job takes them.
        if (queue(context).finished(input.getLong(SEQUENCE, 0))) ContactsNotice.done(context)
    }

    internal suspend fun run(context: Context, input: androidx.work.Data): String {
        PhonePushes.open(context, input.getString(PAYLOAD) ?: return "no_push") ?: return "no_push"
        // Every message pushed since the last job finished, not only this push's: a read or sync hint right after one keeps its read-ahead and linger.
        // An incoming message delivered urgently: Android lets this job run now, so it stays a while for what follows (often
        // the person's own reply from the PC, whose normal-priority sync Android would hold). Never for a sync or read alone,
        // which would make every hint a two-minute connection.
        val owed = synchronized(this) { queue(context).owed() }
        return refresh(context, owed.ahead, if (owed.linger) LINGER_MS else 0L, input.getLong(SEQUENCE, 0))
    }

    /**
     * Reads what changed since the copy kept on the phone into that copy (or the screens' inbox when it is alive), and
     * [ahead]'s conversations once the feed first answers: a push's job, and a reply or read made from a notification or
     * the car (NotificationActions), which the server would otherwise tell the phone about only later. Opened before that,
     * the app would show the conversation as it was, the incoming line bold and no reply, until the catch-up came.
     */
    internal suspend fun refresh(context: Context, ahead: List<String> = emptyList(), linger: Long = 0L, sequence: Long? = null): String = running.withLock {
        // The screens already own a live feed. A background grace connection does not exempt a push: Android may have frozen its socket.
        if (com.natvlabs.messagelink.AppFront.inFront && Pushed.live?.connected == true) return@withLock "foreground"
        val saved = ServerStore(context).read() ?: return@withLock "not_joined"
        val cache = InboxCache(context, saved)
        // The head, not the whole copy (InboxCache.readForCatchUp).
        val kept = cache.readForCatchUp()
        val pictures = com.natvlabs.messagelink.live.PictureFiles(context)
        // One copy for the whole read, the screens' or the kept one; a queued job of a forgotten server never writes into the next server's.
        val target = PushTarget.choose(cache) { ServerStore(context).read()?.deviceId == saved.deviceId }
        if (linger > 0) PhoneDiary.write("catch-up lingering ms=$linger")
        // The phone's node is held for the read (withServer): the screens' grace cannot cut it from under this job, and it stops when this ends unless
        // the screens or another action still need it.
        run {
            var count = 0
            // The messages' conversations are read once, after the feed's first answer, while this connection is open.
            var aheadDone = ahead.isEmpty()
            withServer(context, saved, kept = { kept }) { connection ->
                // Each step in the diary, so a job that stalls says where.
                PhoneDiary.write("catch-up connected live=${target.toLive}")
                // A PC's Add to contacts first (protocol 29): a search is waited on at the PC, and the feed can take a while. Only once the switch was turned on.
                if (com.natvlabs.messagelink.contacts.PhoneContactsSetting.read(context) != null) {
                    val contacts = runCatching { com.natvlabs.messagelink.contacts.PhoneContactsSetting.serve(context) { method, params -> connection.call(method, params) } }
                        .getOrElse { if (it is CancellationException) throw it else "failed type=${it.javaClass.simpleName}" }
                    PhoneDiary.write("contacts outcome=$contacts via=push")
                }
                // Only the latest push's job: an older one, past its contacts as a newer push arrives, would take that push's notice down early.
                if (sequence != null && latest(context, sequence)) ContactsNotice.done(context)
                // From where the screens' list stands when they hold it, the kept list's otherwise: one feed brings the rows and the messages together.
                val since = target.feedSince(kept?.listRevision)
                count = PushRefresh.read(connection, kept, since, step = PhoneDiary::write,
                    take = { result, from, done ->
                        // Not taken: the screens opened or closed during this read, and their connection reads the feed itself.
                        if (!target.take(result, from, done)) PhoneDiary.write("catch-up feed not taken reason=owner")
                        // Read at a PC meanwhile, often while this lingers after the message's push: its notification goes now, not when Android lets the
                        // server's normal-priority "read" push through.
                        runCatching { Notifications.rowsSeen(context, result.rows) }
                            .onSuccess { if (it > 0) PhoneDiary.write("catch-up cleared read=$it") }
                            .onFailure { PhoneDiary.write("catch-up clear failed type=${it.javaClass.simpleName}") }
                        // The photos it brought, while this connection is open: opened later, the conversation draws them at once (PushPictures).
                        val photos = PushPictures.wanted(result)
                        if (photos.isNotEmpty()) {
                            val began = System.nanoTime()
                            val kept = PushPictures.keep(connection, pictures, photos)
                            PhoneDiary.write("catch-up pictures wanted=${photos.size} kept=$kept ms=${(System.nanoTime() - began) / 1_000_000}")
                        }
                        if (!aheadDone) {
                            aheadDone = true
                            ahead.forEach { readAhead(target, connection, it) }
                        }
                    },
                    advance = { feed, replica ->
                        // Only the inbox cache this read began from, into the head alone, as the rows this read changed went (InboxCache.keepFed).
                        val outcome = target.advance(kept) { it.copy(shared = replica.serverSnapshot(), position = replica.held, revs = replica.revsSnapshot(), feed = feed) }
                        if (outcome == "advanced") PhoneDiary.write("catch-up advanced from=${kept?.feed?.seq} to=${feed.seq}")
                        else PhoneDiary.write("catch-up advanced=no reason=$outcome")
                    },
                    lingerMs = linger,
                    // The screens' own feed takes over once the app is opened.
                    stillWanted = { !(com.natvlabs.messagelink.AppFront.inFront && Pushed.live?.connected == true) },
                    from = kept?.feed)
            }
            "refreshed chats=$count"
        }
    }

    /**
     * What opening [chatId] would read, read now on the push's connection: its newest messages, or what changed since the
     * copy kept, into the screens' copy when they are alive and the phone's inbox cache otherwise. Opened from the
     * notification it then draws whole at once, also one never opened on this phone, rather than only the notification's
     * line until the connection and its page come (4.6 s on a group). Never Instagram's: a conversation the server has not
     * read yet is read from the service, and Instagram's reads are budgeted (InstagramReadBudget).
     */
    // Not Instagram's: its reads are budgeted (InstagramReadBudget). Kept out of what a job owes, so it takes none of its slots.
    private fun readsAhead(chatId: String) = serviceOf(chatId).let { it != null && it != Service.Instagram }

    private suspend fun readAhead(target: PushTarget, connection: Connection, chatId: String) {
        if (!readsAhead(chatId)) return
        val began = System.nanoTime()
        val since = target.aheadSince(chatId)
        val result = try {
            connection.call(Methods.HistorySync, paramsOf(HistorySyncParams(chatId, since)), HistorySyncResult.serializer())
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            return PhoneDiary.write("catch-up ahead failed type=${e.javaClass.simpleName}")
        }
        // Into the copy it was read from, or nowhere (a forgotten server, or the screens opened or closed meanwhile: taken=owner).
        val taken = target.readAhead(chatId, since, result) ?: "owner"
        PhoneDiary.write("catch-up ahead taken=$taken into=${target.into} from=${if (since == null) "newest" else "kept"} " +
            "changed=${result.messages.size} reset=${result.reset} ms=${(System.nanoTime() - began) / 1_000_000}")
    }
}

/** Android 12+ runs expedited work through JobScheduler without a persistent notification. Normal-priority pushes enqueue ordinary work. */
class PushCatchUpWorker(context: Context, parameters: WorkerParameters) : CoroutineWorker(context, parameters) {
    override suspend fun doWork(): Result {
        val clock = System.nanoTime()
        // How long Android held the job after the push (an ordinary one can wait for the phone to leave Doze).
        PhoneDiary.write("catch-up began seq=${inputData.getLong("sequence", 0)} waited_ms=${System.currentTimeMillis() - inputData.getLong(PushCatchUp.SCHEDULED, 0)}")
        return try {
            // A full provider list can take 43 seconds on a server. It cannot fit inside Firebase's callback; the job owns this
            // budget, and a lingering one its two minutes more, under the expedited job's three.
            val outcome = withTimeoutOrNull(165_000) { PushCatchUp.run(applicationContext, inputData) } ?: "timeout"
            "push catch-up outcome=$outcome ms=${(System.nanoTime() - clock) / 1_000_000}".let { android.util.Log.i("MessageLink", it); PhoneDiary.write(it) }
            if (outcome == "timeout") Result.failure() else Result.success()
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            "push catch-up outcome=failed type=${e.javaClass.simpleName}".let { android.util.Log.w("MessageLink", it); PhoneDiary.write(it) }
            // No polling loop: the next push or foreground connection resumes from the unchanged cursor.
            Result.failure()
        } finally {
            PushCatchUp.finished(applicationContext, inputData)
        }
    }
}
