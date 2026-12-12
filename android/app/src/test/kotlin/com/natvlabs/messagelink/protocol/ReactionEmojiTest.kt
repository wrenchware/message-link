package com.natvlabs.messagelink.protocol

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The same rule as the PC's ReactionKey.IsEmoji (MessageActionChecks): any one emoji, never words, which would reach the other person as a text. */
class ReactionEmojiTest {
    @Test fun oneEmojiIsAReaction() {
        for (emoji in listOf("👍", "❤️", "❤", "🖕", "🖕🏽", "👩‍👩‍👧‍👦", "🏳️‍🌈", "🇺🇸", "1️⃣", "#️⃣", "©️", "🫠")) assertTrue(emoji, isReactionEmoji(emoji))
    }

    @Test fun wordsAreNot() {
        for (text in listOf("", " ", "a", "ok", "1", "#", "👍👍", "👍 ", "lol 😂", "\n", "\u200B", "😀x", "❤".repeat(33))) assertFalse(text, isReactionEmoji(text))
    }

    @Test fun anyEmojiOnlyWhereOffered() {
        val any = MessageActionOptions(addReactions = listOf("👍"), removeReactions = listOf("😂"), anyReaction = true)
        assertTrue(any.canAdd("👍") && any.canAdd("🖕"))
        assertFalse(any.canAdd("😂") || any.canAdd("hello"))
        assertFalse(MessageActionOptions(addReactions = listOf("👍")).canAdd("🖕"))
    }
}
