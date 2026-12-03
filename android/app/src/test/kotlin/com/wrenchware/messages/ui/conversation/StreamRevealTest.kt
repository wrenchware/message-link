package com.wrenchware.messages.ui.conversation

import androidx.compose.runtime.snapshots.Snapshot
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class StreamRevealTest {
    /** Runs frames 16 ms apart from [from] until [until] (inclusive), as the frame clock would. */
    private fun StreamReveal.frames(from: Long, until: Long) { var t = from; while (t <= until) { advance(t); t += 16 } }

    @Test fun startsWhole() {
        val reveal = StreamReveal("Hello there", 11)
        assertEquals(11f, reveal.shown)
        assertFalse(reveal.moving)
        assertEquals("Hello there", reveal.visible(AnnotatedString("Hello there"), 0, Color.Black).text)
    }

    @Test fun aLumpIsRevealedEvenlyOverThePace() {
        val reveal = StreamReveal("Hello", 5)
        reveal.advance(1000)
        reveal.take("Hello there, friend", 19)
        assertEquals(5f, reveal.shown)
        reveal.advance(1016) // the clock starts again from rest
        reveal.frames(1032, 1166)
        val half = reveal.shown
        assertTrue("about half way at 150 ms: $half", half in 10f..14f)
        reveal.frames(1182, 1330)
        assertEquals(19f, reveal.shown)
    }

    @Test fun catchesUpWhenLumpsComeFaster() {
        val reveal = StreamReveal("a", 1)
        reveal.advance(0)
        reveal.take("a" + " b".repeat(50), 101)
        reveal.frames(16, 96)
        // A second lump arrives before the first is out: what is left of both goes out within the pace again.
        reveal.take("a" + " b".repeat(150), 301)
        reveal.frames(112, 112 + 300)
        assertEquals(301f, reveal.shown)
    }

    @Test fun neverTrailsFarBehind() {
        val reveal = StreamReveal("a", 1)
        reveal.advance(0)
        reveal.take("a" + "x".repeat(2000), 2001)
        assertEquals(2001f - StreamReveal.MOST_BEHIND, reveal.shown)
    }

    @Test fun theTrimmedEndDoesNotJump() {
        val reveal = StreamReveal("Done ", 5)
        reveal.advance(0)
        reveal.take("Done", 4)
        assertEquals(4f, reveal.shown)
        assertFalse(reveal.moving)
    }

    @Test fun otherWordsShowAtOnce() {
        val reveal = StreamReveal("First draft", 11)
        reveal.advance(0)
        reveal.take("Something else entirely", 23)
        assertEquals(23f, reveal.shown)
        assertFalse(reveal.moving)
    }

    @Test fun wordsAppearWholeAndFadeIn() {
        val reveal = StreamReveal("One", 3)
        reveal.advance(0)
        reveal.take("One two three", 13)
        reveal.advance(16)
        reveal.advance(116) // a third of the way: into "two"
        reveal.advance(132)
        val text = reveal.visible(AnnotatedString("One two three"), 0, Color.Black)
        // The word the reveal is inside is drawn whole, never cut part way.
        assertEquals("One two", text.text)
        val fading = text.spanStyles.single()
        assertEquals("two", text.text.substring(fading.start, fading.end))
        assertTrue(fading.item.color.alpha in 0.01f..0.99f)
        reveal.frames(148, 600)
        assertFalse(reveal.moving)
        assertEquals("One two three", reveal.visible(AnnotatedString("One two three"), 0, Color.Black).text)
        assertTrue(reveal.visible(AnnotatedString("One two three"), 0, Color.Black).spanStyles.isEmpty())
    }

    @Test fun laterBlocksWaitTheirTurn() {
        val reveal = StreamReveal("ab", 2)
        reveal.advance(0)
        reveal.take("ab\n\ncd", 4)
        assertTrue(reveal.reached(0, 2))
        assertFalse(reveal.reached(2, 2))
        assertTrue(reveal.reached(2, 0))
        reveal.frames(16, 400)
        assertTrue(reveal.reached(2, 2))
    }

    @Test fun aMarkerNotYetCountedStillWatchesTheClock() {
        val reveal = StreamReveal("ab", 2)
        reveal.advance(0)
        reveal.take("ab cd", 5)
        reveal.advance(16)
        reveal.advance(17) // part way into the first new character: reached, not yet counted
        assertTrue(reveal.reached(2, 3))
        val reads = HashSet<Any>()
        val snapshot = Snapshot.takeSnapshot { reads += it }
        val opacity = try { snapshot.enter { reveal.opacity(2) } } finally { snapshot.dispose() }
        assertEquals(0f, opacity)
        // A graphicsLayer showing it at 0 is drawn again only if it read state; it did, so the frames to come fade it in.
        assertTrue(reads.isNotEmpty())
        reveal.frames(33, 600)
        assertEquals(1f, reveal.opacity(2))
    }

    @Test fun wordEnd() {
        assertEquals(3, StreamReveal.wordEnd("one two", 1))
        assertEquals(4, StreamReveal.wordEnd("one two", 4))
        assertEquals(7, StreamReveal.wordEnd("one two", 5))
        assertEquals(0, StreamReveal.wordEnd("one", 0))
    }
}
