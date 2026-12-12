package com.natvlabs.messagelink.push

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/**
 * A push handed over by adb (debug builds only): the sample server writes each push it seals to a file, and
 * `adb -s emulator-5554 shell am broadcast -a com.natvlabs.messagelink.DEBUG_PUSH -n com.natvlabs.messagelink.dev/com.natvlabs.messagelink.push.DebugPushReceiver --es p <base64>`
 * gives it to the same handler Firebase's delivery does, as an urgent one; `--ez quiet true` hands it over as a normal-priority one instead.
 */
class DebugPushReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val sealed = intent.getStringExtra("p") ?: return
        val urgent = !intent.getBooleanExtra("quiet", false)
        // Off the main thread, as Firebase's delivery is: keeping it and a catch-up read files and the network.
        val pending = goAsync()
        Thread {
            try { Pushes.handle(context.applicationContext, sealed, urgent) } finally { pending.finish() }
        }.start()
    }
}
