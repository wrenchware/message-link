package com.natvlabs.messagelink.push

import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import com.natvlabs.messagelink.MainActivity
import com.natvlabs.messagelink.R
import com.natvlabs.messagelink.live.ServerStore
import com.natvlabs.messagelink.model.Service
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.withTimeoutOrNull
import java.util.concurrent.TimeUnit

/**
 * Notices the server gone quiet. The phone's notifications come from the server, so a server that is down (a power cut at
 * its house) leaves the phone saying nothing. A server of protocol 36 sends a heartbeat push every hour; each heartbeat, any
 * other push and any connection the phone opens moves a deadline three hours on. Past it the phone tries to reach the server
 * once, and only when that fails too (for any reason, its tailnet not coming up included) says so, in its own "Server
 * status" category. The next sign of the server replaces that with one saying it is back. Both open a page with a shortcut
 * to each installed service app's own notification settings, to turn them on for the outage and off after it. One job waits
 * for the deadline; it names nothing.
 */
object ServerWatch {
    /** The phone's deadline after the last it heard of its server: three hours, three of its hourly heartbeats. */
    const val DEADLINE_MS = 3 * 3_600_000L

    /**
     * [armed]: the server sends heartbeats to this phone (it registered for them with a server of 36 that sends pushes). [heardAt]: the newest sign of the
     * server, by the phone's clock (a push by when Firebase took it). [quiet]: the phone said the server can't be reached at [quietAt], and has not heard of it
     * since.
     */
    data class State(val armed: Boolean = false, val heardAt: Long = 0, val quiet: Boolean = false, val quietAt: Long = 0)

    sealed interface Next {
        data object Idle : Next
        data class Wait(val at: Long) : Next
        data object Check : Next
    }

    enum class Notice { Quiet, Back }

    /** What the watch does now: nothing (not armed, switched off, or already said and waiting for the server), wait for the deadline, or check. */
    internal fun next(state: State, now: Long, enabled: Boolean): Next = when {
        !state.armed || !enabled || state.quiet -> Next.Idle
        now < state.heardAt + DEADLINE_MS -> Next.Wait(state.heardAt + DEADLINE_MS)
        else -> Next.Check
    }

    /**
     * The server was heard of at [at]; a notice that it went quiet is replaced by one that it is back. A late push never moves the deadline back, and one the
     * server sent before the phone found it unreachable (Firebase held it) says nothing of now, so the notice stays.
     */
    internal fun heard(state: State, at: Long): Pair<State, Notice?> = when {
        state.quiet && at < state.quietAt -> state.copy(heardAt = maxOf(state.heardAt, at)) to null
        else -> state.copy(heardAt = maxOf(state.heardAt, at), quiet = false, quietAt = 0) to (if (state.quiet) Notice.Back else null)
    }

    /** The deadline's one check. Failed, it is said once, unless the server was heard of while it ran. */
    internal fun checked(state: State, reached: Boolean, now: Long): Pair<State, Notice?> = when {
        reached -> heard(state, now)
        state.quiet || !state.armed || now < state.heardAt + DEADLINE_MS -> state to null
        else -> state.copy(quiet = true, quietAt = now) to Notice.Quiet
    }

    /** The Settings switch turned [on] or off: off takes the notice down, so turned on again during the same outage the phone checks afresh. */
    internal fun switched(state: State, on: Boolean): State = if (on) state else state.copy(quiet = false, quietAt = 0)

    /** Whether the server sends heartbeats, as each connection's registration finds. Returns the state, and whether a notice up must go. */
    internal fun armed(state: State, on: Boolean, now: Long): Pair<State, Boolean> = when {
        on && state.armed -> state to false
        on -> State(armed = true, heardAt = maxOf(state.heardAt, now)) to false
        else -> State(heardAt = state.heardAt) to state.quiet
    }

    // ---- On the phone ----

