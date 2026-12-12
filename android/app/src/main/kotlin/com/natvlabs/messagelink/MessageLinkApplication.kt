package com.natvlabs.messagelink

import android.app.Application
import com.natvlabs.messagelink.push.Notifications
import com.natvlabs.messagelink.push.PhoneDiary
import com.natvlabs.messagelink.push.PhonePushes

/** Creates the notification channel and restores Firebase away from the activity's startup path. */
class MessageLinkApplication : Application() {
    override fun onCreate() {
        super.onCreate()
        describeDevice()
        PhoneDiary.start(this)
        PhoneDiary.write("process started")
        com.natvlabs.messagelink.protocol.Opening.processStarted(android.os.SystemClock.uptimeMillis() - android.os.Process.getStartUptimeMillis())
        val firebaseAt = android.os.SystemClock.uptimeMillis()
        // Restoring a synthetic Firebase project cost 142 ms on a cold debug launch (android/docs/performance.md).
        // A push-started process also restores synchronously in MessagingService.onCreate, before its Firebase service runs.
        kotlin.concurrent.thread(name = "Message Link push setup", isDaemon = true) {
            val began = android.os.SystemClock.uptimeMillis()
            PhonePushes.restore(this)
            android.util.Log.i("MessageLink", com.natvlabs.messagelink.protocol.Opening.line("firebase", "duration_ms=${android.os.SystemClock.uptimeMillis() - began} worker=true"))
        }
        android.util.Log.i("MessageLink", com.natvlabs.messagelink.protocol.Opening.line("firebase_dispatch", "duration_ms=${android.os.SystemClock.uptimeMillis() - firebaseAt}"))
        Notifications.ensureChannel(this)
        // A notification's reply kept with no job for it (the process ended between the two) gets one now. Off the main thread: it reads a sealed file.
        kotlin.concurrent.thread(name = "Message Link reply check", isDaemon = true) {
            runCatching { com.natvlabs.messagelink.push.NotificationReplies.reconcile(this) }
        }
        android.util.Log.i("MessageLink", com.natvlabs.messagelink.protocol.Opening.line("app"))
    }

    // What the hello tells the server page (ClientDevice): "Android 17", the security update, and the maker and model the phone reports.
    private fun describeDevice() {
        val build = android.os.Build.VERSION.RELEASE_OR_CODENAME
        com.natvlabs.messagelink.protocol.ClientDevice.os = "Android $build"
        com.natvlabs.messagelink.protocol.ClientDevice.osVersion = android.os.Build.VERSION.SECURITY_PATCH.takeIf { it.isNotBlank() }?.let { "Security update $it" }
        val maker = android.os.Build.MANUFACTURER.orEmpty().replaceFirstChar { it.titlecase() }
        val model = android.os.Build.MODEL.orEmpty()
        com.natvlabs.messagelink.protocol.ClientDevice.model = when {
            model.isBlank() -> null
            maker.isBlank() || model.startsWith(maker, ignoreCase = true) -> model
            else -> "$maker $model"
        }
    }
}
