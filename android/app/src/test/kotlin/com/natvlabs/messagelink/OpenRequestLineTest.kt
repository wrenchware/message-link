package com.natvlabs.messagelink

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class OpenRequestLineTest {
    // A conversation asked for (a tapped notification, a search result, a share): how long it waited, whether the list had rows, whether it slid in,
    // and from where.
    @Test fun saysWaitListedAnimatedAndWhereFrom() {
        assertEquals("open request waited_ms=1240 listed=no animated=yes via=notification", openRequestLine(1240, false, true, "notification"))
        assertEquals("open request waited_ms=16 listed=yes animated=yes via=search", openRequestLine(16, true, true, "search"))
        assertEquals("open request waited_ms=40 listed=yes animated=no via=notification", openRequestLine(40, true, false, "notification"))
    }

    // On a phone it slides in over the list, Settings or another conversation; not when it is the one already open, nor beside the list.
    @Test fun slidesOnlyOnAPhoneAndOnlyWhenSomethingElseShows() {
        assertTrue(openSlides(twoPane = false, last = InboxKey, id = "a"))
        assertTrue(openSlides(twoPane = false, last = SettingsKey, id = "a"))
        assertTrue(openSlides(twoPane = false, last = ConversationKey("b"), id = "a"))
        assertTrue(openSlides(twoPane = false, last = null, id = "a"))
        assertFalse(openSlides(twoPane = false, last = ConversationKey("a"), id = "a"))
        assertFalse(openSlides(twoPane = true, last = InboxKey, id = "a"))
        assertFalse(openSlides(twoPane = true, last = ConversationKey("b"), id = "a"))
    }
}
