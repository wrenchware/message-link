package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.HostState
import com.wrenchware.messages.protocol.ScopeState
import com.wrenchware.messages.protocol.WireJson
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Which services wait on the user to sign in again (SignInWaits): read from the server's state, which says it until the service connects. */
class SignInWaitsTest {
    private val KEY = "0123456789abcdef0123456789abcdef"
    private fun state(vararg scopes: ScopeState) = scopes.toList()

    @Test
    fun aServiceWaitsWhileTheServerSaysSo() {
        val waits = SignInWaits()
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
        val waits = SignInWaits()
        assertTrue(waits.stated(first.scopes))
        assertTrue(waits.waits("instagram:pat"))
        assertFalse(waits.waits("messenger:pat"))
        // A server that does not send the flag says nothing waits.
        assertFalse(WireJson.decodeFromString(ScopeState.serializer(), """{"scope":"instagram:","configured":true}""").waitsOnSignIn)
    }

    /** Scopes as the server names them (ServerState.OfChat): each Voice number its own, and an added account its own, apart from its service's first. */
    @Test
    fun scopesAreTheServersOwn() {
        val waits = SignInWaits()
        waits.stated(state(ScopeState("gvoice:a:", configured = true, waitsOnSignIn = true), ScopeState("gvoice:b:", connected = true, configured = true),
            ScopeState("messenger:", configured = true, waitsOnSignIn = true)))
        assertTrue(waits.waits("gvoice:a:+15550100"))
        assertFalse(waits.waits("gvoice:b:+15550100"))
        assertFalse("an added account is its own", waits.waits("messenger:account:$KEY:pat"))
        waits.stated(state(ScopeState("messenger:", configured = true), ScopeState("messenger:account:$KEY:", configured = true, waitsOnSignIn = true)))
        assertTrue(waits.waits("messenger:account:$KEY:pat"))
        assertFalse("the first account is its own too", waits.waits("messenger:pat"))
        assertEquals("hermes:", SignInWaits.scopeOf("hermes:helper"))
        assertEquals("google-direct:account:$KEY:", SignInWaits.scopeOf("google-direct:account:$KEY:42"))
        assertNull("no service", SignInWaits.scopeOf("merged:pat"))
    }
}
