package com.natvlabs.messagelink.ui.conversation

import androidx.compose.foundation.text.input.InputTransformation
import androidx.compose.foundation.text.input.TextFieldBuffer
import androidx.compose.ui.text.TextRange

/** The PC composer's table and boundaries (EmoticonReplacement.cs), so a message reads the same whichever device typed it. */
internal object Emoticons {
    data class Replaced(val start: Int, val end: Int, val emoji: String, val caret: Int)

    private class Rule(val text: String, val emoji: String, val needsSpaceAfter: Boolean = false)

    // :D and :P wait for the next space, since a word can go on from those letters.
    private val rules = listOf(
        Rule(":-)", "🙂"), Rule(":)", "🙂"), Rule(":-(", "🙁"), Rule(":(", "🙁"),
        Rule(";-)", "😉"), Rule(";)", "😉"), Rule(":-D", "😃", true), Rule(":D", "😃", true),
        Rule(":-P", "😛", true), Rule(":P", "😛", true), Rule(":-p", "😛", true), Rule(":p", "😛", true),
        Rule("<3", "❤️"),
    )

    fun atCaret(text: CharSequence, caret: Int): Replaced? {
        if (caret < 0 || caret > text.length) return null
        for (rule in rules) {
            val end = if (rule.needsSpaceAfter) { if (caret > 0 && text[caret - 1].isWhitespace()) caret - 1 else continue } else caret
            val start = end - rule.text.length
            if (start < 0 || !text.regionMatches(start, rule.text, 0, rule.text.length)) continue
            // Not inside a word, a link or a time.
            if (start > 0 && !text[start - 1].isWhitespace() && text[start - 1] !in "([{>—") continue
            return Replaced(start, end, rule.emoji, start + rule.emoji.length + (caret - end))
        }
        return null
    }
}

/**
 * Turns an emoticon into its emoji as it is typed. Only what grew by one character, so a paste, or a backspace that leaves `:)` behind, keeps its words.
 * Words put in by the app (a draft, words given back) do not pass through here.
 */
internal object EmoticonInput : InputTransformation {
    override fun TextFieldBuffer.transformInput() {
        if (hasSelection || length != originalText.length + 1) return
        val replaced = Emoticons.atCaret(asCharSequence(), selection.start) ?: return
        replace(replaced.start, replaced.end, replaced.emoji)
        selection = TextRange(replaced.caret)
    }
}
