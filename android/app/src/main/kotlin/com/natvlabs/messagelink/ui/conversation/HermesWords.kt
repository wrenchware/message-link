package com.natvlabs.messagelink.ui.conversation

import android.animation.ValueAnimator
import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameMillis
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.layout.layout
import androidx.compose.ui.unit.constrainHeight
import kotlinx.coroutines.delay
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.roundToInt
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import com.natvlabs.messagelink.ui.theme.Mono
import androidx.compose.ui.text.style.LineBreak
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.ui.theme.Grid

/**
 * A Hermes message's words in its bubble: its Markdown drawn ([HermesMarkdown]), and a reply that is still coming in revealed at an even pace rather than in
 * the server's lumps ([StreamReveal]): the words come out a frame at a time at a speed that eases rather than jumps, each word fading in, and the bubble
 * grows onto each new line over a few frames. Only words that grow while the bubble is on screen ([live]) move: opening the thread or
 * scrolling back to a reply shows it whole, and with the phone's animations off it simply shows what came.
 */
@Composable
fun HermesWords(id: String, text: String, ink: Color, live: Boolean, modifier: Modifier = Modifier) {
    val blocks = remember(text, ink) { HermesMarkdown.blocksOf(text, ink) }
    val length = remember(blocks) { HermesMarkdown.lengthOf(blocks) }
    // Animator duration scale 0 (Developer options, or Remove animations in Accessibility) turns every animator off.
    val animates = live && remember { ValueAnimator.areAnimatorsEnabled() }
    val reveal = if (animates) remember(id) { StreamReveal(text, length) } else null
    if (reveal != null) LaunchedEffect(reveal, text, length) {
        reveal.take(text, length, System.nanoTime() / 1_000_000)
        while (reveal.moving) withFrameMillis(reveal::advance)
        // A second at rest with no more words: the reply is done, or stood still long enough to count as a new start.
        delay(1000)
        reveal.ended()?.let { android.util.Log.i("MessageLink", it) }
    }
    // While a reveal runs, its words are held to the height it gives them ([StreamReveal.held]) and cut off below it.
    val hold = if (reveal == null) Modifier else Modifier
        .drawWithContent { clipRect(-size.width, -size.height, size.width * 2, size.height) { this@drawWithContent.drawContent() } }
        .layout { measurable, constraints ->
            val words = measurable.measure(constraints)
            layout(words.width, constraints.constrainHeight(reveal.held(words.height, density))) { words.place(0, 0) }
        }
    Column(modifier.padding(horizontal = Grid.bubblePadH, vertical = Grid.bubblePadV).then(hold), verticalArrangement = Arrangement.spacedBy(BlockGap)) {
        Blocks(blocks, 0, reveal, ink)
    }
}

@Composable
private fun Blocks(blocks: List<MarkdownBlock>, start: Int, reveal: StreamReveal?, ink: Color) {
    var at = start
    for (block in blocks) {
        val from = at
        at += HermesMarkdown.lengthOf(listOf(block))
        // What the reveal has not reached yet is not drawn, so the bubble grows as the words come rather than holding the space for them.
        if (reveal != null && !reveal.reached(from, rule = block == MarkdownBlock.Rule)) break
        when (block) {
            is MarkdownBlock.Words -> Words(block, from, reveal, ink)
            is MarkdownBlock.Quote -> {
                val bar = ink.copy(alpha = ink.alpha * 0.35f)
                Column(
                    Modifier.drawBehind { drawRoundRect(bar, Offset.Zero, Size(QuoteBar.toPx(), size.height), androidx.compose.ui.geometry.CornerRadius(QuoteBar.toPx() / 2)) }
                        .padding(start = QuoteBar + 10.dp),
                    verticalArrangement = Arrangement.spacedBy(BlockGap),
                ) { Blocks(block.blocks, from, reveal, ink) }
            }
            is MarkdownBlock.Items -> Column(verticalArrangement = Arrangement.spacedBy(if (block.tight) 2.dp else BlockGap)) {
                var itemAt = from
                for (item in block.items) {
                    val itemFrom = itemAt
                    itemAt += HermesMarkdown.lengthOf(item.blocks)
                    if (reveal != null && !reveal.reached(itemFrom)) break
                    Row {
                        // The marker comes in with its item's first word.
                        Text(item.marker, style = MaterialTheme.typography.bodyLarge, color = ink,
                            modifier = Modifier.widthIn(min = 16.dp).then(if (reveal == null) Modifier else Modifier.graphicsLayer { alpha = reveal.opacity(itemFrom) }))
                        Spacer(Modifier.width(6.dp))
                        Column(Modifier.weight(1f, fill = false), verticalArrangement = Arrangement.spacedBy(BlockGap)) { Blocks(item.blocks, itemFrom, reveal, ink) }
                    }
                }
            }
            MarkdownBlock.Rule -> Box(Modifier.fillMaxWidth().height(1.dp).background(ink.copy(alpha = ink.alpha * 0.25f)))
        }
    }
}

