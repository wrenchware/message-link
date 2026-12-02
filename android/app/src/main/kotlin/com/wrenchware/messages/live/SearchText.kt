package com.wrenchware.messages.live

import com.wrenchware.messages.model.Body
import com.wrenchware.messages.model.Chat
import java.text.Normalizer
import java.util.Locale

/** The PC's word-prefix rule: every word, in any order, ignoring case and accents. */
object SearchText {
    private val marks = Regex("\\p{M}+")
    private val separators = Regex("[^\\p{L}\\p{N}]+")
    fun words(text: String?): List<String> = Normalizer.normalize(text.orEmpty(), Normalizer.Form.NFD)
        .replace(marks, "").lowercase(Locale.ROOT)
        .split(separators).filter { it.length in 1..64 }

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
