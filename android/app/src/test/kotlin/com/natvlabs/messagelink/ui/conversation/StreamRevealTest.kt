package com.natvlabs.messagelink.ui.conversation

import androidx.compose.runtime.snapshots.Snapshot
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

private const val LINE = 32
private const val LINE_PX = 68
// The emulator's, at which a body line is 68 px.
private const val DENSITY = 2.8125f

class StreamRevealTest {
    /** Runs frames 16 ms apart from [from] until [until] (inclusive), as the frame clock would. */
    private fun StreamReveal.frames(from: Long, until: Long) { var t = from; while (t <= until) { advance(t); t += 16 } }

    @Test fun startsWhole() {
        val reveal = StreamReveal("Hello there", 11)
        assertEquals(11f, reveal.shown)
        assertFalse(reveal.moving)
        assertEquals("Hello there", reveal.visible(MarkdownBlock.Words(AnnotatedString("Hello there")), 0, Color.Black).text)
    }

    @Test fun theFirstWordsSetOffAtTheirPace() {
        val reveal = StreamReveal("Hello", 5)
        reveal.advance(1000)
        reveal.take("Hello there, friend", 19, 1000)
        assertEquals(5f, reveal.shown)
        reveal.advance(1016) // the clock starts again from rest
        reveal.frames(1032, 1166)
        val half = reveal.shown
        assertTrue("about half way at 150 ms: $half", half in 10f..14f)
        reveal.frames(1182, 1600)
        assertEquals(19f, reveal.shown)
    }

    @Test fun trailsByAboutTheTimeBetweenChanges() {
        // 20 characters every 150 ms: the reveal learns the shorter gap and keeps up, about one change behind.
        val (_, frames) = play(List(20) { 150L }, 20)
        val lastChange = frames.last { it.at < 20 * 150L }
        assertTrue("trailing by ${lastChange.length - lastChange.shown} characters", lastChange.length - lastChange.shown <= 40f)
    }

    @Test fun neverTrailsFarBehind() {
        val reveal = StreamReveal("a", 1)
        reveal.advance(0)
        reveal.take("a" + "x".repeat(2000), 2001, 0)
        assertEquals(2001f - StreamReveal.MOST_BEHIND, reveal.shown)
    }

    @Test fun theTrimmedEndDoesNotJump() {
        val reveal = StreamReveal("Done ", 5)
        reveal.advance(0)
        reveal.take("Done", 4, 0)
        assertEquals(4f, reveal.shown)
        assertFalse(reveal.moving)
    }

    @Test fun otherWordsShowAtOnce() {
        val reveal = StreamReveal("First draft", 11)
        reveal.advance(0)
        reveal.take("Something else entirely", 23, 0)
        assertEquals(23f, reveal.shown)
        assertFalse(reveal.moving)
    }

    @Test fun wordsAppearWholeAndFadeIn() {
        val reveal = StreamReveal("One", 3)
        reveal.advance(0)
        reveal.take("One two three", 13, 0)
        reveal.advance(16)
        reveal.advance(116) // a third of the way: into "two"
        reveal.advance(132)
        val text = reveal.visible(MarkdownBlock.Words(AnnotatedString("One two three")), 0, Color.Black)
        // The word the reveal is inside is drawn whole, never cut part way.
        assertEquals("One two", text.text)
        val fading = text.spanStyles.single()
        assertEquals("two", text.text.substring(fading.start, fading.end))
        assertTrue(fading.item.color.alpha in 0.01f..0.99f)
        reveal.frames(148, 600)
        assertFalse(reveal.moving)
        assertEquals("One two three", reveal.visible(MarkdownBlock.Words(AnnotatedString("One two three")), 0, Color.Black).text)
        assertTrue(reveal.visible(MarkdownBlock.Words(AnnotatedString("One two three")), 0, Color.Black).spanStyles.isEmpty())
    }

    @Test fun laterBlocksWaitTheirTurn() {
        val reveal = StreamReveal("ab", 2)
        reveal.advance(0)
        reveal.take("ab\n\ncd", 4, 0)
        assertTrue(reveal.reached(0))
        assertFalse(reveal.reached(2))
        assertTrue(reveal.reached(2, rule = true))
        reveal.frames(16, 400)
        assertTrue(reveal.reached(2))
    }

