package com.natvlabs.messagelink

import android.content.ComponentName
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build

/**
 * The launcher entry. One adaptive icon, as Google's guidance has it: the launcher gives it its shape, and a themed launcher (Material You, Samsung's
 * palette for app icons) draws its monochrome layer in the wallpaper's colors. There is no plain icon (the bubbles with nothing behind them): launchers,
 * Samsung's among them, fill a clear background black.
 *
 * The entry is the activity-alias IconModern. IconPlain stays in the manifest, wearing the same icon, because Android keeps a phone's record of which
 * alias is enabled across updates: a phone with IconPlain enabled would otherwise be left with no launcher entry at all. [settle] moves such a phone back.
 */
object AppIcon {
    private const val MODERN = "com.natvlabs.messagelink.IconModern"
    private const val PLAIN = "com.natvlabs.messagelink.IconPlain"

    /**
     * Called as the app leaves the screen: disabling the alias the app was opened through closes its task at once, even with DONT_KILL_APP (seen on
     * the emulator), so never while it is in use. Modern enabled first, so the app is never without a launcher entry.
     */
    fun settle(context: Context) {
        val pm = context.packageManager
        val plain = ComponentName(context.packageName, PLAIN)
        if (pm.getComponentEnabledSetting(plain) != PackageManager.COMPONENT_ENABLED_STATE_ENABLED) return
        val modern = ComponentName(context.packageName, MODERN)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            pm.setComponentEnabledSettings(listOf(
                PackageManager.ComponentEnabledSetting(modern, PackageManager.COMPONENT_ENABLED_STATE_DEFAULT, PackageManager.DONT_KILL_APP),
                PackageManager.ComponentEnabledSetting(plain, PackageManager.COMPONENT_ENABLED_STATE_DEFAULT, PackageManager.DONT_KILL_APP),
            ))
        } else {
            pm.setComponentEnabledSetting(modern, PackageManager.COMPONENT_ENABLED_STATE_DEFAULT, PackageManager.DONT_KILL_APP)
            pm.setComponentEnabledSetting(plain, PackageManager.COMPONENT_ENABLED_STATE_DEFAULT, PackageManager.DONT_KILL_APP)
        }
    }
}
