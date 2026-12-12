package com.natvlabs.messagelink.push

import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import com.natvlabs.messagelink.MainActivity
import com.natvlabs.messagelink.R

/**
 * What the phone shows while it answers a PC's contact request woken by a `contacts` push (protocol 29). The server
 * sends that push urgently (a phone that buzzes and saves at once beats one that saves whenever Android gets to it), and
 * Firebase lowers an app whose urgent pushes show nothing, so each one shows this. Its own category, so a person can quiet
 * it in Android's settings apart from messages. Taken away when the work ends.
 */
object ContactsNotice {
    private const val CHANNEL = "pc-contacts"
    private const val TAG = "pc-contacts"
    // The catch-up job's own bound (PushCatchUpWorker): a notice never outlives a job that was stopped without reaching its end.
    private const val TIMEOUT_MS = 180_000L

    @SuppressLint("MissingPermission") // Checked below, with the version Android asks it from.
    fun show(context: Context) {
        // The app's notifications and permission, not Notifications.allowed: that also asks the messages category, and turning messages off must
        // leave this category its own (its own switch is read below).
        if (!NotificationManagerCompat.from(context).areNotificationsEnabled()) return
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.TIRAMISU &&
            context.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) != android.content.pm.PackageManager.PERMISSION_GRANTED) return
        val manager = context.getSystemService(NotificationManager::class.java)
        if (manager.getNotificationChannel(CHANNEL) == null)
            manager.createNotificationChannel(NotificationChannel(CHANNEL, "Contacts from your PC", NotificationManager.IMPORTANCE_DEFAULT)
                .apply { description = "Shown while your phone saves or looks up a contact for your PC" })
        if (manager.getNotificationChannel(CHANNEL)?.importance == NotificationManager.IMPORTANCE_NONE) return
        val open = PendingIntent.getActivity(context, TAG.hashCode(),
            Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP), PendingIntent.FLAG_IMMUTABLE)
        val notification = NotificationCompat.Builder(context, CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("Updating contacts from your PC")
            .setCategory(NotificationCompat.CATEGORY_STATUS)
            .setOnlyAlertOnce(true)
            .setTimeoutAfter(TIMEOUT_MS)
            .setContentIntent(open)
            .setAutoCancel(true)
            .build()
        NotificationManagerCompat.from(context).notify(TAG, 1, notification)
        PhoneDiary.write("contacts notice shown")
    }

    fun done(context: Context) = NotificationManagerCompat.from(context).cancel(TAG, 1)
}
