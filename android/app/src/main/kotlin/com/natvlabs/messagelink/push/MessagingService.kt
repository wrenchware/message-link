package com.natvlabs.messagelink.push

import com.google.firebase.messaging.FirebaseMessagingService
import com.google.firebase.messaging.RemoteMessage

/**
 * Firebase's delivery of a push: opened with this phone's key, shown, and kept where opening the app reads first; an urgent one whose words are not the
 * whole message is kept too. Every push schedules a background catch-up (PushCatchUp). A new token is registered at once on a live connection, and every
 * connection registers again.
 */
class MessagingService : FirebaseMessagingService() {
    override fun onCreate() {
        // Application's worker need not have finished when a push starts this service. Firebase must exist before the
        // superclass handles an intent; restore shares the setup lock with that worker and token registration.
        PhonePushes.restore(applicationContext)
        super.onCreate()
    }

    override fun onMessageReceived(message: RemoteMessage) {
        val sealedPush = message.data["p"] ?: return
        // How long Firebase and Android held it: normal-priority syncs often never wake the phone.
        PhoneDiary.write("push arrived sent_priority=${message.originalPriority} delivered=${message.priority} " +
            "late_ms=${if (message.sentTime > 0) System.currentTimeMillis() - message.sentTime else -1}")
        // As delivered, not as sent: Firebase lowers an app's pushes past its quota, and only a high-priority one lets the app use the network.
        Pushes.handle(applicationContext, sealedPush, urgent = message.priority == RemoteMessage.PRIORITY_HIGH,
            // Never later than now by the phone's clock: one behind Firebase's would put the deadline hours out.
            sentAt = System.currentTimeMillis().let { now -> message.sentTime.takeIf { it > 0 }?.coerceAtMost(now) ?: now })
    }

    // Deprecated in Firebase Messaging 25.1 with getToken and deleteToken (PhonePushes), for its registration by installation id; kept until that is
    // tried on the phone, since pushes are how the phone hears of anything while closed.
    @Suppress("OVERRIDE_DEPRECATION")
    override fun onNewToken(token: String) {
        // Nothing to keep: a live connection registers it now (PhonePushes.tokenChanges), and every connection asks Firebase for the token anyway.
        PhonePushes.tokenChanges.tryEmit(Unit)
    }
}

/** Shows and keeps a push on Firebase's thread, then schedules its network catch-up without holding the delivery callback open. */
object Pushes {
    /** [sentAt]: when Firebase took it from the server, by which the server's deadline moves (ServerWatch): a heartbeat held through Doze counts from then. */
    fun handle(context: android.content.Context, sealedPush: String, urgent: Boolean, sentAt: Long = System.currentTimeMillis()) {
        val push = PhonePushes.open(context, sealedPush) ?: return PhoneDiary.write("push unopened")
        PhoneDiary.write("push kind=${push.kind} quiet=${push.quiet == true}")
        // Every push the phone can open is a sign of its server, a "heartbeat" (protocol 36) only that.
        runCatching { ServerWatch.heard(context, sentAt) }.onFailure { PhoneDiary.write("server watch heard failed type=${it.javaClass.simpleName}") }
        when (push.kind) {
            "message" -> {
                if (Notifications.posted(context, push) == ConversationNotifications.Posted.OnScreen) PhoneDiary.write("push not shown reason=on_screen")
                keep(context, push)
            }
            "read" -> {
                Notifications.read(context, push.chatId)
                keep(context, push)
            }
            "scheduled" -> Notifications.scheduledHeld(context, push.chatId, push.quiet == true)
            // The server page's test: shown, then answered; nothing to keep or catch up.
            TestPush.KIND -> TestPush.handle(context, push)
        }
        // "sync" carries no alert or unread increment: an outgoing message on another device only wakes the read-only catch-up.
        // "contacts" (protocol 29): a PC's Add to contacts waits on the server for this phone (contacts/PhoneContacts.kt), answered in the same job.
        if (push.kind == "message" || push.kind == "read" || push.kind == "sync" || push.kind == "contacts") PushCatchUp.schedule(context, sealedPush, urgent, message = push.kind == "message")
        // Urgent, so shown (ContactsNotice), after its job is scheduled: an older job, no longer the latest, then leaves it up for this one to clear.
        if (push.kind == "contacts") ContactsNotice.show(context)
    }

    // Into the screens' live inbox when the process has one, which would otherwise write its own list over the files; into the files when it has not.
    // Fixed-format lines only: never the words, names or ids.
    private fun keep(context: android.content.Context, push: com.natvlabs.messagelink.protocol.PushMessage) {
        synchronized(com.natvlabs.messagelink.live.Pushed.gate) {
            com.natvlabs.messagelink.live.Pushed.live?.let { it.pushed(push); return }
            val began = android.os.SystemClock.uptimeMillis()
            runCatching {
                val saved = com.natvlabs.messagelink.live.ServerStore(context).read() ?: return
                val (row, conversation) = com.natvlabs.messagelink.live.InboxCache(context, saved).keepPushed(push.chatId) { chat ->
                    chat ?: return@keepPushed null to null
                    when (push.kind) {
                        "message" -> {
                            val message = com.natvlabs.messagelink.live.Pushed.messageOf(push, chat) ?: return@keepPushed null to null
                            com.natvlabs.messagelink.live.Pushed.rowWith(chat, message) to message.takeIf { push.whole }
                        }
                        else -> com.natvlabs.messagelink.live.Pushed.rowRead(chat) to null
                    }
                }
                // In the diary too, with its time and the heap: a push kept in 5 s, or one failing for memory, delays a message.
                ("push kept kind=${push.kind} whole=${push.whole} live=false row=$row conversation=$conversation " +
                    "ms=${android.os.SystemClock.uptimeMillis() - began} heap_mb=${com.natvlabs.messagelink.live.heapMb()}")
                    .let { android.util.Log.i("MessageLink", it); PhoneDiary.write(it) }
            }.onFailure {
                "push keep failed type=${it.javaClass.simpleName} ms=${android.os.SystemClock.uptimeMillis() - began}".let { line -> android.util.Log.w("MessageLink", line); PhoneDiary.write(line) }
            }
        }
    }
}
