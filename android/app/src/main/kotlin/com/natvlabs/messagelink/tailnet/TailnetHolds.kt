package com.natvlabs.messagelink.tailnet

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

/**
 * Who keeps the phone's Tailscale node up, and when it stops: nothing keeps a tunnel in the background (there is no persistent notification), so the node
 * runs only while something needs it. Four things do: work done with the app closed (a push's catch-up, a notification's or the car's reply), a screen in
 * front ([inFront]), the screens through their background grace, and a sign-in open in the browser, whose key lives only in the running node until it
 * completes. When the last one lets go, the node stops.
 *
 * Each release asks [Node.stopUnless] once, which decides under the node's start and stop lock: a holder counted before it keeps the node, and one
 * counted after starts it again behind it.
 */
class TailnetHolds(private val node: Node, private val inFront: () -> Boolean, private val scope: CoroutineScope) {
    interface Node {
        /** Stops the node unless [keep] (asked under the node's start and stop lock) says to keep it. Nothing when the node was never started. */
        suspend fun stopUnless(keep: () -> Boolean)

        /** Whether the node is on the tailnet now; read from its own memory. */
        suspend fun running(): Boolean
    }

    private val lock = Any()
    private var work = 0
    // From the screens' return to the front until their grace ends.
    private var screens = false
    // The sign-in followed now. A later one replaces it, and only the current one's end lets go: an earlier follow running out (ten minutes) under a
    // sign-in still open in the browser would stop the node holding its key.
    private var signIn: Job? = null

    /** Runs [block] holding the node; when it ends, the node stops unless something else holds it. */
    suspend fun <T> holding(block: suspend () -> T): T {
        synchronized(lock) { work++ }
        try {
            return block()
        } finally {
            synchronized(lock) { work-- }
            withContext(NonCancellable) { stopIfUnheld() }
        }
    }

    /** The screens came back to the front: they hold the node until their grace ends ([screensLeft]). */
    fun screensReturned() = synchronized(lock) { screens = true }

    /** The screens' background grace ended: they let go. */
    suspend fun screensLeft() {
        synchronized(lock) { screens = false }
        stopIfUnheld()
    }

    /** The screens are gone (their view model cleared, which ends the grace's timer with it). On this object's own scope, as theirs is already ended. */
    fun screensGone() {
        synchronized(lock) { screens = false }
        scope.launch { stopIfUnheld() }
    }

    /**
     * Holds the node for a sign-in just opened in the browser, in place of any followed before, until Tailscale says this phone is on its network or
     * [SIGN_IN_WAIT_MS] pass. Signed in, [signedIn] brings the app back over the browser, and the hold stays [SIGN_IN_RETURN_MS] more for it to come to
     * the front, which then holds the node itself.
     */
    fun followSignIn(signedIn: () -> Unit) {
        val follow = scope.launch(start = CoroutineStart.LAZY) {
            val mine = coroutineContext[Job]
            try {
                val on = withTimeoutOrNull(SIGN_IN_WAIT_MS) {
                    do delay(POLL_MS) while (!runCatching { node.running() }.getOrDefault(false))
                } != null
                // Replaced or ended meanwhile (its node seen running just before), it brings nothing forward over a newer sign-in's page.
                if (on && synchronized(lock) { signIn === mine }) {
                    signedIn()
                    delay(SIGN_IN_RETURN_MS)
                }
            } finally {
                val current = synchronized(lock) { (signIn === mine).also { if (it) signIn = null } }
                if (current) withContext(NonCancellable) { stopIfUnheld() }
            }
        }
        val earlier = synchronized(lock) { signIn.also { signIn = follow } }
        earlier?.cancel()
        follow.start()
    }

    /** No sign-in is followed any more: the node is being stopped or signed out on purpose. */
    fun endSignIn() {
        val earlier = synchronized(lock) { signIn.also { signIn = null } }
        earlier?.cancel()
    }

    private suspend fun stopIfUnheld() = node.stopUnless { synchronized(lock) { work > 0 || screens || signIn != null } || inFront() }

    companion object {
        /** How often a sign-in's follow looks at the node; it reads only the node's own memory. */
        const val POLL_MS = 500L
        /** How long a sign-in opened in the browser is followed. */
        const val SIGN_IN_WAIT_MS = 600_000L
        /** How long a finished sign-in still holds the node, for the app to come back to the front over the browser. */
        const val SIGN_IN_RETURN_MS = 5_000L
    }
}
