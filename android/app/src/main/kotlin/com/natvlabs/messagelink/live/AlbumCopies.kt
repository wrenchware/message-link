package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.protocol.MessageAttachment

/** Receipt order, not event or page order, identifies an album's tiles. One copy cannot stand for two receipts. */
internal fun albumCopies(chatId: String, receipts: List<String>, server: List<ChatMessage>, claimed: Set<String>): List<ChatMessage?> {
    val used = claimed.toMutableSet()
    return receipts.map { id ->
        server.firstOrNull { it.chatId == chatId && it.isOutgoing && it.id !in used && (it.id == id || it.pendingId == id) }
            ?.also { used += it.id }
    }
}

/** Until the final lookup the collage stands for all its copies; afterwards only absent photos still need a stand-in. */
internal fun albumWaiting(parts: List<Message>, copies: List<ChatMessage?>, unconfirmed: Boolean): List<Message> =
    if (!unconfirmed) parts else parts.filterIndexed { i, _ -> copies.getOrNull(i) == null }

/** Names prove the order only when each is unique. Two different folders can both supply IMG_0001.jpg; their pixels must come from the service. */
internal fun albumPictureFiles(files: List<OutgoingFile>, photos: List<MessageAttachment>): List<Pair<MessageAttachment, OutgoingFile>> {
    if (files.size != photos.size || files.map { it.name }.distinct().size != files.size) return emptyList()
    if (photos.indices.any { i -> photos[i].id == null || photos[i].type != "img" || photos[i].name != files[i].name }) return emptyList()
    return photos.zip(files)
}
