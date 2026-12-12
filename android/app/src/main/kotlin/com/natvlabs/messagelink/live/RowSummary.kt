package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.ui.common.messageWords
import com.natvlabs.messagelink.ui.common.viewWords
import java.time.Instant

/**
 * What a conversation row's second line says, and the time beside it: someone typing, else a draft, else the newest message ([Chat.newest]). The time is
 * the conversation list's ([Chat.lastActivity]), as on the PC: the server reads the list and each conversation's messages apart, so the list can name
 * newer activity before the message is read. The PC's RowSummary, held to the same table of cases
 * (tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json, RowSummaryTest). The Voicemail and Scheduled views' own words for a message line are
 * the phone's own ([viewWords]).
 */
object RowSummary {
    enum class Kind { Typing, Draft, Message }

    /** The line's [kind] and [words], [newest], the message a message line words, and the row's [time]; null when the list gives it none. */
    data class Line(val kind: Kind, val words: String, val newest: Message?, val time: Instant?)

    // Google's reaction previews look like: 😂 to " Unfortunate looking ".
    private val reaction = Regex("^(\\S{1,16}) to [\"“]\\s*(.*?)\\s*[\"”]$")

    fun of(chat: Chat, view: InboxView = InboxView.All): Line {
        val newest = chat.newest
        return when {
            chat.typing.isNotEmpty() -> Line(Kind.Typing, typing(chat.typing.map { it.name }, chat.group), newest, chat.lastActivity)
            chat.draft != null -> Line(Kind.Draft, chat.draft, newest, chat.lastActivity)
            else -> Line(Kind.Message, chat.viewWords(view) ?: newest?.let { words(it, chat.group, chat.memberNames) }.orEmpty(), newest, chat.lastActivity)
        }
    }

    /**
     * Who is typing, as the PC's ListTyping words it: "typing…" with one other person; in a group "Sam is typing…", "Sam and Alex are typing…" or
     * "3 people are typing…". First names only, as the row is narrow; a name with none is "Someone".
     */
    private fun typing(names: List<String>, group: Boolean): String = when {
        !group || names.isEmpty() -> "typing…"
        names.size == 1 -> "${typerName(names[0])} is typing…"
        names.size == 2 -> "${typerName(names[0])} and ${typerName(names[1])} are typing…"
        else -> "${names.size} people are typing…"
    }

    private fun typerName(name: String) = firstName(name).ifEmpty { "Someone" }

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
