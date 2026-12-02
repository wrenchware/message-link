package com.wrenchware.messages.ui.inbox

import com.wrenchware.messages.model.InboxView
import com.wrenchware.messages.model.Label
import com.wrenchware.messages.model.LabelColour
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class RowLinesTest {
    // What the diary says of a row's line changing sorts the ways a service's snippet and the message itself differ, without the words.
    @Test fun sortsHowALineChanged() {
        assertEquals("spacing", RowLines.relation("See you  at\nnine", "See you at nine"))
        assertEquals("name", RowLines.relation("Sample: See you", "See you"))
        assertEquals("cut", RowLines.relation("See you at nine tomorrow morning", "See you at nine…"))
        assertEquals("other", RowLines.relation("Photo", "You sent a photo."))
        assertEquals("empty", RowLines.relation("", "Photo"))
    }

    @Test fun saysKindsAndLengthsNeverWords() {
        val time = java.time.LocalDateTime.of(2026, 10, 27, 9, 0)
        val before = RowLines.Shown("message", InboxView.All, "See you at nine", "google-direct:preview:c1", time)
        val after = RowLines.Shown("message", InboxView.All, "Sample: See you at nine", "google-direct:m7", time.plusSeconds(2))
        val line = RowLines.describe(before, after, "GoogleMessages", 350, 120)!!
        // Lengths are of the words alone, not of the view in front of them.
        assertTrue(line, line.startsWith("row line changed service=GoogleMessages words=name len=15>23 shared=1 "))
        assertTrue(line, line.endsWith(" stand_in=yes>no message=other time=moved_s=2 on_screen_ms=350 since_ms=120"))
        assertFalse(line, line.contains("See") || line.contains("Sample") || line.contains("c1") || line.contains("m7") || line.contains("All"))
        assertNull(RowLines.describe(before, before, "GoogleMessages", 0, 0))
    }

    // Instagram's stand-in ends ":preview" rather than holding "preview:", and must still count as a stand-in, not a real message.
    @Test fun knowsInstagramsStandIn() {
        val time = java.time.LocalDateTime.of(2026, 10, 27, 9, 0)
        val before = RowLines.Shown("message", InboxView.All, "See you", "instagram:abc:preview", time)
        val after = RowLines.Shown("message", InboxView.All, "See you", "instagram:abc:m1", time)
        val line = RowLines.describe(before, after, "Instagram", 40, 40)!!
        assertTrue(line, line.startsWith("row line changed service=Instagram words=same len=7>7 shared=7 "))
        assertTrue(line, line.endsWith(" stand_in=yes>no message=other time=same on_screen_ms=40 since_ms=40"))
        assertFalse(line, line.contains("See") || line.contains("abc") || line.contains("m1"))
        assertTrue(RowLines.describe(after, before, "Instagram", 900, 860)!!.contains(" stand_in=no>yes "))
        val typing = RowLines.describe(RowLines.Shown("typing", null, "", null, time), after, "Instagram", 5, 5)!!
        assertTrue(typing, typing.contains(" words=typing len=0>7 shared=0 stand_in=none>no "))
    }

    // A conversation with no sent or received message (New chat's, or one holding only messages kept for later) has no time of its own. Given "now"
    // as its row's time, every minute's redraw would write a line saying it had moved a minute.
    @Test fun aRowWithNoMessageHasNoTime() {
        assertNull(RowLines.describe(RowLines.Shown("message", InboxView.All, "", null, null), RowLines.Shown("message", InboxView.All, "", null, null),
            "Messenger", 60_000, 60_000))
        assertNull(RowLines.describe(RowLines.Shown("draft", null, "", null, null), RowLines.Shown("draft", null, "", null, null), "Instagram", 120_000, 60_000))
        // Its first message coming in says the time appeared, rather than how far it moved from a "now" that was never a message's.
        val time = java.time.LocalDateTime.of(2026, 10, 27, 9, 0)
        val first = RowLines.describe(RowLines.Shown("message", InboxView.All, "", null, null), RowLines.Shown("message", InboxView.All, "Hi", "m1", time),
            "Messenger", 900, 900)!!
        assertTrue(first, first.endsWith(" words=empty len=0>2 shared=0 stand_in=none>no message=other time=none on_screen_ms=900 since_ms=900"))
        val gone = RowLines.describe(RowLines.Shown("message", InboxView.All, "Hi", "m1", time), RowLines.Shown("message", InboxView.All, "", null, null),
            "Messenger", 900, 900)!!
        assertTrue(gone, gone.contains(" time=none "))
    }

    // A label's view reads "OfLabel(label=Label(name=…, colour=…))", spaces and all: the line's words are measured apart from it, and nothing of the
    // label (its name, its colour, that it is a label) reaches the line.
    @Test fun aLabelsViewIsNeitherMeasuredNorWritten() {
        val time = java.time.LocalDateTime.of(2026, 10, 27, 9, 0)
        val club = InboxView.OfLabel(Label("Book club night", LabelColour.Blue))
        val before = RowLines.Shown("message", club, "See you at nine", "google-direct:preview:c1", time)
        val after = RowLines.Shown("message", club, "Sample: See you at nine", "google-direct:m7", time)
        val line = RowLines.describe(before, after, "GoogleMessages", 350, 120)!!
        assertEquals("row line changed service=GoogleMessages words=name len=15>23 shared=1 stand_in=yes>no message=other time=same on_screen_ms=350 " +
            "since_ms=120", line)
        // A change of view alone changes nothing on the line, which is keyed by its words: from one label to another, or out to
        // All, with the same words, nothing is written; new words on the way into a view are said as any other.
        val family = InboxView.OfLabel(Label("Family", LabelColour.Green))
        assertNull(RowLines.describe(after, RowLines.Shown("message", family, "Sample: See you at nine", "google-direct:m7", time), "GoogleMessages", 10, 10))
        assertNull(RowLines.describe(after, RowLines.Shown("message", InboxView.All, "Sample: See you at nine", "google-direct:m7", time), "GoogleMessages", 10, 10))
        val into = RowLines.describe(RowLines.Shown("message", InboxView.All, "See you at nine", "m7", time), after, "GoogleMessages", 10, 10)!!
        assertTrue(into, into.contains(" words=name len="))
        listOf(into, line).forEach { written ->
            listOf("Book", "club", "night", "Family", "Blue", "Green", "OfLabel", "Label", "label", "name=", "colour", "See", "Sample")
                .forEach { assertFalse(written, written.contains(it)) }
        }
    }

    // The unread count and the bold it gives, as counts and yes or no only.
    @Test fun saysHowTheUnreadCountChanged() {
        assertEquals("row unread changed service=Messenger unread=0>2 bold=no>yes on_screen_ms=40", RowLines.describeUnread(0, 2, "Messenger", 40))
        assertEquals("row unread changed service=merged unread=3>1 bold=yes>yes on_screen_ms=900", RowLines.describeUnread(3, 1, "merged", 900))
        assertEquals("row unread changed service=Instagram unread=1>0 bold=yes>no on_screen_ms=75", RowLines.describeUnread(1, 0, "Instagram", 75))
        assertNull(RowLines.describeUnread(2, 2, "GoogleVoice", 10))
    }
}
