package com.natvlabs.messagelink.ui.conversation

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.LinkAnnotation
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import com.natvlabs.messagelink.ui.theme.Mono
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class HermesMarkdownTest {
    private fun blocks(text: String) = HermesMarkdown.blocksOf(text, Color.Black)
    private fun words(text: String) = (blocks(text).single() as MarkdownBlock.Words)

    private fun AnnotatedString.styled(part: String) = spanStyles.filter { substring(it.start, it.end) == part }.map { it.item }
    private fun AnnotatedString.links() = getLinkAnnotations(0, length).map { substring(it.start, it.end) to (it.item as LinkAnnotation.Url).url }

    @Test fun inlineStyles() {
        val text = words("Plain **bold** *italic* ~~gone~~ `code`").text
        assertEquals("Plain bold italic gone code", text.text)
        assertEquals(FontWeight.Bold, text.styled("bold").single().fontWeight)
        assertEquals(FontStyle.Italic, text.styled("italic").single().fontStyle)
        assertEquals(TextDecoration.LineThrough, text.styled("gone").single().textDecoration)
        assertEquals(Mono, text.styled("code").single().fontFamily)
    }

    @Test fun oneTildeIsATilde() = assertEquals("about ~5 minutes~", words("about ~5 minutes~").text.text)

    @Test fun headingIsBoldBodyText() {
        val heading = blocks("## Summary\n\nWords").first() as MarkdownBlock.Words
        assertEquals("Summary", heading.text.text)
        assertEquals(MarkdownBlock.Kind.Text, heading.kind)
        assertEquals(FontWeight.Bold, heading.text.styled("Summary").single().fontWeight)
        assertTrue(heading.text.spanStyles.all { it.item.fontSize == androidx.compose.ui.unit.TextUnit.Unspecified })
    }

    @Test fun fencedCodeKeepsItsLines() {
        val code = words("```kotlin\nval a = 1\n    indented **not bold**\n```")
        assertEquals(MarkdownBlock.Kind.Code, code.kind)
        assertEquals("val a = 1\n    indented **not bold**", code.text.text)
    }

    @Test fun anOpenFenceIsCodeToTheEnd() {
        val parts = blocks("Here:\n\n```\nfun main() {\n  println(1)")
        assertEquals(2, parts.size)
        val code = parts[1] as MarkdownBlock.Words
        assertEquals(MarkdownBlock.Kind.Code, code.kind)
        assertEquals("fun main() {\n  println(1)", code.text.text)
    }

    @Test fun halfWrittenBoldShowsAsTyped() = assertEquals("Now **bol", words("Now **bol").text.text)

    @Test fun lists() {
        val bullets = blocks("- one\n- two\n  - deeper").single() as MarkdownBlock.Items
        assertTrue(bullets.tight)
        assertEquals(listOf("•", "•"), bullets.items.map { it.marker })
        val nested = bullets.items[1].blocks[1] as MarkdownBlock.Items
        assertEquals("◦", nested.items.single().marker)
        val numbered = blocks("3. three\n4. four").single() as MarkdownBlock.Items
        assertEquals(listOf("3.", "4."), numbered.items.map { it.marker })
        assertEquals("four", (numbered.items[1].blocks.single() as MarkdownBlock.Words).text.text)
    }

    @Test fun tasks() {
        val tasks = blocks("- [x] done\n- [ ] still to do\n- plain").single() as MarkdownBlock.Items
        assertEquals(listOf("☑", "☐", "•"), tasks.items.map { it.marker })
        assertEquals("still to do", (tasks.items[1].blocks.single() as MarkdownBlock.Words).text.text)
    }

    @Test fun quote() {
        val quote = blocks("> quoted *words*").single() as MarkdownBlock.Quote
        assertEquals("quoted words", (quote.blocks.single() as MarkdownBlock.Words).text.text)
    }

    @Test fun linksWrittenAndBare() {
        val text = words("See [the docs](https://example.com/docs) or www.example.org/x and [run](javascript:alert(1))").text
        assertEquals("See the docs or www.example.org/x and run", text.text)
        assertEquals(listOf("the docs" to "https://example.com/docs", "www.example.org/x" to "https://www.example.org/x"), text.links())
    }

    @Test fun rawHtmlStaysLiteral() {
        assertEquals("a <b>bold</b> & <a href=\"https://x.com\">x</a>", words("a <b>bold</b> & <a href=\"https://x.com\">x</a>").text.text)
        assertEquals(emptyList<Any>(), words("<a href=\"https://x.com\">x</a> y").text.links())
        assertEquals("<div>\nhi\n</div>", words("<div>\nhi\n</div>").text.text)
    }

    @Test fun imagesAreNotLoaded() {
        assertEquals("Image: a chart", words("Image: ![a chart](https://example.com/c.png)").text.text)
        assertEquals("https://example.com/c.png", words("![](https://example.com/c.png)").text.text)
    }

    @Test fun lineBreaksAreKept() = assertEquals("one\ntwo", words("one\ntwo").text.text)

    @Test fun tableAsAGrid() {
        val table = words("| Name | Size |\n|:--|--:|\n| a | 1 |\n| **longer** | 200 |")
        assertEquals(MarkdownBlock.Kind.Table, table.kind)
        assertEquals(
            "Name   | Size\n" +
            "-------+-----\n" +
            "a      |    1\n" +
            "longer |  200",
            table.text.text,
        )
    }

    @Test fun aRowOnlyJustBegunShowsNothing() {
        // A reply streaming in stops at a new row's first pipe: read on its own it is a paragraph, a taller line than the row it becomes.
        val table = words("| Name |\n|:--|\n| a |\n|")
        assertEquals(MarkdownBlock.Kind.Table, table.kind)
        assertEquals("Name\n----\na", table.text.text)
    }

    @Test fun lengthCountsShownCharacters() {
        val parts = blocks("# Hi\n\n- a\n- bc\n\n---\n\n> d")
        assertEquals(2 + 1 + 2 + 1, HermesMarkdown.lengthOf(parts))
    }
}
