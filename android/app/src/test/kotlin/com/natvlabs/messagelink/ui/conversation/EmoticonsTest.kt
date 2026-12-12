package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.text.input.TextFieldBuffer
import androidx.compose.foundation.text.input.TextFieldState
import androidx.compose.foundation.text.input.delete
import androidx.compose.ui.text.TextRange
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class EmoticonsTest {
    private fun typed(text: String, caret: Int = text.length): Pair<String, Int>? =
        Emoticons.atCaret(text, caret)?.let { text.replaceRange(it.start, it.end, it.emoji) to it.caret }

    @Test fun smileBecomesEmojiAtOnce() = assertEquals("hello 🙂" to 8, typed("hello :)"))

    @Test fun aNoseCounts() = assertEquals("🙁".length, typed(":-(")!!.second)

    @Test fun lettersWaitForTheNextSpace() {
        assertNull(typed(":D"))
        assertEquals("😃 then" to 3, typed(":D then", 3))
    }

    @Test fun afterAnOpeningBracket() = assertEquals("(❤️", typed("(<3")!!.first)

    @Test fun notInsideALinkOrWord() {
        assertNull(typed("https://example.com/:)"))
        assertNull(typed("word:)"))
    }

    @Test fun aCaretOutsideTheTextChangesNothing() {
        assertNull(typed(":)", -1))
        assertNull(typed(":)", 3))
    }

    private fun TextFieldState.input(change: TextFieldBuffer.() -> Unit) = edit { change(); with(EmoticonInput) { transformInput() } }

    @Test fun theLastKeyTurnsItAndTheCursorFollows() {
        val field = TextFieldState("hi :", TextRange(4))
        field.input { append(")") }
        assertEquals("hi 🙂", field.text.toString())
        assertEquals(TextRange(5), field.selection)
    }

    @Test fun aPasteKeepsItsWords() {
        val field = TextFieldState("", TextRange.Zero)
        field.input { append("hi :)") }
        assertEquals("hi :)", field.text.toString())
    }

    @Test fun aBackspaceKeepsItsWords() {
        val field = TextFieldState(":)x", TextRange(3))
        field.input { delete(2, 3) }
        assertEquals(":)", field.text.toString())
    }
}
