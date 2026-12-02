package com.wrenchware.messages.push

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class NotificationIdentityTest {
    private val first = "messenger:557830308925223"
    private val second = "messenger:818946207816499"

    @Test
    fun `two conversations whose ids share a hash keep their own notifications`() {
        assertEquals("the pair must share a hash, or this proves nothing", first.hashCode(), second.hashCode())
        assertNotEquals(NotificationIdentity.tag(null, first), NotificationIdentity.tag(null, second))
        assertNotEquals(NotificationIdentity.tag("missed", first), NotificationIdentity.tag("missed", second))
    }

    @Test
    fun `a conversation's messages, calls and reminder stay apart and stable`() {
        val tags = listOf(null, "missed", "voicemail", "reminder").map { NotificationIdentity.tag(it, first) }
        assertEquals(tags.size, tags.toSet().size)
        assertEquals(tags[0], NotificationIdentity.tag(null, first))
    }

    @Test
    fun `an action is taken only for the conversation and device its identifier was made for`() {
        val made = NotificationIdentity.action(NotificationIdentity.tag(null, first), "device-1")
        assertTrue(NotificationIdentity.matches(made, first, "device-1"))
        // Extras replaced by a fill-in: another conversation, another device, or none.
        assertFalse(NotificationIdentity.matches(made, second, "device-1"))
        assertFalse(NotificationIdentity.matches(made, first, "device-2"))
        assertFalse(NotificationIdentity.matches(made, first, null))
        assertFalse(NotificationIdentity.matches(null, first, "device-1"))
        assertFalse(NotificationIdentity.matches(made, null, "device-1"))
        val missed = NotificationIdentity.action(NotificationIdentity.tag("missed", first), null)
        assertTrue(NotificationIdentity.matches(missed, first, null))
        assertFalse(NotificationIdentity.matches(missed, first, "device-1"))
        assertFalse(made.contains("device-1"))
    }

    @Test
    fun `an identifier without the device is not taken`() {
        val bare = NotificationIdentity.tag("voicemail", first)
        assertFalse(NotificationIdentity.matches(bare, first, "device-1"))
        assertFalse(NotificationIdentity.matches(bare, first, null))
    }

    @Test
    fun `the tag does not carry the conversation's id`() {
        val tag = NotificationIdentity.tag(null, first)
        assertFalse(tag.contains("557830308925223"))
        assertTrue(tag.startsWith("message:"))
    }
}
