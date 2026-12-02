package com.wrenchware.messages.ui.conversation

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
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import com.wrenchware.messages.ui.theme.Mono
import androidx.compose.ui.text.style.LineBreak
import androidx.compose.ui.unit.dp
import com.wrenchware.messages.ui.theme.Grid

/**
 * A Hermes message's words in its bubble: its Markdown drawn ([HermesMarkdown]), and a reply that is still coming in revealed at an even pace rather than in
 * the server's lumps. The server sends the whole reply so far about every 300 ms under the same message; each lump is shown over the next
 * [StreamReveal.PACE_MILLIS], a word at a time, each word fading in. Only words that grow while the bubble is on screen ([live]) move: opening the thread or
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
        reveal.take(text, length)
        while (reveal.moving) withFrameMillis(reveal::advance)
    }
    Column(modifier.padding(horizontal = Grid.bubblePadH, vertical = Grid.bubblePadV), verticalArrangement = Arrangement.spacedBy(BlockGap)) {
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
        if (reveal != null && !reveal.reached(from, at - from)) break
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
                    if (reveal != null && !reveal.reached(itemFrom, itemAt - itemFrom)) break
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
    val shown = if (reveal == null) block.text else reveal.visible(block.text, from, ink)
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
 * How far a growing reply has been revealed, counted in the characters its blocks show ([HermesMarkdown.lengthOf]). Each new lump of words is revealed over
 * [PACE_MILLIS] from when it came, so a reply keeps an even pace while lumps keep coming at about that rate, and catches up faster when they come quicker;
 * it never trails the words that came by more than [MOST_BEHIND] characters. Every character remembers the frame it was reached in, and fades in over
 * [FADE_MILLIS] from it.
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
    private var rate = 0f
    private var lastFrame = -1L
    // The frames that revealed characters and are still fading: up to which character each reached, and when.
    private val reachedUpTo = ArrayList<Int>()
    private val reachedAt = ArrayList<Long>()

    /** Still revealing or fading: frames are wanted. */
    val moving get() = shown < length || reachedAt.isNotEmpty()

    /**
     * The message's words are now [text], showing [newLength] characters. Words that carry on from the last ones are revealed; anything else (an edit, or a
     * different message in the row) is shown at once. The end of a reply trims the trailing space the lumps before it had, and stays as it is.
     */
    fun take(text: String, newLength: Int) {
        val before = words
        words = text
        if (text == before && newLength == length) return
        if (!text.startsWith(before.trimEnd())) {
            length = newLength; shown = newLength.toFloat(); settled = newLength; rate = 0f
            reachedUpTo.clear(); reachedAt.clear()
            return
        }
        if (newLength <= shown) {
            length = newLength; shown = newLength.toFloat(); settled = minOf(settled, newLength)
            return
        }
        // From rest, the clock starts with the next frame rather than counting the time it stood still.
        if (shown >= length) lastFrame = -1L
        length = newLength
        if (length - shown > MOST_BEHIND) {
            shown = (length - MOST_BEHIND).toFloat()
            reachedUpTo += shown.toInt(); reachedAt += now
        }
        rate = (length - shown) / PACE_MILLIS
    }

    /** One frame at [frameMillis]: the reveal moves on, and fades that are done let go. */
    fun advance(frameMillis: Long) {
        now = frameMillis
        val elapsed = if (lastFrame < 0) 0L else frameMillis - lastFrame
        lastFrame = frameMillis
        if (shown < length) {
            val was = shown.toInt()
            shown = minOf(length.toFloat(), shown + rate * elapsed)
            if (shown.toInt() > was) { reachedUpTo += shown.toInt(); reachedAt += frameMillis }
        }
        while (reachedAt.isNotEmpty() && frameMillis - reachedAt[0] >= FADE_MILLIS) {
            settled = maxOf(settled, reachedUpTo.removeAt(0))
            reachedAt.removeAt(0)
        }
    }

    /** How far character [index] has faded in, 0 to 1. */
    fun opacity(index: Int): Float {
        // Read on every path: a graphicsLayer asking this is drawn again only when state it read changes. A list's marker drawn the frame the reveal stands
        // part way into its first character (reached, not yet counted) would read nothing, and its layer would keep that 0 for good: the first bullet
        // would go missing.
        val now = now
        // Something with no characters of its own at the very end (an empty list item) goes with the last character.
        val at = minOf(index, length - 1)
        if (at < settled) return 1f
        for (i in reachedUpTo.indices) if (at < reachedUpTo[i]) return ((now - reachedAt[i]).toFloat() / FADE_MILLIS).coerceIn(0f, 1f)
        return 0f
    }

    /** Whether a block starting at character [from], [size] long, has been reached: one that shows nothing ([MarkdownBlock.Rule]) once the one before is done. */
    fun reached(from: Int, size: Int) = if (size == 0) shown >= from else shown > from

    /**
     * What a block of [text] starting at character [from] shows now: up to the reveal, finished to the end of the word it is in (so a word never breaks
     * across lines half way), with each word still fading drawn in [ink] at its opacity.
     */
    fun visible(text: AnnotatedString, from: Int, ink: Color): AnnotatedString {
        val upTo = shown.toInt() - from
        if (upTo >= text.length && settled >= from + text.length) return text
        val end = wordEnd(text, upTo.coerceIn(0, text.length))
        val cut = if (end < text.length) text.subSequence(0, end) else text
        val fadesFrom = (settled - from).coerceIn(0, end)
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
                val opacity = opacity(from + i)
                if (opacity < 1f) addStyle(SpanStyle(color = ink.copy(alpha = ink.alpha * opacity)), i, j)
                i = j
            }
        }.toAnnotatedString()
    }

    companion object {
        const val PACE_MILLIS = 300f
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
