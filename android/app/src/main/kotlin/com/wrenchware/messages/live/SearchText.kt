package com.wrenchware.messages.live

import com.wrenchware.messages.model.Body
import com.wrenchware.messages.model.Chat
import java.text.Normalizer

/** The PC's word-prefix rule: every word, in any order, ignoring case and accents. */
object SearchText {
    /**
     * The words of [text], as the PC's TextSearchIndex.Words splits them, held to merge-suggestion-cases.json's tokens: accents and every other combining
     * mark dropped, letters and numbers of any plane kept whole, each lowered on its own, and a word's last Σ after a letter lowered to ς. Lowering code
     * point by code point rather than with String.lowercase keeps the phone and this desktop JVM alike: each places a final ς by its own rule.
     */
    fun words(text: String?): List<String> {
        val source = Normalizer.normalize(text.orEmpty(), Normalizer.Form.NFD)
        val words = ArrayList<String>()
        val word = StringBuilder()
        var lettered = false
        var finalSigma = -1
        fun end() {
            if (finalSigma >= 0) word.setCharAt(finalSigma, 'ς')
            if (word.length in 1..64) words += word.toString()
            word.setLength(0); lettered = false; finalSigma = -1
        }
        var at = 0
        while (at < source.length) {
            val point = source.codePointAt(at)
            at += Character.charCount(point)
            when (Character.getType(point).toByte()) {
                Character.NON_SPACING_MARK, Character.COMBINING_SPACING_MARK, Character.ENCLOSING_MARK -> {}
                Character.UPPERCASE_LETTER, Character.LOWERCASE_LETTER, Character.TITLECASE_LETTER, Character.MODIFIER_LETTER, Character.OTHER_LETTER -> {
                    finalSigma = if (point == 0x3A3 && lettered) word.length else -1
                    word.appendCodePoint(Character.toLowerCase(point))
                    lettered = true
                }
                Character.DECIMAL_DIGIT_NUMBER, Character.LETTER_NUMBER, Character.OTHER_NUMBER -> {
                    finalSigma = -1
                    word.appendCodePoint(Character.toLowerCase(point))
                }
                else -> end()
            }
        }
        end()
        return words
    }

    fun matches(query: String, texts: Iterable<String?>): Boolean {
        return Matcher(query).matches(texts)
    }

    fun phoneMatches(query: String, phones: Iterable<String?>): Boolean {
        if (query.none(Char::isDigit) || query.any { it.isLetter() }) return false
        val digits = query.filter(Char::isDigit)
        return digits.length >= 3 && phones.filterNotNull().any { it.filter(Char::isDigit).contains(digits) }
    }

    fun names(chat: Chat, query: String) = Matcher(query).names(chat)

    class Matcher(private val query: String) {
        private val terms = words(query)
        fun matches(texts: Iterable<String?>): Boolean {
            val values = texts.filterNotNull().toList()
            if (terms.isEmpty()) return query.isBlank() || values.any { it.contains(query.trim(), ignoreCase = true) }
            val indexed = values.flatMap(::words)
            return terms.all { term -> indexed.any { it.startsWith(term) } }
        }
        fun names(chat: Chat) = matches(listOf(chat.title) + chat.people.map { it.name } +
            chat.members.flatMap { listOf(it.title, it.instagramName) } + chat.searchNames) || phoneMatches(query, chat.members.map { it.phone } + chat.searchPhones)
    }

    fun text(body: Body): String = when (body) {
        is Body.Text -> body.text
        is Body.Photo -> body.caption.orEmpty()
        is Body.Link -> listOfNotNull(body.text, body.title, body.description, body.site, body.url).joinToString(" ")
        is Body.Call -> listOfNotNull(body.detail, body.transcript).joinToString(" ")
        is Body.Code -> "${body.text} ${body.code}"
        is Body.File -> listOfNotNull(body.name, body.text).joinToString(" ")
        is Body.VoiceNote -> ""
    }
}
