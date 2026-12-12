package com.natvlabs.messagelink.ui.common

import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.unit.Dp
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlin.math.roundToInt

/**
 * Faces drawn first as an initial (a group's own picture: as its members' faces) and pictures drawn first as an empty
 * tile, for the phone's diary: their decoding lines go to logcat only, which a busy phone scrolls past within minutes.
 * Each circle and tile is told once, from the first frame it is really drawn in, not its composition: a list composes rows
 * ahead of the screen, and one composed ahead and never drawn was seen by nobody, so it is told nothing. Drawn with its
 * face or pixels (at once, also when they came after its composition but before that frame), drawn empty and filled later
 * (late, in ms from that frame), never filled (failed), or gone from the screen still empty (gone: a fling's flashes,
 * which a late count never sees). A burst is said as one line per kind [SETTLE_MS] after its first, off the main thread,
 * with the at-once count since that kind's last line. Counts, sizes and milliseconds only, never whose face or which
 * picture.
 */
object LateDraws {
    /** Where a late face came from: the copy kept on the phone, the server's (none kept), or another circle that had just decoded it. */
    enum class From { Kept, Server, Shared }

    data class FaceLate(val ms: Long, val from: From, val sizeDp: Int, val group: Boolean)

    /** [backdrop]: the viewer's blurred backdrop (a picture drawn unsized), not a conversation's tile. */
    data class PictureLate(val ms: Long, val video: Boolean, val backdrop: Boolean)

    /**
     * One circle or tile, told once from its first drawn frame. Main thread only: the composition's side effects, its effects and the draw pass all run
     * there. What its frames hold comes from the composition ([showing]), a plain field the draw pass reads, so watching adds no state for drawing to read.
     */
    internal abstract class Watch(private val now: () -> Long) {
        abstract val tally: Tally<*>
        private var present = false
        private var drawnAt = NOT_DRAWN
        private var told = false
        // Its reading gave nothing before its first frame: told as failed once it is drawn empty, and nothing if it never is.
        private var failedEarly = false

        /** What the composition just put in its frames, its face or pixels or not: told after each composition, so before the frame that draws it. */
        fun showing(present: Boolean) {
            this.present = present
            if (!present || told || drawnAt == NOT_DRAWN) return
            told = true
            late(now() - drawnAt)
        }

        /** A frame of it was drawn ([followDraws]' modifier): the first one has its face or pixels (at once) or is empty, and the clock starts. */
        fun drawn() {
            if (drawnAt != NOT_DRAWN) return
            drawnAt = now()
            when {
                told -> {}
                present -> { told = true; tally.countAtOnce() }
                failedEarly -> { told = true; tally.countFailed() }
            }
        }

        /** Its reading gave nothing while it was still empty. */
        fun failed() {
            if (told) return
            if (drawnAt == NOT_DRAWN) { failedEarly = true; return }
            told = true
            tally.countFailed()
        }

        /** It left the composition: one drawn empty and still waiting went off the screen empty. */
        fun gone() {
            if (told || drawnAt == NOT_DRAWN) return
            told = true
            tally.countGone()
        }

        protected abstract fun late(ms: Long)
    }

    /** A face's circle, [size] across; [group], a group's own picture, drawn as its members' faces until it is read. */
    internal class Circle(
        size: Dp,
        private val group: Boolean,
        now: () -> Long = { android.os.SystemClock.uptimeMillis() },
        override val tally: Tally<FaceLate> = faces,
    ) : Watch(now) {
        private val sizeDp = size.value.roundToInt()
        private var from = From.Shared

        /** The face set for the circle came [from] there: the composition that draws it tells [showing], late or at once. */
        fun arrived(from: From) { this.from = from }

        override fun late(ms: Long) = tally.countLate(FaceLate(ms, from, sizeDp, group))
    }

    /** A picture's tile; [backdrop], the viewer's blurred backdrop rather than a conversation's tile. */
    internal class Tile(
        private val video: Boolean,
        private val backdrop: Boolean,
        now: () -> Long = { android.os.SystemClock.uptimeMillis() },
        override val tally: Tally<PictureLate> = pictures,
    ) : Watch(now) {
        override fun late(ms: Long) = tally.countLate(PictureLate(ms, video, backdrop))
    }

