package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.MessageEdit
import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * A Send later taken back for editing while a sent message is being edited (ConversationScreen's scheduled row): its words went into the edit's box, and
 * Save made them the edited message. They join what the edit set aside instead, and come back as the draft when it ends.
 */
class ScheduledTakeBackTest {
    private val answered = DraftReply("message", "Earlier message", "chat")

    @Test fun theWordsJoinWhatTheEditSetAside() {
        val edit = MessageEdit("sent", "the sent words", "typed before", null)
        val taken = edit.takingBack("scheduled words", answered, "route")
        assertEquals("sent", taken.messageId)
        assertEquals("the sent words", taken.original)
        assertEquals("typed before\nscheduled words", taken.setAside)
        assertEquals(answered, taken.setAsideReply)
    }

    @Test fun aReplySetAsideStays() {
        val own = DraftReply("other", "Earlier message", "chat")
        val taken = MessageEdit("sent", "the sent words", "", own).takingBack("scheduled words", answered, "route")
        assertEquals("scheduled words", taken.setAside)
        assertEquals(own, taken.setAsideReply)
        // The reply set aside decides the conversation, as the composer's chosen reply does outside an edit.
        assertEquals(null, taken.setAsideVia)
    }

    // The conversation of a merge it was to go through comes back with it: kept to the words and reply alone, Send later went through the route the
    // composer held before the edit.
    @Test fun theConversationItWasToGoThroughComesBack() {
        val edit = MessageEdit("sent", "the sent words", "", null)
        assertEquals("chat", edit.takingBack("scheduled words", answered, "route").setAsideVia)
        assertEquals("route", edit.takingBack("scheduled words", null, "route").setAsideVia)
        assertEquals(null, edit.takingBack("scheduled words", null, null).setAsideVia)
    }

    @Test fun wordsGoOnALineOfTheirOwn() {
        assertEquals("words", joinedWords("  ", "words"))
        assertEquals("typed\nwords", joinedWords("typed \n", "words"))
    }
}
