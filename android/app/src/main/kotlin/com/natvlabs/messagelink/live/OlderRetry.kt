package com.natvlabs.messagelink.live

/**
 * The conversations whose older page did not come (history.older failed). The screen asks for the next older page only
 * when its scroll position changes, and at the top of the list it cannot, so a failed one would look frozen until the app
 * is swiped away. The one on screen is asked again once per new subscription ([due]); a failure then waits for the next
 * one, so nothing loops on a connection that cannot answer.
 */
internal class OlderRetry {
    private val failed = HashSet<String>()

    fun failed(id: String) { failed += id }

    fun succeeded(id: String) { failed -= id }

    /**
     * A new subscription: [visible] (the conversation on screen with the app in front, or null) when its older page had failed. Every other is forgotten:
     * opening one asks for its older page again by itself.
     */
    fun due(visible: String?): String? {
        val due = visible?.takeIf { it in failed }
        failed.clear()
        return due
    }
}