    private const val FILE = "server-watch"
    private const val WORK = "server-watch"
    private const val ARMED = "armed"
    private const val HEARD = "heard_at"
    private const val QUIET = "quiet"
    private const val QUIET_AT = "quiet_at"
    private const val ENABLED = "enabled"
    private const val CHANNEL = "server-status"
    private const val TAG = "server-status"
    /** How long the deadline's check waits for the server, its tailnet coming up included. */
    private const val CHECK_MS = 60_000L
    /** Opens the page of the services' notification settings (MainActivity), with the app's own token like every notification's open. */
    const val ACTION_SERVICES = "com.natvlabs.messagelink.SERVICE_NOTIFICATIONS"

    /** Each service app and its package, in the services' order; Hermes has no app. */
    val apps: List<Pair<Service, String>> = listOf(
        Service.GoogleMessages to "com.google.android.apps.messaging",
        Service.Messenger to "com.facebook.orca",
        Service.GoogleVoice to "com.google.android.apps.googlevoice",
        Service.Instagram to "com.instagram.android",
    )

    // Every change of the state, its job and its notice, so a push and the job never write over each other's.
    private val lock = Any()

    private fun prefs(context: Context) = context.getSharedPreferences(FILE, Context.MODE_PRIVATE)

    private fun read(context: Context) = prefs(context).let { State(it.getBoolean(ARMED, false), it.getLong(HEARD, 0), it.getBoolean(QUIET, false), it.getLong(QUIET_AT, 0)) }

    private fun write(context: Context, state: State) {
        prefs(context).edit().putBoolean(ARMED, state.armed).putLong(HEARD, state.heardAt).putBoolean(QUIET, state.quiet).putLong(QUIET_AT, state.quietAt).commit()
    }

    /** Whether the joined server sends this phone heartbeats, so Settings offers the switch even while the server is away. */
    fun watching(context: Context): Boolean = read(context).armed

    /** The Settings switch, on until turned off. */
    fun enabled(context: Context): Boolean = prefs(context).getBoolean(ENABLED, true)

    fun setEnabled(context: Context, on: Boolean) = synchronized(lock) {
        prefs(context).edit().putBoolean(ENABLED, on).commit()
        val state = switched(read(context), on)
        write(context, state)
        if (!on) clear(context)
        schedule(context, state)
    }

    /** A sign of the server: a push it sent at [at], or a connection opened now. */
    fun heard(context: Context, at: Long = System.currentTimeMillis()) = synchronized(lock) {
        val (state, notice) = heard(read(context), at)
        write(context, state)
        notice?.let { show(context, it) }
        schedule(context, state)
    }

    /** Whether the joined server sends this phone heartbeats, from each connection's registration (LiveInbox.registerPush). */
    fun serverSends(context: Context, heartbeats: Boolean) = synchronized(lock) {
        val was = read(context)
        val (state, clearNotice) = armed(was, heartbeats, System.currentTimeMillis())
        if (state == was) return@synchronized
        write(context, state)
        if (clearNotice) clear(context)
        schedule(context, state)
        PhoneDiary.write("server watch armed=$heartbeats")
    }

    /** The server forgotten: nothing watched, nothing shown. */
    fun forget(context: Context) = synchronized(lock) {
        prefs(context).edit().remove(ARMED).remove(HEARD).remove(QUIET).remove(QUIET_AT).commit()
        clear(context)
        WorkManager.getInstance(context).cancelUniqueWork(WORK)
    }

