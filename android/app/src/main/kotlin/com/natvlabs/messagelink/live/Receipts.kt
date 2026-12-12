package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary

/**
 * What a conversation claims of its messages from what each service says (who a message reached, who read it, where each reader stopped): a sent message's
 * status and the readers' faces in a group. The rule is the table of cases in tests/MessageLink.ContractTests/Fixtures/receipt-cases.json, which the PC's
 * ReceiptRules and MessageRow (ReceiptChecks) and this (ReceiptsTest) are held to. Nothing is inferred beyond what the service says: a reader counts as a
 * delivery, but nothing counts as a reader.
 */
object Receipts {
    /**
     * A sent message's status: still sending and failed first; then Read (one to one, the other person has; a group, every other member has, by name,
     * and only with the member list complete), Delivered, and Sent once the service says it went. A service that says it has no receipts (Google Voice)
     * never shows Read. A state the service did not give shows nothing, and a message taken back says nothing of how far it got.
     */
    fun statusOf(message: ChatMessage, chat: ChatSummary?): Status? {
        if (message.isDeleted) return null
        val state = message.delivery.sendState?.uppercase() ?: ""
        if (state == "PENDING" || state == "SENDING" || state.startsWith("LOCAL_SENDING") || state == "LOCAL_PENDING") return Status.Sending
        if (state.startsWith("FAIL") || "REJECT" in state) return Status.Failed
        if (isRead(message, chat)) return Status.Read
        if (isDelivered(message, chat)) return Status.Delivered
        return if (state == "SUCCESS") Status.Sent else null
    }

    /**
     * Where each reader's face sits in a group, by the server's message id: a conversation whose service marks where each person stopped (Messenger's
     * readMark) keeps those marks, each reader on the newest loaded message marking them, which may be their own; one whose service only says who has
     * read each message puts each reader on the newest loaded message naming them, never their own. This account is no reader; one the conversation no
     * longer lists still read it, as "Someone".
     */
    fun readFacesOf(messages: List<ChatMessage>, chats: Map<String, ChatSummary>): Map<String, List<Person>> {
        val faces = HashMap<String, MutableList<Person>>()
        for ((chatId, inChat) in messages.groupBy { it.chatId }) {
            val chat = chats[chatId]?.takeIf { it.type == "group" && hasReceipts(it) } ?: continue
            val marked = inChat.any { it.delivery.readMark != null }
            val newest = HashMap<String, ChatMessage>()
            for (message in inChat) {
                if (message.isDeleted || message.isHidden) continue
                val readers = when {
                    marked -> message.delivery.readMark.orEmpty()
                    message.type == "system" -> emptyList()
                    else -> message.delivery.seenBy.filter { (id, seen) -> seen == true && id != message.senderId }.keys
                }
                for (id in readers) if (newest[id]?.let { newer(message, it) } != false) newest[id] = message
            }
            for ((id, message) in newest.toSortedMap()) {
                val person = chat.participants.firstOrNull { it.id == id }
                if (person?.isSelf == true || id == chat.accountId) continue
                faces.getOrPut(message.id) { mutableListOf() } +=
                    Person(id, person?.displayName?.ifBlank { null } ?: "Someone", tintOf(id), person?.let { faceOf(chat.id, it.id, it.avatarUrl) })
            }
        }
        return faces
    }

    /**
     * The furthest each sent message has been shown to get (Sending, Sent, Delivered, Read), by the id it is shown under. The same message comes to the
     * phone from four places (its event, the lookups, a page read again at every connection, the list's preview), and a staler copy must never take its
     * words back a step. Not sent and the uncertain words come only before it went, and are shown as they come. The phone's alone: the PC reads one copy.
     */
    class Steps(private val held: Int = 4000) {
        private val furthest = object : LinkedHashMap<String, Status>(64, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, Status>?) = size > held
        }

        /** [status] as shown for the message shown as [id]: never a step behind one shown before from Sent on. */
        fun shown(id: String, status: Status?): Status? {
            if (status == Status.Failed || status == Status.Unknown || status == Status.Unconfirmed) return status
            val was = furthest[id]
            // Held from Sent on: a copy that says nothing after Sending… shows nothing rather than Sending… for good.
            if (was != null && rank(was) >= 1 && rank(was) > rank(status)) return was
            if (status != null) furthest[id] = status
            return status
        }

        private fun rank(of: Status?) = when (of) { Status.Sending -> 0; Status.Sent -> 1; Status.Delivered -> 2; Status.Read -> 3; else -> -1 }
    }

    private fun hasReceipts(chat: ChatSummary?) = chat?.capabilities?.readReceipts != false

    // Neither whoever sent it nor this account counts as a reader.
    private fun isOther(id: String, message: ChatMessage, chat: ChatSummary?) =
        id != message.senderId && chat?.participants?.none { it.isSelf == true && it.id == id } != false

    private fun hasReader(message: ChatMessage, chat: ChatSummary?) = message.delivery.seenBy.any { (id, seen) -> seen == true && isOther(id, message, chat) }

    private fun isRead(message: ChatMessage, chat: ChatSummary?): Boolean {
        if (!message.isOutgoing || message.isDeleted || !hasReceipts(chat)) return false
        if (chat?.type != "group") return message.delivery.seen == true || hasReader(message, chat)
        val people = chat.participants
        if (people.isEmpty() || chat.participantCount > people.size) return false
        var others = 0
        for (person in people) {
            if (person.isSelf == true || person.id == message.senderId) continue
            others++
            if (message.delivery.seenBy[person.id] != true) return false
        }
        return others > 0
    }

    // Delivered to somebody; in a group a reader, or the service's own "seen", says at least that much.
    private fun isDelivered(message: ChatMessage, chat: ChatSummary?): Boolean {
        if (!message.isOutgoing || message.isDeleted) return false
        if ((message.delivery.deliveredParticipantCount ?: 0) > 0) return true
        return hasReceipts(chat) && (message.delivery.seen == true || hasReader(message, chat))
    }

    private fun newer(a: ChatMessage, b: ChatMessage) = a.timestamp.isAfter(b.timestamp) || a.timestamp == b.timestamp && a.id > b.id
}
