package com.natvlabs.messagelink.live

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** A conversation whose older page did not come is asked again once at the next subscription, if it is still the one on screen (OlderRetry). */
class OlderRetryTest {
    @Test fun theOneOnScreenIsAskedAgainOncePerSubscription() {
        val retry = OlderRetry()
        retry.failed("a")
        assertEquals("a", retry.due("a"))
        // The same connection: nothing more until it fails again and another subscription comes.
        assertNull(retry.due("a"))
        retry.failed("a")
        assertEquals("a", retry.due("a"))
    }

    @Test fun oneLeftOrNotOnScreenIsForgotten() {
        val retry = OlderRetry()
        retry.failed("a")
        assertNull(retry.due("b"))
        assertNull(retry.due("a"))
        retry.failed("a")
        assertNull("the app away", retry.due(null))
    }

    @Test fun onePageThatCameIsNotAskedAgain() {
        val retry = OlderRetry()
        retry.failed("a")
        retry.succeeded("a")
        assertNull(retry.due("a"))
    }
}
