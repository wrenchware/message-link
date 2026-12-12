package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.TypingParticipant
import com.natvlabs.messagelink.protocol.TypingUpdate
import java.time.Instant

/** What typing notes need of the inbox around them. */
internal interface TypingPort {
    /** The connection open now, null when none: a note goes on it once or not at all, never on a later one. */
    fun openNow(): TypingLine?
    /** Whether typing never goes for [chatId]: its service unknown, Hermes, or read privately (the PC's PrivateReadingGate withholds it). */
    fun withheld(chatId: String): Boolean
    /** Milliseconds that only go forward, for spacing the notes. */
    fun clock(): Long
}

/** One connection, as [TypingPort.openNow] found it open. */
internal interface TypingLine {
    /** The host hears of the person's activity in [chatId], which puts off Messenger's and Instagram's typing stop. */
    suspend fun activity(chatId: String)
    /** "Typing" in [chatId], asked only if [wanted] still holds just before it is handed over. */
    suspend fun typing(chatId: String, wanted: () -> Boolean)
}

/**
 * Typing both ways: who is typing in each conversation as the server's frames say, until each one's moment runs out or their message lands, and the
 * notes the composer sends, as the PC sends them (OutgoingTypingThrottle). Heard and drawn on the inbox's thread; [cleared] may come from any.
 */
internal class Typing(private val port: TypingPort) {
    /** A person typing in [chat], the conversation drawn, as its frame named them. */
    class Typer(val chat: ChatSummary, val who: TypingParticipant)

    /** Who is typing where, as the last frame for each conversation said, until each one's moment runs out. */
    private val typingIn = HashMap<String, List<TypingParticipant>>()
    private val sent = HashMap<String, Long>()
    // The composer's words each conversation of the list last said it held: a note is not sent for words gone meanwhile.
    private val words = java.util.concurrent.ConcurrentHashMap<String, String>()
    @Volatile private var activityNoted = 0L

    /** The host's typing.canSend. It stands across a lost connection: a resumed feed brings no State, and cleared then, typing stopped for good. */
    @Volatile var canSend = false

    /** A typing frame: when to draw its conversation's "typing…" away, if no later frame says so first; null when nobody is typing there now. */
    fun heard(update: TypingUpdate, now: Instant): Instant? {
        // A frame saying they stopped leaves "typing…" a moment, the time their message's row takes to be read: dropped at once, the row's old
        // line would come back between "typing…" and the new message. The message landing ends it sooner ([landed]).
        val participants = update.participants.ifEmpty {
            typingIn[update.chatId].orEmpty().filter { it.expiresAt.isAfter(now) }
                .map { it.copy(expiresAt = minOf(it.expiresAt, now.plusMillis(LINGER_MS))) }
        }
        if (participants.isEmpty()) typingIn.remove(update.chatId) else typingIn[update.chatId] = participants
        return participants.minOfOrNull { it.expiresAt }
    }

    /**
     * A message from someone typing in [chatId] has landed ([arrived]: its copy, or the row's newest when the conversation is not held): their "typing…"
     * goes in the same drawing as the message's line. Left to its own frame, it would hide the new line until it ran out, or (stopped first) let
     * the old line back for a moment. Without a sender to go by, everyone typing there goes: the next frame brings back anyone still at it.
     */
    fun landed(chatId: String, arrived: List<ChatMessage>) {
        val typers = typingIn[chatId] ?: return
        val incoming = arrived.filter { !it.isOutgoing }
        if (incoming.isEmpty()) return
        val senders = incoming.mapNotNull { it.senderId.takeIf(String::isNotEmpty) }.toSet()
        val left = if (senders.isEmpty()) emptyList() else typers.filter { it.userId !in senders }
        if (left.isEmpty()) typingIn.remove(chatId) else typingIn[chatId] = left
    }

    /** Everyone typing in any of [chats] while their moment lasts, each person once, in the order of [chats]. */
    fun shown(chats: List<ChatSummary>, now: Instant): List<Typer> =
        chats.flatMap { chat -> typingIn[chat.id].orEmpty().filter { it.expiresAt.isAfter(now) }.map { Typer(chat, it) } }.distinctBy { it.who.userId }

    /**
     * The composer of what the list shows as [id] changed to [text], sending to [chatId]. Typing goes when the words are not empty, at most every five
     * seconds a conversation, and never where [TypingPort.withheld]; it runs out on its own. The host hears of the activity at most every two seconds.
     */
    suspend fun composing(id: String, chatId: String?, text: String) {
        words[id] = text
        // Only on the connection open now, once, and never on a later one: a note queued while away, or asked again on the next connection after its
        // own ended, would tell the contact of typing that had long stopped.
        val on = port.openNow() ?: return
        chatId ?: return
        val now = port.clock()
        if (now - activityNoted > ACTIVITY_SPACING_MS) {
            activityNoted = now
            runCatching { on.activity(chatId) }
        }
        if (text.isBlank() || !canSend || port.withheld(chatId)) return
        if (sent[chatId]?.let { now - it < SPACING_MS } == true) return
        sent[chatId] = now
        // The words may have gone while the activity was told (sent, or cleared): no note for them.
        runCatching { on.typing(chatId) { !words[id].isNullOrBlank() } }
    }

    /** The composer of [id] emptied by the app rather than typed empty (a send, an edit begun): a typing note waiting on its connection sends nothing. */
    fun cleared(id: String) { words[id] = "" }

    companion object {
        /** How long "typing…" stays after a frame says they stopped, unless their message lands first ([landed]). */
        const val LINGER_MS = 1_500L
        const val SPACING_MS = 5_000L
        const val ACTIVITY_SPACING_MS = 2_000L
    }
}
