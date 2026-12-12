package com.natvlabs.messagelink.ui.conversation

import androidx.compose.ui.graphics.Color
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** A Hermes reply as it streams in: with the reveal standing still, the words laid out never take fewer lines as more words come. */
class GrowingReplyTest {
    /** The sample server's "long answer" (SampleHermes.LongReply): headings, lists, a quote, and a table whose widest cells come in its later rows. */
    private val longAnswer = "## Keeping a fern happy indoors\n\nFerns come from shady forest floors, so they want **steady moisture**, soft light and air " +
        "that isn't too dry. Most trouble indoors comes from one of those three being off for a few weeks.\n\n### Light\n\nBright, indirect light is best. " +
        "A north or east window works well; a south or west window is fine if a sheer curtain softens it. Direct afternoon sun scorches the fronds, which " +
        "turn pale and crisp at the tips.\n\n### Water\n\n- Keep the soil evenly damp, like a wrung-out sponge.\n- Water when the top half inch feels dry.\n" +
        "- Never let the pot sit in standing water: the roots rot.\n- Use room-temperature water; cold water shocks the roots.\n\n### Humidity\n\nThis is " +
        "where most indoor ferns struggle. Heated rooms in winter can drop below 30% humidity, and a fern wants 50% or more. A few ways to help:\n\n" +
        "1. Group plants together, so they share the moisture they give off.\n2. Set the pot on a tray of wet pebbles.\n3. Run a small humidifier nearby.\n" +
        "4. Keep it away from radiators and heating vents.\n\n> Misting feels helpful but only raises humidity for a few minutes. A pebble tray or a " +
        "humidifier does far more.\n\n### Feeding\n\nFeed once a month from spring to late summer with a balanced liquid fertilizer at half strength. " +
        "Skip feeding in winter, when growth slows.\n\n| Season | Water | Feed |\n|:--|:--|:--|\n| Spring | Often | Monthly |\n| Summer | Often | Monthly |\n" +
        "| Autumn | Less | None |\n| Winter | Sparingly | None |\n\nIf you'd like, I can set a monthly reminder to feed it, starting next spring."

    /** The sample's lake trail answer, whose table has a right-aligned column and grows wider in its last row. */
    private val lakeTrail = "## Saturday at the lake trail\n\n| Time | Plan |\n|--:|:--|\n| 6:00 | Jordan picks you up |\n| 7:15 | Start at the trailhead |\n" +
        "| 11:00 | Lunch at the lake |\n\n**Bring:**\n\n- Water, 2 liters each\n- A warm layer for the top"

    /** The pieces a model streams: a word's first four characters, then the rest, each with the space or line break before it (SampleHermes.Tokens). */
    private fun tokens(text: String): List<String> = buildList {
        var at = 0
        while (at < text.length) {
            var end = at
            while (end < text.length && text[end].isWhitespace()) end++
            val word = end
            while (end < text.length && !text[end].isWhitespace() && end - word < 4) end++
            add(text.substring(at, end))
            at = end
        }
    }

    /**
     * The lines [text] takes with the reveal standing at [at]: each block and list item it has reached, as [HermesWords] draws them, counted a line per
     * line break (a paragraph's wrapping only adds to that, and words added at its end never undo a line).
     */
    private fun lines(text: String, at: Int): Int = lines(HermesMarkdown.blocksOf(text, Color.Black), 0, StreamReveal(text, at))

    private fun lines(blocks: List<MarkdownBlock>, start: Int, reveal: StreamReveal): Int {
        var at = start
        var count = 0
        for (block in blocks) {
            val from = at
            at += HermesMarkdown.lengthOf(listOf(block))
            if (!reveal.reached(from, rule = block == MarkdownBlock.Rule)) break
            count += when (block) {
                is MarkdownBlock.Words -> reveal.visible(block, from, Color.Black).text.lines().size
                is MarkdownBlock.Quote -> lines(block.blocks, from, reveal)
                is MarkdownBlock.Items -> {
                    var itemAt = from
                    var items = 0
                    for (item in block.items) {
                        val itemFrom = itemAt
                        itemAt += HermesMarkdown.lengthOf(item.blocks)
                        if (!reveal.reached(itemFrom)) break
                        items += maxOf(1, lines(item.blocks, itemFrom, reveal))
                    }
                    items
                }
                MarkdownBlock.Rule -> 1
            }
        }
        return count
    }

    private fun neverShorter(reply: String) {
        val drops = ArrayList<String>()
        for ((before, after) in tokens(reply).runningReduce { so, token -> so + token }.zipWithNext()) {
            val length = HermesMarkdown.lengthOf(HermesMarkdown.blocksOf(before, Color.Black))
            val at = (0..length).firstOrNull { lines(after, it) < lines(before, it) } ?: continue
            drops += "at $at, \"${after.substring(before.length)}\" after \"${before.takeLast(40)}\""
        }
        assertTrue("lines went as words came:\n" + drops.joinToString("\n"), drops.isEmpty())
    }

    @Test fun theLongAnswerNeverLaysOutShorter() = neverShorter(longAnswer)

    @Test fun theLakeTrailTableNeverLaysOutShorter() = neverShorter(lakeTrail)

    @Test fun aWholeTableShowsWholeAtTheEnd() {
        val table = "| Season | Water |\n|:--|:--|\n| Spring | Often |\n| Winter | Sparingly |"
        val block = HermesMarkdown.blocksOf(table, Color.Black).single() as MarkdownBlock.Words
        // The cells' characters and the rule, never the padding.
        assertEquals("SeasonWater".length + 1 + "SpringOften".length + "WinterSparingly".length, block.length)
        assertEquals(block.text, StreamReveal(table, block.length).visible(block, 0, Color.Black))
        assertEquals(4, lines(table, block.length))
        // The heading's words, then its rule as one more, then the next row's first character.
        assertEquals(1, lines(table, "SeasonWater".length))
        assertEquals(2, lines(table, "SeasonWater".length + 1))
        assertEquals(3, lines(table, "SeasonWater".length + 2))
    }
}
