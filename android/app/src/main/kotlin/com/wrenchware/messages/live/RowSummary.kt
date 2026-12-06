package com.wrenchware.messages.live

import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.InboxView
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.ui.common.messageWords
import com.wrenchware.messages.ui.common.viewWords
import java.time.LocalDateTime

/**
 * What a conversation row's second line says, and the time beside it: someone typing, else a draft, else the newest message ([Chat.newest], the one
 * InboxOrder places the row by). The PC's RowSummary, held to the same table of cases (tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json,
 * RowSummaryTest). The Voicemail and Scheduled views' own words for a message line are the phone's own ([viewWords]).
 */
object RowSummary {
    enum class Kind { Typing, Draft, Message }

    /** The line's [kind] and [words], and [newest], the message its time comes from; null with nothing in the conversation yet. */
    data class Line(val kind: Kind, val words: String, val newest: Message?) {
        val time: LocalDateTime? get() = newest?.time
    }

    private const val TYPING = "typing…"

    // Google's reaction previews look like: 😂 to " Unfortunate looking ".
    private val reaction = Regex("^(\\S{1,16}) to [\"“]\\s*(.*?)\\s*[\"”]$")

    fun of(chat: Chat, view: InboxView = InboxView.All): Line {
        val newest = chat.newest
        return when {
            chat.typing != null -> Line(Kind.Typing, TYPING, newest)
            chat.draft != null -> Line(Kind.Draft, chat.draft, newest)
            else -> Line(Kind.Message, chat.viewWords(view) ?: newest?.let { words(it, chat.group, chat.memberNames) }.orEmpty(), newest)
        }
    }

    /**
     * A message's words after who wrote it ("You: ", and in a group "Sam: "), a reaction reworded ("Sam reacted 👍 to “ok”"). [members]: the group's
     * names ([Chat.memberNames]), so a sender sharing a first name with another member is named in full; none names every sender by first name.
     */
    fun words(message: Message, group: Boolean, members: List<String>): String {
        val text = messageWords(message)
        val sender = if (group && !message.outgoing) sender(message.sender?.name, members) else null
        val match = reaction.matchEntire(text)
        if (match != null && match.groupValues[1].none { it.isLetterOrDigit() }) {
            val who = when {
                message.outgoing -> "You reacted "
                sender != null -> "$sender reacted "
                else -> "Reacted "
            }
            return "$who${match.groupValues[1]} to “${match.groupValues[2]}”"
        }
        return when {
            message.outgoing -> "You: $text"
            sender != null -> "$sender: $text"
            else -> text
        }
    }

    /** The sender's first name, or their whole name when another member shares that first name or the name is a number rather than a word. */
    private fun sender(name: String?, members: List<String>): String? {
        val whole = name?.trim()
        if (whole.isNullOrEmpty()) return null
        if (whole.none { it.isLetter() }) return whole
        val first = firstName(whole)
        val shared = members.any { it.isNotBlank() && !it.trim().equals(whole, ignoreCase = true) && firstName(it).equals(first, ignoreCase = true) }
        return if (shared) whole else first
    }

    private fun firstName(name: String): String = name.trim().split(' ').firstOrNull { it.isNotEmpty() } ?: ""
}