    /** The faces line for one burst, or null for one with nothing late, failed or gone; [sinceStartS], when it began, in seconds since the process started. */
    fun facesLine(atOnce: Int, failed: Int, gone: Int, late: List<FaceLate>, sinceStartS: Long): String? {
        if (late.isEmpty() && failed == 0 && gone == 0) return null
        val ms = late.map { it.ms }.sorted()
        val sizes = late.groupingBy { it.sizeDp }.eachCount().entries.sortedByDescending { it.key }.joinToString(",") { "${it.key}:${it.value}" }
        return "faces late count=${late.size} at_once=$atOnce failed=$failed gone=$gone p50_ms=${ms.getOrElse(ms.size / 2) { 0L }} " +
            "max_ms=${ms.lastOrNull() ?: 0L} kept=${late.count { it.from == From.Kept }} server=${late.count { it.from == From.Server }} " +
            "shared=${late.count { it.from == From.Shared }} group=${late.count { it.group }} sizes=${sizes.ifEmpty { "none" }} since_start_s=$sinceStartS"
    }

    /** The pictures line for one burst, or null for one with nothing late, failed or gone; [sinceStartS] as for [facesLine]. */
    fun picturesLine(atOnce: Int, failed: Int, gone: Int, late: List<PictureLate>, sinceStartS: Long): String? {
        if (late.isEmpty() && failed == 0 && gone == 0) return null
        val ms = late.map { it.ms }.sorted()
        return "pictures late count=${late.size} at_once=$atOnce failed=$failed gone=$gone p50_ms=${ms.getOrElse(ms.size / 2) { 0L }} " +
            "max_ms=${ms.lastOrNull() ?: 0L} video=${late.count { it.video }} backdrop=${late.count { it.backdrop }} since_start_s=$sinceStartS"
    }

    /**
     * What one kind has counted since its last line. A late, failed or gone one begins a burst, settled [later] ([SETTLE_MS], off the main thread) into one
     * line that is said ([say]); at-once ones begin none and wait for the next line, and counts that make no line wait with them. [now] stamps when a burst
     * began, read against [start], the process's start.
     */
    internal class Tally<T>(
        private val line: (atOnce: Int, failed: Int, gone: Int, late: List<T>, sinceStartS: Long) -> String?,
        private val now: () -> Long = { android.os.SystemClock.uptimeMillis() },
        private val start: () -> Long = { android.os.Process.getStartUptimeMillis() },
        private val later: (() -> Unit) -> Unit = { settle -> scope.launch { delay(SETTLE_MS); settle() } },
        private val say: (String) -> Unit = { android.util.Log.i("MessageLink", it); com.natvlabs.messagelink.push.PhoneDiary.write(it) },
    ) {
        private var atOnce = 0
        private var failed = 0
        private var gone = 0
        private val late = ArrayList<T>()
        // When the burst being settled had its first late, failed or gone one; NOT_BEGUN while none is.
        private var began = NOT_BEGUN

        fun countAtOnce() { synchronized(this) { atOnce++ } }
        fun countLate(one: T) = burst { late.add(one) }
        fun countFailed() = burst { failed++ }
        fun countGone() = burst { gone++ }

        // The first of a burst has the kind's line said once the burst settles.
        private fun burst(count: () -> Unit) {
            val first = synchronized(this) {
                count()
                if (began != NOT_BEGUN) return
                now().also { began = it }
            }
            later { settle(first) }
        }

        private fun settle(first: Long) {
            val said = synchronized(this) {
                began = NOT_BEGUN
                line(atOnce, failed, gone, late, (first - start()) / 1000)?.also { atOnce = 0; failed = 0; gone = 0; late.clear() }
            }
            said?.let(say)
        }
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val faces = Tally<FaceLate>(line = { atOnce, failed, gone, late, since -> facesLine(atOnce, failed, gone, late, since) })
    private val pictures = Tally<PictureLate>(line = { atOnce, failed, gone, late, since -> picturesLine(atOnce, failed, gone, late, since) })

    // A list drawn or scrolled is one line, not one per circle.
    private const val SETTLE_MS = 2_000L
    private const val NOT_DRAWN = Long.MIN_VALUE
    private const val NOT_BEGUN = Long.MIN_VALUE
}

/**
 * Ties [watch] to the circle or tile it watches (null for none: no face to read, or no faces given): what its frames hold ([present], told after each
 * composition, so before the frame that draws it), and its leaving. Returns the modifier that tells it of each frame drawn: it draws nothing and reads no
 * state, and is the same modifier for as long as [watch] is, so what is drawn, and when, is as without it.
 */
@Composable
internal fun followDraws(watch: LateDraws.Watch?, present: Boolean): Modifier {
    SideEffect { watch?.showing(present) }
    DisposableEffect(watch) { onDispose { watch?.gone() } }
    return remember(watch) { if (watch == null) Modifier else Modifier.drawBehind { watch.drawn() } }
}
