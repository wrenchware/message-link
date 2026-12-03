package com.wrenchware.messages.live

import com.wrenchware.messages.model.Service
import com.wrenchware.messages.protocol.ScopeState

/**
 * Which services have stopped and wait on the user to sign in again, as the server's state says it (ScopeState.waitsOnSignIn): the server sets it
 * from the service's stop until it is seen connected, so a phone that restarts or resumes its feed, and is never told the stop again, still knows. A
 * merged conversation passes over a pin to such a service, as the window does. Scopes are the server's own (ServerState.OfChat). Confined to the inbox's
 * thread. [stated] answers whether any service's wait changed.
 */
internal class SignInWaits {
    private var waiting: Set<String> = emptySet()

    fun stated(states: List<ScopeState>): Boolean {
        val next = states.filter { it.waitsOnSignIn }.mapTo(HashSet()) { it.scope }
        if (next == waiting) return false
        waiting = next
        return true
    }

    /** Whether [chatId]'s service waits on the user to sign in again. */
    fun waits(chatId: String): Boolean = scopeOf(chatId)?.let { it in waiting } == true

    companion object {
        /**
         * A conversation's connection scope, as the server says it (ServerState.OfChat): its service's prefix; an added account's with its key
         * (<service>:account:<key>:), as its events and state name it; a Voice number's with its own key.
         */
        fun scopeOf(chatId: String): String? {
            val service = serviceOf(chatId) ?: return null
            // Every service's prefix is one word and its colon.
            val prefix = chatId.indexOf(':') + 1
            ADDED.matchAt(chatId, prefix)?.let { added -> if (service != Service.Hermes && service != Service.GoogleVoice) return chatId.substring(0, prefix) + added.value }
            if (service != Service.GoogleVoice) return chatId.substring(0, prefix)
            val end = chatId.indexOf(':', prefix)
            return if (end >= 0) chatId.substring(0, end + 1) else null
        }

        // AccountNamespace's marker.
        private val ADDED = Regex("account:[0-9a-f]{32}:")
    }
}
