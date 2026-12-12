package com.natvlabs.messagelink.push

import android.content.Context
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import com.natvlabs.messagelink.live.InboxCache
import com.natvlabs.messagelink.live.KeptReminder
import com.natvlabs.messagelink.live.ServerStore
import java.time.Duration
import java.time.Instant
import java.util.concurrent.TimeUnit

/**
 * Remind me later on this phone. The server only keeps a snoozed conversation quiet, and each device raises its own
 * reminder at the time; without this the conversation would go quiet and nothing would ever come. Set here or on another
 * device, whatever the phone last knew is kept, sealed with its list, and one job waits for the soonest. The job names
 * nothing: WorkManager's own store is not sealed. Android may run it a little late while the phone sleeps, as it does any
 * job. A reminder set on another device while this phone had no reason to connect waits until it next does.
 */
object Reminders {
    private const val WORK = "conversation-reminders"
    // The list's sync and the job each open their own InboxCache, whose own lock is theirs alone: unguarded, one could write back a list the other had just
    // changed, firing a reminder twice or bringing back one called off.
    private val lock = Any()

    /** The conversations snoozed now, as the list shows them. Called as it changes: a reminder gone is gone, one moved is moved, and each comes once. */
    fun sync(context: Context, cache: InboxCache, wanted: List<KeptReminder>) {
        synchronized(lock) {
            val held = cache.readReminders()
            val next = merged(held, wanted, Instant.now())
            if (held.toSet() == next.toSet()) return
            cache.writeReminders(next)
            // Under the lock too, so the job waits for the list last written rather than one the other just replaced.
            schedule(context, next)
        }
    }

    /**
     * What to keep, given the list's word on what is snoozed. One the list has stopped naming was either called off, or
     * simply reached its time, as the list names only those still to come: the second must still fire, or a reminder
     * coming due with the app open would be taken for one called off and never come.
     */
    internal fun merged(held: List<KeptReminder>, wanted: List<KeptReminder>, now: Instant): List<KeptReminder> =
        wanted + held.filter { kept -> !kept.at.isAfter(now) && wanted.none { it.chatId == kept.chatId } }

    fun forget(context: Context) {
        WorkManager.getInstance(context).cancelUniqueWork(WORK)
    }

    internal fun due(kept: List<KeptReminder>, now: Instant) = kept.partition { !it.at.isAfter(now) }

    private fun schedule(context: Context, kept: List<KeptReminder>) {
        val soonest = kept.minOfOrNull { it.at }
        if (soonest == null) { forget(context); return }
        val wait = Duration.between(Instant.now(), soonest).toMillis().coerceAtLeast(0)
        val request = OneTimeWorkRequestBuilder<ReminderWorker>().setInitialDelay(wait, TimeUnit.MILLISECONDS).build()
        WorkManager.getInstance(context).enqueueUniqueWork(WORK, ExistingWorkPolicy.REPLACE, request)
    }

    internal fun run(context: Context) {
        val saved = ServerStore(context).read() ?: return
        val cache = InboxCache(context, saved)
        val (due, later) = synchronized(lock) {
            val (due, later) = due(cache.readReminders(), Instant.now())
            if (due.isEmpty() && later.isEmpty()) return
            cache.writeReminders(later)
            // Raised before the job is replaced, as that cancels this one.
            due.forEach { Notifications.remind(context, it.chatId, it.title) }
            schedule(context, later)
            due to later
        }
        PhoneDiary.write("reminders fired=${due.size} waiting=${later.size}")
    }
}

class ReminderWorker(context: Context, parameters: WorkerParameters) : CoroutineWorker(context, parameters) {
    override suspend fun doWork(): Result {
        runCatching { Reminders.run(applicationContext) }.onFailure { PhoneDiary.write("reminders failed type=${it.javaClass.simpleName}") }
        return Result.success()
    }
}
