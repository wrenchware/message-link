package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.HostState
import com.natvlabs.messagelink.protocol.ScopeState
import com.natvlabs.messagelink.protocol.WireJson
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import com.natvlabs.messagelink.model.Service
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.io.File
import org.junit.Test

/** Each account's health (AccountHealths), read from the server's state: in its words, or from a server before them by its flags; and the phone's words for it. */
class AccountHealthsTest {
    private val KEY = "0123456789abcdef0123456789abcdef"
    private fun state(vararg scopes: ScopeState) = scopes.toList()

    @Test
    fun aServiceWaitsWhileTheServerSaysSo() {
        val waits = AccountHealths()
        assertFalse("nothing stated yet", waits.waits("messenger:pat"))
        assertTrue("told", waits.stated(state(ScopeState("messenger:", configured = true, waitsOnSignIn = true))))
        assertTrue(waits.waits("messenger:pat"))
        assertFalse("another service", waits.waits("google-direct:pat"))
        assertFalse("unchanged", waits.stated(state(ScopeState("messenger:", configured = true, waitsOnSignIn = true))))
        assertTrue("connected again", waits.stated(state(ScopeState("messenger:", connected = true, configured = true))))
        assertFalse(waits.waits("messenger:pat"))
    }

    /** A phone that starts while a service waits has only the server's first state to go by (the stop is never replayed), and that is enough. */
    @Test
    fun aRestartedPhoneKnowsFromTheFirstState() {
        val first = WireJson.decodeFromString(HostState.serializer(),
            """{"scopes":[{"scope":"instagram:","connected":false,"configured":true,"waitsOnSignIn":true},{"scope":"messenger:","connected":true,"configured":true}]}""")
        val waits = AccountHealths()
        assertTrue(waits.stated(first.scopes))
        assertTrue(waits.waits("instagram:pat"))
        assertFalse(waits.waits("messenger:pat"))
        // A server that does not send the flag says nothing waits.
        assertFalse(WireJson.decodeFromString(ScopeState.serializer(), """{"scope":"instagram:","configured":true}""").waitsOnSignIn)
    }

    /** Scopes as the server names them (ServerState.OfChat): each Voice number its own, and an added account its own, apart from its service's first. */
    @Test
    fun scopesAreTheServersOwn() {
        val waits = AccountHealths()
        waits.stated(state(ScopeState("gvoice:a:", configured = true, waitsOnSignIn = true), ScopeState("gvoice:b:", connected = true, configured = true),
            ScopeState("messenger:", configured = true, waitsOnSignIn = true)))
        assertTrue(waits.waits("gvoice:a:+15550100"))
        assertFalse(waits.waits("gvoice:b:+15550100"))
        assertFalse("an added account is its own", waits.waits("messenger:account:$KEY:pat"))
        waits.stated(state(ScopeState("messenger:", configured = true), ScopeState("messenger:account:$KEY:", configured = true, waitsOnSignIn = true)))
        assertTrue(waits.waits("messenger:account:$KEY:pat"))
        assertFalse("the first account is its own too", waits.waits("messenger:pat"))
        assertEquals("hermes:", AccountHealths.scopeOf("hermes:helper"))
        assertEquals("google-direct:account:$KEY:", AccountHealths.scopeOf("google-direct:account:$KEY:42"))
        assertNull("no service", AccountHealths.scopeOf("merged:pat"))
    }

    /** A row in the server's words says its health and reason, and a word from a later server reads as the flags. */
    @Test
    fun healthWordsAreRead() {
        val healths = AccountHealths()
        healths.stated(state(ScopeState("instagram:", configured = true, health = "waits_on_sign_in", reason = "account_check"),
            ScopeState("messenger:", configured = true, health = "gave_up"), ScopeState("gvoice:a:", configured = true, health = "a_later_word")))
        assertEquals(AccountHealth(HealthState.WaitsOnSignIn, "account_check"), healths.healthOf("instagram:pat"))
        assertTrue(healths.waits("instagram:pat"))
        assertEquals(AccountHealth(HealthState.GaveUp), healths.healthOf("messenger:pat"))
        assertFalse("gave up is not a sign-in", healths.waits("messenger:pat"))
        assertEquals(AccountHealth(HealthState.Reconnecting), healths.healthOf("gvoice:a:+15550100"))
        // The phone's words point to the server's page, and say nothing for an account that is connected or not set up.
        assertEquals("Instagram wants to confirm it's you. Follow its steps, then sign in again on your Message Link Server's page.", healths.sentence("instagram:pat"))
        assertEquals("Messenger isn't connected. Check it on your Message Link Server's page.", healths.sentence("messenger:pat"))
        assertNull(healths.sentence("google-direct:pat"))
        assertNull("Hermes says its own", healths.sentence("hermes:helper"))
        // An older server's Google flags: a stop without needsSignInOnly was the pairing removed, and needsSignInOnly alone a renewal under way.
        assertEquals(AccountHealth(HealthState.WaitsOnSignIn, "pairing_lost"), AccountHealth.of(ScopeState("google-direct:", configured = true, waitsOnSignIn = true)))
        assertEquals(AccountHealth(HealthState.Reconnecting, "renewing"), AccountHealth.of(ScopeState("google-direct:", configured = true, needsSignInOnly = true)))
        assertEquals(AccountHealth(HealthState.WaitsOnSignIn, "sign_in_expired"),
            AccountHealth.of(ScopeState("google-direct:", configured = true, needsSignInOnly = true, waitsOnSignIn = true)))
    }

    /**
     * The cases the PC's harness holds every place to (AccountHealthConformanceChecks writes tests/MessageLink.ContractTests/Fixtures/account-health.json):
     * each row as the server writes it reads here as the same state, the phone says a down account in words of its own, and no two causes of one service
     * read the same.
     */
    @Test
    fun theHarnessCasesReadTheSameHere() {
        val path = System.getenv("MESSAGES_HEALTH_FIXTURE")
        assumeTrue("MESSAGES_HEALTH_FIXTURE names no fixture; run android/Test-Protocol.ps1", path != null)
        val words = mutableMapOf<Service, MutableList<String>>()
        val lines = File(path!!).readLines().filter { it.isNotBlank() }
        assertTrue("no cases", lines.size >= 30)
        for (line in lines) {
            val case = Json.parseToJsonElement(line).jsonObject
            val service = Service.entries.single { it.title == case.getValue("service").jsonPrimitive.content }
            val row = WireJson.decodeFromJsonElement(ScopeState.serializer(), case.getValue("row"))
            val health = AccountHealth.of(row)
            val expected = case.getValue("state").jsonPrimitive.content
            val state = when (health.state) {
                HealthState.Connected -> "connected"
                HealthState.NotSetUp -> "not_set_up"
                HealthState.Reconnecting -> "waiting"
                HealthState.GaveUp -> "stopped"
                HealthState.WaitsOnSignIn -> "needs_sign_in"
            }
            assertEquals(line, expected, state)
            val sentence = HealthWords.sentence(service, health)
            assertEquals(line, health.isDown, sentence != null)
            if (sentence != null) words.getOrPut(service) { mutableListOf() }.add(sentence)
        }
        for ((service, said) in words) assertEquals("two causes of ${service.title} read the same: $said", said.size, said.toSet().size)
    }
}
