package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import java.security.MessageDigest

/**
 * One fingerprint of a run of messages, the same as the server's (src/MessageLink.Protocol/HistoryDigest.cs): a line per message in
 * the ordinal order of the ids, its fields separated by tabs (id, time and edit time in Unix milliseconds, removed, hidden, the reactions as key:person sorted,
 * how many attachments, how long its words are), each line ended by a newline, SHA-256 over the UTF-8, the first 16 bytes in lower-case hex. Never the words.
 */
internal object HistoryDigest {
    fun of(messages: List<ChatMessage>): String {
        val text = StringBuilder()
        for (message in messages.distinctBy { it.id }.sortedWith { a, b -> a.id.compareTo(b.id) }) text.append(line(message)).append('\n')
        val hash = MessageDigest.getInstance("SHA-256").digest(text.toString().toByteArray(Charsets.UTF_8))
        return hash.take(16).joinToString("") { "%02x".format(it) }
    }

    private fun line(message: ChatMessage): String = listOf(
        message.id,
        message.timestamp.toEpochMilli().toString(),
        message.editedAt?.toEpochMilli()?.toString() ?: "",
        if (message.isDeleted) "1" else "0",
        if (message.isHidden) "1" else "0",
        message.reactions.map { it.key + ":" + it.participantId }.sorted().joinToString(","),
        message.attachments.size.toString(),
        (message.text?.length ?: 0).toString(),
    ).joinToString("\t")
}