    @Test fun aMarkerNotYetCountedStillWatchesTheClock() {
        val reveal = StreamReveal("ab", 2)
        reveal.advance(0)
        reveal.take("ab cd", 5, 0)
        reveal.advance(16)
        reveal.advance(17) // part way into the first new character: reached, not yet counted
        assertTrue(reveal.reached(2))
        val reads = HashSet<Any>()
        val snapshot = Snapshot.takeSnapshot { reads += it }
        val opacity = try { snapshot.enter { reveal.opacity(2) } } finally { snapshot.dispose() }
        assertEquals(0f, opacity)
        // A graphicsLayer showing it at 0 is drawn again only if it read state; it did, so the frames to come fade it in.
        assertTrue(reads.isNotEmpty())
        reveal.frames(33, 600)
        assertEquals(1f, reveal.opacity(2))
    }

    /** A frame as drawn: when, how far the reveal stood, how tall the words were laid out and the height they were given. */
    private class Frame(val at: Long, val shown: Float, val length: Int, val laidOut: Int, val height: Int)

    /**
     * A reply arriving as the server sends it, [size] characters more after each of [gaps], drawn every 16 ms. The words are laid out [LINE] characters to a
     * line [LINE_PX] tall, so the layout steps a whole line when the reveal starts a new one, as a Text does.
     */
    private fun play(gaps: List<Long>, size: Int): Pair<StreamReveal, List<Frame>> {
        var text = "Hello"
        val reveal = StreamReveal(text, text.length)
        reveal.held(LINE_PX, DENSITY)
        val arrivals = gaps.runningFold(0L) { at, gap -> at + gap }.drop(1)
        val frames = ArrayList<Frame>()
        var next = 0
        var at = 0L
        while (at <= arrivals.last() + 3000) {
            while (next < arrivals.size && arrivals[next] <= at) {
                text += " word".repeat(size / 5)
                reveal.take(text, text.length, arrivals[next++])
            }
            reveal.advance(at)
            val laidOut = LINE_PX * maxOf(1, (StreamReveal.wordEnd(text, reveal.shown.toInt()) + LINE - 1) / LINE)
            frames += Frame(at, reveal.shown, reveal.length, laidOut, reveal.held(laidOut, DENSITY))
            at += 16
        }
        return reveal to frames
    }

    /** Arrivals as uneven as the server's: about every 300 ms, but 200 or 400 apart. */
    private val uneven = List(20) { if (it % 2 == 0) 200L else 400L }

    @Test fun anUnevenStreamComesOutAtASteadyPace() {
        val (_, frames) = play(uneven, 30)
        val streaming = frames.filter { it.at in 600L..uneven.sum() }
        val speeds = streaming.zipWithNext { a, b -> (b.shown - a.shown) / (b.at - a.at) * 1000 }
        // Characters a second: the stream brings 100.
        assertTrue("the reveal stood still while words were still coming: ${speeds.count { it == 0f }} frames", speeds.none { it == 0f })
        val jump = speeds.zipWithNext { a, b -> kotlin.math.abs(b - a) }.max()
        assertTrue("the speed changed by $jump characters a second from one frame to the next", jump <= 15f)
    }

    @Test fun theBubbleGrowsOntoANewLineOverSeveralFrames() {
        val (reveal, frames) = play(uneven, 30)
        val step = frames.zipWithNext { a, b -> kotlin.math.abs(b.height - a.height) }.max()
        assertTrue("the words grew $step px in one frame", step <= 12)
        // Never taller than the words laid out, so no blank space shows below them.
        assertTrue(frames.all { it.height <= it.laidOut })
        assertFalse(reveal.moving)
        assertEquals(frames.last().laidOut, frames.last().height)
    }

    @Test fun linesThatComeCloseTogetherStillGrowGently() {
        // A short heading, then its paragraph's first line three frames later: each a line and a block's gap.
        val reveal = StreamReveal("a", 1)
        reveal.held(LINE_PX, DENSITY)
        reveal.advance(0)
        reveal.take("a" + " b".repeat(100), 201, 0)
        val heights = ArrayList<Int>()
        for (frame in 1..60) {
            reveal.advance(frame * 16L)
            val laidOut = LINE_PX + if (frame >= 4) 180 else if (frame >= 1) 90 else 0
            heights += reveal.held(laidOut, DENSITY)
        }
        val step = heights.zipWithNext { a, b -> b - a }.max()
        assertTrue("the words grew $step px in one frame", step <= 12)
        assertEquals(LINE_PX + 180, heights.last())
    }

    @Test fun wordEnd() {
        assertEquals(3, StreamReveal.wordEnd("one two", 1))
        assertEquals(4, StreamReveal.wordEnd("one two", 4))
        assertEquals(7, StreamReveal.wordEnd("one two", 5))
        assertEquals(0, StreamReveal.wordEnd("one", 0))
    }
}