@Composable
private fun Words(block: MarkdownBlock.Words, from: Int, reveal: StreamReveal?, ink: Color) {
    val shown = if (reveal == null) block.text else reveal.visible(block, from, ink)
    when (block.kind) {
        // Greedy line breaking, so words added at the end never move the ones before them to another line as the reveal goes on.
        MarkdownBlock.Kind.Text -> Text(shown, style = MaterialTheme.typography.bodyLarge.copy(lineBreak = LineBreak.Simple), color = ink)
        // Code and tables keep their lines as written: scrolled sideways, never wrapped. Their panel comes in with their first word.
        MarkdownBlock.Kind.Code, MarkdownBlock.Kind.Table -> Box(
            Modifier.then(if (reveal == null) Modifier else Modifier.graphicsLayer { alpha = reveal.opacity(from) }).clip(RoundedCornerShape(8.dp)).background(ink.copy(alpha = ink.alpha * 0.08f)).horizontalScroll(rememberScrollState())
                .padding(horizontal = 10.dp, vertical = 8.dp),
        ) {
            Text(shown, style = MaterialTheme.typography.bodyMedium.copy(fontFamily = Mono), color = ink, softWrap = false)
        }
    }
}

private val BlockGap = 8.dp
private val QuoteBar = 3.dp

/**
 * How far a growing reply has been revealed, counted in the characters its blocks show ([HermesMarkdown.lengthOf]), and how tall its words are let be.
 *
 * The server sends the whole reply so far about every 300 ms, unevenly. The reveal trails what has come by about the time between changes ([lead], learned
 * as they come), and its speed eases toward the one that would close that gap ([SPEED_EASE_MILLIS]) rather than jumping with each change, never slower than
 * [SLOWEST] so the end of a change never crawls; so a late change slows it rather than stopping it. It never trails the words that came by more than
 * [MOST_BEHIND] characters. Every character remembers the frame it was reached in, and fades in over [FADE_MILLIS] from it.
 *
 * Only revealed words are laid out, so their height steps by a line (or a block and its gap) the frame the reveal starts one. While it runs the words are
 * held to a height that follows theirs on a critically damped spring ([held], [GROW_RATE]): a new line comes in over a few frames, and the list, which keeps
 * the newest message at the bottom, slides up instead of jumping.
 */
@Stable
class StreamReveal(private var words: String, length: Int) {
    var length = length
        private set
    /** Characters revealed; at [length], all. */
    var shown by mutableFloatStateOf(length.toFloat())
        private set
    /** The frame time the fades are read against. */
    var now by mutableLongStateOf(0L)
        private set
    /** Every character before this is fully drawn. */
    var settled = length
        private set
    // Characters a millisecond, and how far behind the changes the reveal runs, in milliseconds.
    private var rate = 0f
    private var lead = LEAD_FIRST
    private var lastTake = -1L
    private var lastFrame = -1L
    // The frames that revealed characters and are still fading: up to which character each reached, and when.
    private val reachedUpTo = ArrayList<Int>()
    private val reachedAt = ArrayList<Long>()
    // The height the words are given while a reveal runs, NaN when they take their own; how fast it is growing (pixels a millisecond); the height they
    // were last laid out at.
    private var height by mutableFloatStateOf(Float.NaN)
    private var growth = 0f
    private var laidOut = -1
    private var pixelsPerDp = 1f

    private val revealing get() = shown < length || reachedAt.isNotEmpty()

    /** Still revealing, fading or growing: frames are wanted. */
    val moving get() = revealing || !height.isNaN()