    private fun schedule(context: Context, state: State) {
        val now = System.currentTimeMillis()
        val wait = when (val next = next(state, now, enabled(context))) {
            Next.Idle -> { WorkManager.getInstance(context).cancelUniqueWork(WORK); return }
            is Next.Wait -> next.at - now
            Next.Check -> 0L
        }
        // With a network only: a phone with none hears from no service either, so the notice would help nobody.
        val request = OneTimeWorkRequestBuilder<ServerWatchWorker>().setInitialDelay(wait, TimeUnit.MILLISECONDS)
            .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build()).build()
        WorkManager.getInstance(context).enqueueUniqueWork(WORK, ExistingWorkPolicy.REPLACE, request)
    }

    /** The job: a deadline moved since it was set waits again; one that passed is checked once against the server. */
    internal suspend fun run(context: Context) {
        val step = synchronized(lock) { read(context).let { next(it, System.currentTimeMillis(), enabled(context)).also { step -> if (step is Next.Wait) schedule(context, it) } } }
        if (step != Next.Check) return
        // A live connection already in front counts. Otherwise one short connection, through the phone's tailnet for a server on one (openServer); a saved server
        // that will not open (its keystore) is a server this phone cannot reach, and a forgotten one has nothing armed.
        val live = com.natvlabs.messagelink.AppFront.inFront && com.natvlabs.messagelink.live.Pushed.live?.connected == true
        val saved = if (live) null else ServerStore(context).read()
        val reached = live || saved != null && try {
            withTimeoutOrNull(CHECK_MS) { withServer(context, saved) { }; true } == true
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            PhoneDiary.write("server watch check failed type=${e.javaClass.simpleName}")
            false
        }
        synchronized(lock) {
            // Switched off while it ran: the switch cleared the quiet mark, and this must not set it again.
            if (!enabled(context)) return
            val (state, notice) = checked(read(context), reached, System.currentTimeMillis())
            write(context, state)
            notice?.let { show(context, it) }
            schedule(context, state)
        }
        PhoneDiary.write("server watch checked reached=$reached")
    }

    @SuppressLint("MissingPermission") // Checked below, with the version Android asks it from.
    private fun show(context: Context, notice: Notice) {
        if (!enabled(context)) return
        PhoneDiary.write("server watch notice=${notice.name.lowercase()}")
        // The app's notifications and permission, not Notifications.allowed: that also asks the messages category, and this category has its own switch.
        if (!NotificationManagerCompat.from(context).areNotificationsEnabled()) return
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.TIRAMISU &&
            context.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) != android.content.pm.PackageManager.PERMISSION_GRANTED) return
        val manager = context.getSystemService(NotificationManager::class.java)
        if (manager.getNotificationChannel(CHANNEL) == null)
            manager.createNotificationChannel(NotificationChannel(CHANNEL, "Server status", NotificationManager.IMPORTANCE_DEFAULT)
                .apply { description = "When Message Link can't reach your server, and when it can again" })
        val open = PendingIntent.getActivity(context, TAG.hashCode(),
            Intent(context, MainActivity::class.java).setAction(ACTION_SERVICES).putExtra(Notifications.EXTRA_TOKEN, Notifications.openToken(context))
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val (title, words) = when (notice) {
            Notice.Quiet -> "Message Link can't reach your server" to "New messages may not notify you. Tap to turn on each service's own notifications."
            Notice.Back -> "Message Link can reach your server again" to "Tap to turn off each service's own notifications."
        }
        val notification = NotificationCompat.Builder(context, CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(title)
            .setContentText(words)
            .setStyle(NotificationCompat.BigTextStyle().bigText(words))
            .setCategory(NotificationCompat.CATEGORY_STATUS)
            .setContentIntent(open)
            .setAutoCancel(true)
            .build()
        NotificationManagerCompat.from(context).notify(TAG, 1, notification)
    }

    private fun clear(context: Context) = NotificationManagerCompat.from(context).cancel(TAG, 1)

    /** The service apps installed on this phone, in the services' order. */
    fun installed(context: Context): List<Pair<Service, String>> = apps.filter { (_, app) ->
        runCatching { context.packageManager.getApplicationInfo(app, 0) }.isSuccess
    }

    /** Android's notification settings of [app]: the one way to turn on another app's notifications, which no app may switch itself. */
    fun openSettings(context: Context, app: String) {
        runCatching {
            context.startActivity(Intent(android.provider.Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(android.provider.Settings.EXTRA_APP_PACKAGE, app)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        }
    }
}

class ServerWatchWorker(context: Context, parameters: WorkerParameters) : CoroutineWorker(context, parameters) {
    override suspend fun doWork(): Result {
        try {
            ServerWatch.run(applicationContext)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            PhoneDiary.write("server watch failed type=${e.javaClass.simpleName}")
        }
        return Result.success()
    }
}
