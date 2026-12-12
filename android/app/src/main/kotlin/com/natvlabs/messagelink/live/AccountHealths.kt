package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ScopeState

/** How one account stands (AccountHealth.cs): the server's words for it, read as they come. */
enum class HealthState { NotSetUp, Connected, Reconnecting, WaitsOnSignIn, GaveUp }

/**
 * One account's health as the server's state says it ([ScopeState.health] and [ScopeState.reason]); a server from before health says it by its flags,
 * read the same way the PC reads them. A word the phone does not know reads as the flags.
 */
data class AccountHealth(val state: HealthState, val reason: String? = null) {
    val waitsOnUser get() = state == HealthState.WaitsOnSignIn
    val isDown get() = state == HealthState.Reconnecting || state == HealthState.WaitsOnSignIn || state == HealthState.GaveUp

    companion object {
        val NotSetUp = AccountHealth(HealthState.NotSetUp)

        fun of(row: ScopeState): AccountHealth {
            val stated = when (row.health) {
                "not_set_up" -> HealthState.NotSetUp
                "connected" -> HealthState.Connected
                "reconnecting" -> HealthState.Reconnecting
                "waits_on_sign_in" -> HealthState.WaitsOnSignIn
                "gave_up" -> HealthState.GaveUp
                else -> null
            }
            if (stated != null) return AccountHealth(stated, row.reason)
            return when {
                row.connected -> AccountHealth(HealthState.Connected)
                !row.configured -> NotSetUp
                // An older server set needsSignInOnly for Google's refused sign-in while a refresh might still renew it, and the stop only once it
                // could not; Google's stop without it was the phone removing the pairing.
                row.waitsOnSignIn -> AccountHealth(HealthState.WaitsOnSignIn,
                    if (row.needsSignInOnly) "sign_in_expired" else if (row.scope.startsWith("google-direct:")) "pairing_lost" else "signed_out")
                row.needsSignInOnly -> AccountHealth(HealthState.Reconnecting, "renewing")
                else -> AccountHealth(HealthState.Reconnecting)
            }
        }
    }
}

/**
 * Each account's health as the server's state says it, by its scope: the server says it from the account's own state beside its helper, so a phone that
 * restarts or resumes its feed, and is never told a stop again, still knows. A merged conversation passes over a pin to a service that waits on sign-in, as
 * the window does, and a conversation whose service is down says why in the phone's own words ([sentence]), pointing to the server's page, where the
 * person fixes it. Scopes are the server's own (ServerState.OfChat). Confined to the inbox's thread. [stated] answers whether any account's health changed.
 */
internal class AccountHealths {
    private var healths: Map<String, AccountHealth> = emptyMap()

    fun stated(states: List<ScopeState>): Boolean {
        val next = states.associate { it.scope to AccountHealth.of(it) }
        if (next == healths) return false
        healths = next
        return true
    }

    /** [chatId]'s account's health; not set up when the server named no such scope. */
    fun healthOf(chatId: String): AccountHealth = scopeOf(chatId)?.let { healths[it] } ?: AccountHealth.NotSetUp

    /** Whether [chatId]'s service waits on the user to sign in again. */
    fun waits(chatId: String): Boolean = healthOf(chatId).waitsOnUser

    /** Why [chatId]'s service can't take a message now, in the phone's words; null while it is connected or not known to be down. Hermes says its own. */
    fun sentence(chatId: String): String? = serviceOf(chatId)?.takeIf { it != Service.Hermes }?.let { HealthWords.sentence(it, healthOf(chatId)) }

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

/**
 * An account's health in the phone's words: what is wrong and, where the person can fix it, that they do so on the server's page, since the phone has no
 * account settings of its own. Google Messages says its link to the phone as the PC does. Null for an account that is connected or not set up.
 */
internal object HealthWords {
    private const val SERVER_PAGE = "on your Message Link Server's page"

    fun sentence(service: Service, health: AccountHealth): String? {
        val name = service.title
        if (service == Service.GoogleMessages) when {
            health.state == HealthState.Connected || health.state == HealthState.NotSetUp -> return null
            health.reason == "pairing_lost" -> return "Google Messages isn't paired anymore. Pair it again $SERVER_PAGE."
            health.reason == "renewing" -> return "Google Messages is renewing its sign-in."
            health.state == HealthState.WaitsOnSignIn -> return "Google Messages' sign-in needs renewing. Sign in again $SERVER_PAGE."
            health.state == HealthState.Reconnecting -> return "Your phone with Google Messages isn't reachable right now."
        }
        return when (health.state) {
            HealthState.Connected, HealthState.NotSetUp -> null
            HealthState.Reconnecting -> "$name is reconnecting."
            HealthState.GaveUp -> "$name isn't connected. Check it $SERVER_PAGE."
            HealthState.WaitsOnSignIn -> when (health.reason) {
                "signed_out" -> "$name signed you out. Sign in again $SERVER_PAGE."
                "session_unreadable" -> "Message Link can't read its saved $name sign-in. Sign in again $SERVER_PAGE."
                "account_check" -> "$name wants to confirm it's you. Follow its steps, then sign in again $SERVER_PAGE."
                "account_suspended" -> "$name has suspended this account."
                else -> "$name needs you to sign in again $SERVER_PAGE."
            }
        }
    }
}