    /**
     * The message's words are now [text], showing [newLength] characters, as of [atMillis] on the frame clock. Words that carry on from the last ones are
     * revealed; anything else (an edit, or a different message in the row) is shown at once. The end of a reply trims the trailing space the lumps before it
     * had, and stays as it is.
     */
    fun take(text: String, newLength: Int, atMillis: Long) {
        if (text != words) takes++
        val before = words
        words = text
        if (text == before && newLength == length) return
        if (!text.startsWith(before.trimEnd())) {
            length = newLength; shown = newLength.toFloat(); settled = newLength; rate = 0f
            reachedUpTo.clear(); reachedAt.clear()
            height = Float.NaN; growth = 0f
            return
        }
        if (newLength <= shown) {
            length = newLength; shown = newLength.toFloat(); settled = minOf(settled, newLength)
            return
        }
        if (lastTake >= 0) lead = (lead * 0.7f + (atMillis - lastTake) * 0.3f).coerceIn(LEAD_SHORTEST, LEAD_LONGEST)
        lastTake = atMillis
        // From rest, the clock starts with the next frame rather than counting the time it stood still.
        if (shown >= length) {
            lastFrame = -1L
            if (restAt >= 0) stood += atMillis - restAt
            largestJump = maxOf(largestJump, stopped)
        }
        stopped = 0f
        restAt = -1L
        length = newLength
        if (length - shown > MOST_BEHIND) {
            shown = (length - MOST_BEHIND).toFloat()
            reachedUpTo += shown.toInt(); reachedAt += now
        }
        // The first words set off at the speed they came at; after that the speed only eases.
        if (rate == 0f) { rate = maxOf(SLOWEST, (length - shown) / lead); settingOff = true }
        if (height.isNaN() && laidOut >= 0) { height = laidOut.toFloat(); growth = 0f }
    }

    /** One frame at [frameMillis]: the reveal moves on, the height follows the words, and fades that are done let go. */
    fun advance(frameMillis: Long) {
        now = frameMillis
        // A frame that came late moves things on as one at most 100 ms long, so a stall never ends in a leap.
        val elapsed = if (lastFrame < 0) 0L else minOf(100L, frameMillis - lastFrame)
        lastFrame = frameMillis
        if (shown < length) {
            val was = shown.toInt()
            val from = shown
            val wanted = maxOf(SLOWEST, (length - shown) / lead)
            rate = maxOf(SLOWEST, rate + (wanted - rate) * (1 - exp(-elapsed / SPEED_EASE_MILLIS)))
            shown = minOf(length.toFloat(), shown + rate * elapsed)
            if (shown.toInt() > was) { reachedUpTo += shown.toInt(); reachedAt += frameMillis }
            if (elapsed > 0) {
                val pace = (shown - from) / elapsed
                when {
                    // The first words setting off from a standing start are not a change of speed while words come.
                    settingOff -> speed = pace
                    // Caught up: a stop, which counts once more words come (the end of a reply is not one).
                    shown >= length -> { stopped = speed; speed = 0f }
                    else -> speedChanged(pace)
                }
                settingOff = false
            }
            if (shown >= length) restAt = frameMillis
        }
        frames++
        late = elapsed > 25
        if (late) lateFrames++
        while (reachedAt.isNotEmpty() && frameMillis - reachedAt[0] >= FADE_MILLIS) {
            settled = maxOf(settled, reachedUpTo.removeAt(0))
            reachedAt.removeAt(0)
        }
        grow(elapsed)
    }

    // The held height moves toward the words' own on a critically damped spring, solved exactly for the frame, so it starts and ends a line gently and
    // never overshoots into blank space. Words that got shorter are followed at once.
    private fun grow(elapsed: Long) {
        val from = height
        if (from.isNaN() || laidOut < 0) return
        val target = laidOut.toFloat()
        if (target <= from) {
            height = target; growth = 0f
        } else if (elapsed > 0) {
            val off = from - target
            val decay = exp(-GROW_RATE * elapsed)
            val pull = growth + GROW_RATE * off
            // Lines that come close together (a short heading, then its paragraph) would add up their speeds; the growth is held to [FASTEST_GROWTH].
            val fastest = FASTEST_GROWTH * pixelsPerDp
            height = minOf(target, target + (off + pull * elapsed) * decay, from + fastest * elapsed)
            growth = minOf(fastest, (growth - GROW_RATE * pull * elapsed) * decay)
        }
        if (!revealing && target - height < 0.5f) { height = Float.NaN; growth = 0f }
    }

    /** The height the words are given, in pixels, when laid out they take [measured]: their own, or less while they are still growing into it. */
    fun held(measured: Int, density: Float): Int {
        laidOut = measured
        pixelsPerDp = density
        val hold = height
        val given = if (hold.isNaN()) measured else minOf(measured, hold.roundToInt())
        if (reported >= 0 && given != reported && moving) {
            grewFrames++
            if (given < reported) largestDrop = maxOf(largestDrop, reported - given) else if (!late) largestStep = maxOf(largestStep, given - reported)
        }
        mostHidden = maxOf(mostHidden, measured - given)
        reported = given
        return given
    }

    /** The line that says how the reveal went since the last one, once it has taken words; null when it has not. */
    fun ended(): String? {
        if (takes == 0) return null
        val line = "hermes reveal ended takes=$takes frames=$frames late_frames=$lateFrames stood_ms=$stood largest_speed_jump_cps=${(largestJump * 1000).toInt()} " +
            "lead_ms=${lead.toInt()} grew_frames=$grewFrames largest_step_px=$largestStep largest_drop_px=$largestDrop most_hidden_px=$mostHidden"
        takes = 0; frames = 0; lateFrames = 0; stood = 0; largestJump = 0f; stopped = 0f; grewFrames = 0; largestStep = 0; largestDrop = 0; mostHidden = 0
        return line
    }

