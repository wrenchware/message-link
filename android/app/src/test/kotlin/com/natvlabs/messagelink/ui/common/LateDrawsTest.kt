package com.natvlabs.messagelink.ui.common

import androidx.compose.ui.unit.dp
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The diary's lines of faces and pictures drawn late: one burst's counts, sizes and milliseconds, and nothing for a burst with none late, failed or gone.
 * And each circle and tile told once from its first drawn frame, on a clock the test moves, its bursts settled by hand.
 */
class LateDrawsTest {
    private var clock = 10_000L
    private val settles = ArrayList<() -> Unit>()
    private val said = ArrayList<String>()

    // The process started 4 s before the clock's first reading.
    private fun <T> tally(line: (Int, Int, Int, List<T>, Long) -> String?) =
        LateDraws.Tally(line, now = { clock }, start = { 4_000L }, later = { settles.add(it) }, say = { said.add(it) })

    private val faces = tally<LateDraws.FaceLate> { atOnce, failed, gone, late, since -> LateDraws.facesLine(atOnce, failed, gone, late, since) }
    private val pictures = tally<LateDraws.PictureLate> { atOnce, failed, gone, late, since -> LateDraws.picturesLine(atOnce, failed, gone, late, since) }

    private fun circle(size: Int = 52, group: Boolean = false) = LateDraws.Circle(size.dp, group, now = { clock }, tally = faces)
    private fun tile(video: Boolean = false, backdrop: Boolean = false) = LateDraws.Tile(video, backdrop, now = { clock }, tally = pictures)

    // The bursts asked for so far settle, as SETTLE_MS later would.
    private fun settle() {
        val due = settles.toList()
        settles.clear()
        due.forEach { it() }
    }

    @Test fun facesLineSaysOneBurst() {
        val late = listOf(
            LateDraws.FaceLate(40, LateDraws.From.Kept, 52, group = false),
            LateDraws.FaceLate(10, LateDraws.From.Kept, 52, group = false),
            LateDraws.FaceLate(250, LateDraws.From.Server, 40, group = true),
            LateDraws.FaceLate(20, LateDraws.From.Shared, 52, group = false),
        )
        assertEquals("faces late count=4 at_once=7 failed=1 gone=2 p50_ms=40 max_ms=250 kept=2 server=1 shared=1 group=1 sizes=52:3,40:1 since_start_s=3",
            LateDraws.facesLine(7, 1, 2, late, 3))
        // Circles gone empty are said with nothing late; only faces drawn at once say nothing, and are counted on the next line.
        assertEquals("faces late count=0 at_once=3 failed=0 gone=2 p50_ms=0 max_ms=0 kept=0 server=0 shared=0 group=0 sizes=none since_start_s=0",
            LateDraws.facesLine(3, 0, 2, emptyList(), 0))
        assertNull(LateDraws.facesLine(12, 0, 0, emptyList(), 3))
    }

    @Test fun picturesLineSaysLateFailedAndGone() {
        val late = listOf(
            LateDraws.PictureLate(120, video = true, backdrop = false),
            LateDraws.PictureLate(80, video = false, backdrop = false),
            LateDraws.PictureLate(300, video = false, backdrop = true),
        )
        assertEquals("pictures late count=3 at_once=5 failed=1 gone=0 p50_ms=120 max_ms=300 video=1 backdrop=1 since_start_s=95",
            LateDraws.picturesLine(5, 1, 0, late, 95))
        // Failures or tiles gone empty alone are still said; a burst with nothing late, failed or gone says nothing.
        assertEquals("pictures late count=0 at_once=2 failed=2 gone=0 p50_ms=0 max_ms=0 video=0 backdrop=0 since_start_s=0",
            LateDraws.picturesLine(2, 2, 0, emptyList(), 0))
        assertEquals("pictures late count=0 at_once=0 failed=0 gone=4 p50_ms=0 max_ms=0 video=0 backdrop=0 since_start_s=0",
            LateDraws.picturesLine(0, 0, 4, emptyList(), 0))
        assertNull(LateDraws.picturesLine(9, 0, 0, emptyList(), 0))
    }

    @Test fun aFaceDrawnAtOnceIsToldOnce() {
        val known = circle()
        known.showing(true)
        known.drawn()
        // The server's face replacing the kept one, more frames, and leaving: none of them tells it again.
        clock += 500
        known.arrived(LateDraws.From.Server)
        known.showing(true)
        known.drawn()
        known.gone()
        assertTrue("at once begins no burst", settles.isEmpty())
        // Drawn as an initial, its face drawn 30 ms after that frame.
        val waited = circle(40, group = true)
        waited.showing(false)
        waited.drawn()
        clock += 30
        waited.arrived(LateDraws.From.Kept)
        waited.showing(true)
        waited.gone()
        settle()
        assertEquals(listOf("faces late count=1 at_once=1 failed=0 gone=0 p50_ms=30 max_ms=30 kept=1 server=0 shared=0 group=1 sizes=40:1 since_start_s=6"), said)
    }

