package com.natvlabs.messagelink.ui.common

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.browser.customtabs.CustomTabsIntent

/**
 * A web page over the app in a Custom Tab (the phone's own browser, in this app's task), for Tailscale's sign-in and the website's guides: Back returns to
 * Message Link, and a sign-in that finishes brings it back by itself (InboxStore.returnFromSignIn). Only https pages; a phone with no browser that takes Custom
 * Tabs gets the browser's own window.
 */
object WebPages {
    fun open(context: Context, url: String) {
        val uri = Uri.parse(url)
        if (uri.scheme != "https") return
        val tab = CustomTabsIntent.Builder().setShowTitle(true).setColorScheme(CustomTabsIntent.COLOR_SCHEME_SYSTEM).build()
        try {
            tab.launchUrl(context, uri)
        } catch (e: ActivityNotFoundException) {
            runCatching { context.startActivity(Intent(Intent.ACTION_VIEW, uri).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) }
        }
    }

    /** Android's share sheet with [text]: the website's setup page handed to the person's computer (by mail, a message to themselves, Nearby Share). */
    fun share(context: Context, subject: String, text: String) {
        val send = Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_SUBJECT, subject).putExtra(Intent.EXTRA_TEXT, text)
        runCatching { context.startActivity(Intent.createChooser(send, null)) }
    }
}
