package com.natvlabs.messagelink.push

import android.annotation.SuppressLint
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import com.natvlabs.messagelink.MainActivity
import com.natvlabs.messagelink.R
import com.natvlabs.messagelink.live.ServerStore
import com.natvlabs.messagelink.protocol.PushMessage
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.Serializable

/**
 * The test push the server's page sends: a notification of its own, then `push.testShown` with the push's id over a short connection of
 * its own, so the page says "Arrived on <phone> in 2 s". Answered only once it was shown: a phone whose notifications are off lets the page's 30 s run out,
 * which is what the page then tells the server's owner to look at. Diary lines are fixed words only.
 */
object TestPush {
    const val KIND = "test"
    /** Protocol 27: the server answers it as not supported to an older connection. */
    const val METHOD = "push.testShown"
    const val TITLE = "Test from your Message Link Server"
    private const val TEXT = "Notifications from your Message Link Server work on this phone."
    private const val TAG = "server-test"
    private const val MAX_ID = 64
    // A receiver of a push has about ten seconds; Tailscale wakes in one or two.
    private const val BUDGET_MS = 9_000L

    @Serializable data class Shown(val id: String)

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    /** What the server asks back for [push]: its id, for a test push that carries one; null for any other push. */
    fun shownOf(push: PushMessage): Shown? =
        push.messageId?.takeIf { push.kind == KIND && it.isNotBlank() && it.length <= MAX_ID }?.let(::Shown)

    /** Shows [push] when it is the server's test, and answers the server once it is shown. */
    fun handle(context: Context, push: PushMessage) {
        val shown = shownOf(push) ?: return
        val visible = show(context)
        PhoneDiary.write("push test shown=$visible")
        if (!visible) return
        scope.launch {
            val outcome = runCatching {
                withTimeout(BUDGET_MS) {
                    val saved = ServerStore(context).read() ?: error("not joined")
                    withServer(context, saved) { it.call(METHOD, paramsOf(shown)) }
                }
            }.fold({ "answered" }, { "failed type=${it.javaClass.simpleName}" })
            PhoneDiary.write("push test answer outcome=$outcome")
        }
    }

    @SuppressLint("MissingPermission") // Notifications.allowed checks it, with the version Android asks it from.
    private fun show(context: Context): Boolean {
        if (!Notifications.allowed(context)) return false
        Notifications.ensureChannel(context)
        val open = PendingIntent.getActivity(context, TAG.hashCode(),
            Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP), PendingIntent.FLAG_IMMUTABLE)
        val notification = NotificationCompat.Builder(context, Notifications.CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(TITLE)
            .setContentText(TEXT)
            .setCategory(NotificationCompat.CATEGORY_STATUS)
            .setContentIntent(open)
            .setAutoCancel(true)
            .build()
        NotificationManagerCompat.from(context).notify(TAG, 1, notification)
        return true
    }
}

/** The server's `push` account signal (protocol 27): its pushes were turned on, or its Firebase files replaced. */
object PushSignal {
    const val NAME = "push"

    /** Whether an `account` event's [payload] is that signal; any other signal, or one that cannot be read, is not. */
    fun changed(payload: kotlinx.serialization.json.JsonElement?): Boolean = runCatching {
        (payload as? kotlinx.serialization.json.JsonObject)?.get("name")?.let { (it as? kotlinx.serialization.json.JsonPrimitive)?.takeIf { p -> p.isString }?.content } == NAME
    }.getOrDefault(false)
}