    @Test fun lateIsTimedFromTheFirstDrawNotTheComposition() {
        // Composed ahead (a list's look-ahead) empty, drawn 400 ms later still empty, filled 50 ms after that: 50 late, not 450.
        val ahead = tile(video = true)
        ahead.showing(false)
        clock += 400
        ahead.drawn()
        clock += 50
        ahead.showing(true)
        settle()
        assertEquals(listOf("pictures late count=1 at_once=0 failed=0 gone=0 p50_ms=50 max_ms=50 video=1 backdrop=0 since_start_s=6"), said)
    }

    @Test fun arrivingBeforeTheFirstDrawIsAtOnce() {
        // Composed as an initial, its face read and composed before any frame was drawn: nobody saw the initial.
        val quick = circle()
        quick.showing(false)
        quick.arrived(LateDraws.From.Kept)
        quick.showing(true)
        quick.drawn()
        // Composed ahead and never drawn: nothing, whether it fails, fills or leaves.
        val unseen = tile()
        unseen.showing(false)
        unseen.failed()
        unseen.showing(true)
        unseen.gone()
        val unseenCircle = circle()
        unseenCircle.showing(false)
        unseenCircle.gone()
        assertTrue(settles.isEmpty())
        // A circle drawn empty and gone: the burst that says the one at once.
        val flung = circle()
        flung.showing(false)
        flung.drawn()
        flung.gone()
        settle()
        assertEquals(listOf("faces late count=0 at_once=1 failed=0 gone=1 p50_ms=0 max_ms=0 kept=0 server=0 shared=0 group=0 sizes=none since_start_s=6"), said)
    }

    @Test fun failedIsToldOnceAndOnlyWhileEmpty() {
        // Shown late, then a later size's read failing: only the late one.
        val shown = tile()
        shown.showing(false)
        shown.drawn()
        clock += 70
        shown.showing(true)
        shown.failed()
        shown.gone()
        // Drawn empty, its read failing, then filled after all: only the failure.
        val failed = tile(backdrop = true)
        failed.showing(false)
        failed.drawn()
        failed.failed()
        failed.showing(true)
        failed.gone()
        // Failed before its first frame and drawn empty: told as failed by that frame, and not as gone when it leaves.
        val early = tile()
        early.showing(false)
        early.failed()
        early.drawn()
        early.gone()
        // Failed before its first frame, but drawn with pixels another tile decoded: at once.
        val rescued = tile()
        rescued.failed()
        rescued.showing(true)
        rescued.drawn()
        assertEquals("one burst", 1, settles.size)
        settle()
        assertEquals(listOf("pictures late count=1 at_once=1 failed=2 gone=0 p50_ms=70 max_ms=70 video=0 backdrop=0 since_start_s=6"), said)
    }

    @Test fun goneCountsEachDrawnEmptyTileThatLeft() {
        val first = tile()
        first.showing(false)
        first.drawn()
        first.gone()
        val second = tile(backdrop = true)
        second.showing(false)
        second.drawn()
        second.gone()
        // Leaving twice (a key change, then the row) counts once.
        second.gone()
        // Gone with its pixels on screen: not a flash.
        val filled = tile()
        filled.showing(true)
        filled.drawn()
        filled.gone()
        settle()
        assertEquals(listOf("pictures late count=0 at_once=1 failed=0 gone=2 p50_ms=0 max_ms=0 video=0 backdrop=0 since_start_s=6"), said)
    }

    @Test fun aBurstsCountsResetAfterItsLineAndAtOnceCarriesOver() {
        // Three at once, nothing late: no burst, no line, the count kept.
        repeat(3) { circle().apply { showing(true); drawn() } }
        assertTrue(settles.isEmpty())
        // Two late in one burst: one line, with the three before them.
        repeat(2) {
            val late = circle()
            late.showing(false)
            late.drawn()
            clock += 100
            late.showing(true)
        }
        assertEquals("one burst for both", 1, settles.size)
        settle()
        // The next burst starts from nothing.
        clock += 10_000
        val again = circle(40)
        again.showing(false)
        again.drawn()
        clock += 20
        again.showing(true)
        settle()
        assertEquals(listOf(
            "faces late count=2 at_once=3 failed=0 gone=0 p50_ms=100 max_ms=100 kept=0 server=0 shared=2 group=0 sizes=52:2 since_start_s=6",
            "faces late count=1 at_once=0 failed=0 gone=0 p50_ms=20 max_ms=20 kept=0 server=0 shared=1 group=0 sizes=40:1 since_start_s=16",
        ), said)
    }

    @Test fun aBurstThatMakesNoLineKeepsItsCounts() {
        // A kind whose line needs something late: a burst of a failure alone says nothing, and its counts wait for the next line.
        val kind = tally<Int> { atOnce, failed, gone, late, since -> if (late.isEmpty()) null else "a=$atOnce f=$failed g=$gone n=${late.size} s=$since" }
        kind.countAtOnce()
        kind.countFailed()
        settle()
        assertTrue(said.isEmpty())
        kind.countLate(1)
        settle()
        kind.countLate(2)
        settle()
        assertEquals(listOf("a=1 f=1 g=0 n=1 s=6", "a=0 f=0 g=0 n=1 s=6"), said)
    }
}