    // For the line ended() writes: changes taken; frames run, and those more than 25 ms after the one before (dropped frames, whose steps are left out of
    // largestStep); time spent caught up while words were still coming (and when it caught up, -1 while it has not); the largest change of speed from one
    // frame to the next (a stop counts once words follow it); frames the height changed in, the most it grew in a frame on time and shrank in any; and the
    // most it fell short of the words laid out.
    private var takes = 0
    private var frames = 0
    private var late = false
    private var lateFrames = 0
    private var stood = 0L
    private var restAt = -1L
    private var speed = 0f
    private var settingOff = false
    private var stopped = 0f
    private var largestJump = 0f
    private var grewFrames = 0
    private var largestStep = 0
    private var largestDrop = 0
    private var mostHidden = 0
    private var reported = -1

    private fun speedChanged(to: Float) {
        largestJump = maxOf(largestJump, abs(to - speed))
        speed = to
    }


    /** How far character [index] has faded in, 0 to 1. */
    fun opacity(index: Int): Float {
        // Read on every path: a graphicsLayer asking this is drawn again only when state it read changes. A list's marker drawn the frame the reveal stands
        // part way into its first character (reached, not yet counted) would read nothing, and its layer would keep that 0 for good: the first bullet
        // would go missing.
        val now = now
        if (index < settled) return 1f
        for (i in reachedUpTo.indices) if (index < reachedUpTo[i]) return ((now - reachedAt[i]).toFloat() / FADE_MILLIS).coerceIn(0f, 1f)
        return 0f
    }

    /**
     * Whether a block or list item starting at character [from] has been reached: once its first character has. A [rule], which shows no characters, comes
     * once the one before is done. Anything else with no characters yet (a heading or list item only just begun) waits for one, so it never takes a line
     * that goes again when its first words come.
     */
    fun reached(from: Int, rule: Boolean = false) = if (rule) shown >= from else shown > from

    /**
     * What [block], starting at character [from], shows now: up to the reveal, finished to the end of the word it is in (so a word never breaks across lines
     * half way), with each word still fading drawn in [ink] at its opacity.
     */
    fun visible(block: MarkdownBlock.Words, from: Int, ink: Color): AnnotatedString {
        val text = block.text
        val upTo = block.before(shown.toInt() - from)
        if (upTo >= text.length && settled >= from + block.length) return text
        val end = wordEnd(text, upTo)
        val cut = if (end < text.length) text.subSequence(0, end) else text
        val fadesFrom = block.before(settled - from).coerceAtMost(end)
        if (fadesFrom >= end) return cut
        return AnnotatedString.Builder(cut).apply {
            // From the start of the word the fading part begins in.
            var start = fadesFrom
            if (!cut[start].isWhitespace()) while (start > 0 && !cut[start - 1].isWhitespace()) start--
            var i = start
            while (i < end) {
                if (cut[i].isWhitespace()) { i++; continue }
                var j = i
                while (j < end && !cut[j].isWhitespace()) j++
                val opacity = opacity(from + block.countAt(i))
                if (opacity < 1f) addStyle(SpanStyle(color = ink.copy(alpha = ink.alpha * opacity)), i, j)
                i = j
            }
        }.toAnnotatedString()
    }

    companion object {
        // How far behind the changes the reveal runs at first, and the bounds of what it learns (milliseconds).
        const val LEAD_FIRST = 300f
        const val LEAD_SHORTEST = 120f
        const val LEAD_LONGEST = 600f
        // How quickly the speed eases to a new one (time constant, milliseconds), and the slowest it goes while words are left (40 characters a second).
        const val SPEED_EASE_MILLIS = 300f
        const val SLOWEST = 0.04f
        // The held height's spring, per millisecond: a line comes in over about 200 ms, its largest step about an eighth of it.
        const val GROW_RATE = 0.02f
        // The fastest the held height grows, in dp a millisecond: about 3 dp a frame at 60 Hz, well above a fast reveal's average growth, so it never
        // falls far behind the words.
        const val FASTEST_GROWTH = 0.2f
        const val FADE_MILLIS = 200L
        const val MOST_BEHIND = 400

        /** [at] carried on to the end of the word it falls inside; a place between words stays. */
        fun wordEnd(text: CharSequence, at: Int): Int {
            var end = at
            while (end in 1 until text.length && !text[end - 1].isWhitespace() && !text[end].isWhitespace()) end++
            return end
        }
    }
}
