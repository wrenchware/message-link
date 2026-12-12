package com.natvlabs.messagelink.ui.settings

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri

/**
 * Texting links from other apps (the dialer's and Contacts' Message, sms: links): which app Android opens them with, and the one it should.
 *
 * No app may save Android's choice itself, and an Always picked in Android's Open with is kept for that link's action and scheme alone, while dialers
 * differ in which they send. Samsung's Contacts sends a form other than SENDTO smsto:, so a check of that form alone says Android asks while texting in
 * fact opens here. So the opener is read across every form, and the form offered for Always is the one this phone's own dialer last sent, learned when one
 * arrives here; before any has, SENDTO smsto:, the form Android documents for texting a number.
 *
 * Updating this app clears its SENDTO choice, and the default SMS app (Google Messages) takes SENDTO back; a VIEW choice survives (seen on an Android 17
 * emulator). So after an update a SENDTO dialer reads "Opens in Google Messages" here until it is set again.
 */
internal object TextingLinks {
    private const val FILE = "texting-links"
    private const val ACTION = "action"
    private const val SCHEME = "scheme"
    private val ACTIONS = setOf(Intent.ACTION_SENDTO, Intent.ACTION_VIEW)
    private val SCHEMES = setOf("sms", "smsto", "mms", "mmsto")

    /** A texting link another app opened here: its action and scheme are kept (never its number), so Settings offers Always for that form. */
    fun learn(context: Context, intent: Intent) {
        val action = intent.action?.takeIf { it in ACTIONS } ?: return
        val scheme = intent.data?.scheme?.takeIf { it in SCHEMES } ?: return
        context.getSharedPreferences(FILE, Context.MODE_PRIVATE).edit().putString(ACTION, action).putString(SCHEME, scheme).apply()
    }

    /** The form this phone's dialer last sent, or null before one has arrived. */
    private fun learned(context: Context): Pair<String, String>? {
        val prefs = context.getSharedPreferences(FILE, Context.MODE_PRIVATE)
        val action = prefs.getString(ACTION, null)?.takeIf { it in ACTIONS } ?: return null
        val scheme = prefs.getString(SCHEME, null)?.takeIf { it in SCHEMES } ?: return null
        return action to scheme
    }

    /** Android's Open with for the learned form, with no number: picking this app there opens nothing (MainActivity.shared). */
    fun offer(context: Context) {
        val (action, scheme) = learned(context) ?: (Intent.ACTION_SENDTO to "smsto")
        runCatching { context.startActivity(Intent(action, Uri.parse("$scheme:"))) }
    }

    /**
     * The app Android opens a texting link with, or null when it asks each time. Once the dialer's form is known, that form's alone: another form
     * opening here must not hide that the dialer's still asks, which the row's tap then sets. Before, this app if any form opens here, else the first
     * other app found.
     */
    fun opener(context: Context): String? {
        val forms = learned(context)?.let { (action, scheme) -> listOf(Intent(action, Uri.fromParts(scheme, "5550100", null))) }
            ?: ACTIONS.flatMap { action -> listOf("smsto", "sms").map { scheme -> Intent(action, Uri.fromParts(scheme, "5550100", null)) } }
        val openers = forms.mapNotNull { intent ->
            runCatching {
                val handlers = context.packageManager.queryIntentActivities(intent, 0).map { it.activityInfo.packageName }.toSet()
                // A chooser (android, or the intent resolver on newer releases) is not among the apps that handle the link.
                context.packageManager.resolveActivity(intent, PackageManager.MATCH_DEFAULT_ONLY)?.activityInfo?.packageName?.takeIf { it in handlers }
            }.getOrNull()
        }
        return openers.firstOrNull { it == context.packageName } ?: openers.firstOrNull()
    }
}
