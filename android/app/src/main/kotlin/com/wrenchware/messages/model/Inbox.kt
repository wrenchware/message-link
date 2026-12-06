package com.wrenchware.messages.model

import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneId

// The shapes the phone draws from, filled by the live inbox (or the sample). They follow the PC's view models in what
// they carry, not in how.

/** In the order every list of services shows them (the side menu, Settings, New chat): Google Messages, Messenger, Google Voice, Instagram, Hermes. */
enum class Service(val title: String) {
    GoogleMessages("Google Messages"),
    Messenger("Messenger"),
    GoogleVoice("Google Voice"),
    Instagram("Instagram"),
    /** Hermes Agent, a thread a profile: it gets only what is typed or sent in its own thread, nothing from other conversations. */
    Hermes("Hermes");

    /** Private reading is a choice only where the service hears of a read or of typing; Hermes hears of neither. */
    val privateReading get() = this != Hermes
    /** Archived on the person's devices only, as neither Instagram nor Hermes archives from here. */
    val archivesHere get() = this == Instagram || this == Hermes
    /**
     * Every read is a request on the real account out of a budget (Instagram's, as the server's HistoryFacts.ReadsCostBudget says): nothing is read ahead
     * of it, and the server builds its rows from its last read of the whole list rather than reading each one again.
     */
    val readsBudgeted get() = this == Instagram
}

/** How a Google Messages text travels. The other services have one route each. */
enum class Route { Rcs, Sms, Unknown }

/** Someone in a conversation. [face] is their picture on the server, null for none (the initial is drawn); [keepAs] is who it is kept under. */
data class Person(val id: String, val name: String, val tint: Int, val face: Face? = null)

/** A face on the server ([picture], read through media.read), kept on the phone under [keepAs] so the last one shows at once next time; [next], tried when it cannot be read. */
data class Face(val keepAs: String, val source: String, val picture: Picture, val next: Face? = null)

enum class LabelColour { Red, Orange, Yellow, Green, Teal, Blue, Purple, Pink }

data class Label(val name: String, val colour: LabelColour)

/**
 * One service a conversation is reached through; a merged conversation has several. [chatId] is the server's conversation behind it (null in the
 * sample), what a send through this member goes to.
 */
data class Member(
    val service: Service, val route: Route? = null, val encrypted: Boolean = false, val chatId: String? = null,
    /** Why it takes no message now, in its provider's words, shown in place of the composer; null takes one. */
    val blocked: String? = null,
    /** The conversation's own name, to tell two members of one merge apart. */
    val title: String? = null,
    /**
     * Who a call reaches, for a conversation with one person: their phone number (Google Messages, Google Voice), their Messenger id or their Instagram
     * username. Private: handed to the app that calls, never logged.
     */
    val phone: String? = null,
    val messengerId: String? = null,
    val instagramName: String? = null,
    /** The account it is on, to tell a person's conversations on two accounts of one service apart (null in the sample). */
    val accountId: String? = null,
    /** [title] is a name given in Message Link on any device (NameRows), which hides whether the service knows the person. */
    val customName: Boolean = false,
)

/** A picture the server holds for a message, read through it when drawn; [key] names it for the phone's cache. */
data class Picture(val key: String, val attachment: com.wrenchware.messages.protocol.MessageAttachment) {
    val isVideo get() = attachment.type == "video" || attachment.mimeType?.startsWith("video/", ignoreCase = true) == true
}

enum class CallKind { Missed, Voicemail, Answered }

sealed interface Body {
    data class Text(val text: String) : Body
    /** [art] paints the sample's stand-in; a [picture] from the server is drawn in its place. [video]: the picture is a clip's still, and the clip plays in the viewer. */
    data class Photo(val art: Int, val caption: String? = null, val aspect: Float = 4f / 3f, val picture: Picture? = null, val video: Boolean = false) : Body
    /**
     * [url]: where the link leads, opened on a tap. [site]: its host, named on the card's last line. [description]: the page's words about itself, only when
     * they add to the [title] (SharedLinks.description). [aspect]: its picture's width over height, when known. [video]: the link is a clip, and its picture
     * carries a play button.
     */
    data class Link(
        val text: String, val title: String, val site: String, val art: Int, val picture: Picture? = null, val url: String? = null,
        val description: String? = null, val aspect: Float? = null, val video: Boolean = false,
        /** What the service's button on the card says ("View listing"), in its words. */
        val action: String? = null,
    ) : Body
    /** [media]: a voicemail's recording, read from the server when its card comes on screen (Playbacks.prepare). */
    data class Call(val kind: CallKind, val detail: String, val transcript: String? = null, val media: Picture? = null) : Body
    /**
     * A recording. [seconds] 0: the message gave no length (Google Messages never does), and it is read from the recording when the message is shown
     * (Playbacks.prepare). [label] is what a preview calls it: "Voice message", the name a service gave it when that is words, or "Audio"
     * (DraftRows.audioLabel).
     */
    data class VoiceNote(val seconds: Int, val media: Picture? = null, val label: String = "Voice message") : Body
    data class Code(val text: String, val code: String) : Body
    /**
     * A file that is not a picture, a clip or a recording: its name and size, opened in another app from [media], read from the server when tapped.
     * [deleted] when it was deleted from the server's file store: its name stays, and there is nothing to open.
     */
    data class File(val name: String, val size: Long?, val text: String? = null, val media: Picture? = null, val deleted: Boolean = false) : Body
}

/**
 * A file picked to send: its name (private, never logged), type and bytes. A picture's [width] and [height] (read when
 * picked) give its row its shape before the server's copy says it. [voiceSeconds]: a voice message recorded here, sent as
 * one (UploadRef.IsVoiceNote) with its length.
 */
class OutgoingFile(val name: String, val mimeType: String, val bytes: ByteArray, val width: Int? = null, val height: Int? = null, val voiceSeconds: Double? = null,
    val thumbnail: ByteArray? = null,
    /** How many bytes it has: [bytes]' own count, unless they are kept on the phone's shelf and read only when needed (a refused Send later's file). */
    val length: Long = bytes.size.toLong()) {
    val isPicture get() = mimeType.startsWith("image/")
    val isVideo get() = mimeType.startsWith("video/")
    val isVoiceNote get() = voiceSeconds != null
}

/** A recording to play and measure: a file on the phone, or a scheduled message's bytes in memory, never written to the phone while it is not sent. */
sealed interface Recording {
    class OnPhone(val file: java.io.File) : Recording
    class InMemory(val bytes: ByteArray) : Recording
}

/** [Unknown]: the answer was lost after the message left, so it may or may not have gone; it is never sent again by itself. */
enum class Status { Sending, Sent, Delivered, Read, Failed, Unknown, Unconfirmed }

/**
 * Where a message kept for later stands: waiting for its time; [Scheduling], asked of the server and not answered yet; [Sending], on its way (nothing takes it
 * back); [Unconfirmed], the server never said whether it kept it (Cancel closes it for good, Try again asks under the same operation, so it is made once);
 * or not sent at its time, for the reason named (ScheduledSendReason): it waits for Send now, Edit or Cancel.
 */
enum class Scheduled { Waiting, Scheduling, Sending, Unconfirmed, NotSentClosed, NotSentOffline, NotSentRefused, NotSentLate, NotSentAccount, NotSentRestored, NotSent }

/** One reaction on a message: [person] is null for this account's own. */
data class ReactionBy(val emoji: String, val person: Person?)

data class Message(
    val id: String,
    val outgoing: Boolean,
    val sender: Person?,
    val service: Service,
    val route: Route?,
    val body: Body,
    /** When it was sent or came, as the server said: the instant, which orders conversations (InboxOrder) the same in every zone and across a clock change. */
    val at: Instant,
    val reactions: List<String> = emptyList(),
    val replyTo: String? = null,
    val status: Status? = null,
    val edited: Boolean = false,
    /** Set while the message waits to be sent later ("Scheduled for 8:00 PM"). */
    val scheduledFor: LocalDateTime? = null,
    val scheduled: Scheduled = Scheduled.Waiting,
    /** A deleted message or a system note: it neither answers a message nor carries a receipt. */
    val note: Boolean = false,
    /** Deleted for everyone: "Message deleted" in gray italics on a bubble quieter than a received one. */
    val deleted: Boolean = false,
    /** A service's words about the conversation ("RCS chat with …"), from no one: a centred line in the thread, not a bubble. */
    val line: Boolean = false,
    /** The server's conversation it is in (a merge's member), which a reply to it goes through; null in the sample. */
    val chatId: String? = null,
    /** What the service said of a sent message's delivery (who has read it, how many have it), for its Info sheet; null when nothing was said or in the sample. */
    val delivery: com.wrenchware.messages.protocol.MessageDelivery? = null,
    /** The service's id when [id] is the stable row id of a send shown before its receipt. Used to deduplicate search results. */
    val sourceId: String? = null,
    /** In a group, the people for whom this is the newest message they have read: their faces sit under it, at the thread's right edge. */
    val readBy: List<Person> = emptyList(),
    /** Who made each of [reactions], as the server named them, for the sheet a tap on them opens. */
    val reactedBy: List<ReactionBy> = emptyList(),
    /** On a [line]: a button it carries, as its service's app draws one ("View buyer profile"), and the https address it opens. */
    val lineAction: Pair<String, String>? = null,
    /** On a message: a link under it to answer in the service's own app ("Answer in Messenger"), and the https address it opens. */
    val answer: Pair<String, String>? = null,
    /** A command Hermes holds for approval (protocol 32): drawn as a card with Approve and Deny while Hermes waits, in place of a bubble. */
    val approval: com.wrenchware.messages.protocol.AgentApproval? = null,
    /** A send from this phone that certainly did not go: Not sent under it, with why and what can be done, the only place it is reported. */
    val notSent: NotSent? = null,
    /** On a message kept to send later: the photos and files still to go with it, each drawn as its own message, its words ([body]) after them. */
    val scheduledFiles: List<Message> = emptyList(),
    /**
     * The phone's zone when it was made, which [time] reads [at] in. Part of the message, so one mapped again after the zone changed is not equal to the
     * row already drawn, which the live inbox would otherwise keep with the old zone's time.
     */
    val zone: ZoneId = ZoneId.systemDefault(),
) {
    /** [at] on the phone's clock, for showing it. Worked out once, as the thread and the list read it at every draw. */
    val time: LocalDateTime = LocalDateTime.ofInstant(at, zone)
}

/**
 * Why a send from this phone was not sent, in its service's words when it gave any, and what its row offers: [canRetry], sending the same thing again from
 * there (never for one whose outcome is unknown, which is not this); [canEdit], its words back in the draft (words alone, not a file). [sendId]: the send
 * its actions name, which an album's other tiles share with its first; [album]: photos sent as one message, drawn as one collage with one row of actions.
 */
data class NotSent(val reason: String?, val canRetry: Boolean, val canEdit: Boolean, val sendId: String, val album: Boolean = false)

/**
 * The server's record of a send made on another device, or before this phone's app last started, that its service refused or that may not have gone:
 * drawn as a banner above the message box until dismissed (for every device). No words: where, when, and how it ended.
 */
data class SendNote(val operationId: String, val at: java.time.Instant, val refused: Boolean, val scheduled: Boolean)

/**
 * The message a draft answers, kept with the draft as the PC keeps it (SavedDraft's ReplyId and ReplyPreview), so a reply chosen on one device opens with
 * the draft on the other: its id as the thread shows it, one line of it for when it is not loaded, and the conversation it is in when known.
 */
data class DraftReply(val messageId: String, val preview: String?, val chatId: String? = null)

/**
 * A message being edited: its id and words as they were, what the box held until the edit ends, and where saving it stands ([finished]: nothing more to do
 * but put the box back). [setAsideVia]: the conversation of a merge the set-aside words go through, when what put them there named one (a Send later taken back).
 */
data class MessageEdit(val messageId: String, val original: String, val setAside: String, val setAsideReply: DraftReply?, val saving: Boolean = false, val finished: Boolean = false,
    val setAsideVia: String? = null)

data class Chat(
    val id: String,
    val title: String,
    val people: List<Person>,
    val members: List<Member>,
    val group: Boolean = false,
    /** A group's own picture, drawn in place of its members' faces when it can be read (as on the PC); null for none. */
    val picture: Face? = null,
    /**
     * A merge's numbers that take no message: Voice call records, kept out of [members] because nothing can be sent through them, but the person can still be
     * called on them. Each number once, none that a member already has.
     */
    val callOnly: List<Member> = emptyList(),
    /** The id a photo chosen for it is filed under (AvatarRows): a person's ("contact:") or the conversation's ("chat:"); null in the sample. */
    val photoId: String? = null,
    /** A photo was chosen for it, on this phone or another device. */
    val customPhoto: Boolean = false,
    /** The id a name given to it is filed under (NameRows); null where none can be given: a merge, the sample. */
    val nameId: String? = null,
    /** A name was given to it, on this phone or another device. */
    val customName: Boolean = false,
    val labels: List<Label> = emptyList(),
    val pinned: Boolean = false,
    val muted: Boolean = false,
    val snoozed: Boolean = false,
    /** When Remind me later ends, while it holds: what this phone's reminder is set for. */
    val snoozedUntil: java.time.Instant? = null,
    val archived: Boolean = false,
    val unread: Int = 0,
    /** Marked unread by the person (on any device), which a read or Mark as read takes off; its count shows as 1 when nothing else is unread. */
    val markedUnread: Boolean = false,
    val draft: String? = null,
    /** The message the draft answers; it may hold no words yet, and then the list shows no draft (as on the PC). */
    val draftReply: DraftReply? = null,
    /** Who is typing, the first of them the one the open thread's typing bubble shows; empty when nobody is. */
    val typing: List<Person> = emptyList(),
    val messages: List<Message>,
    /** Everyone's name in a group, this account's among them, as the service gives them: a sender who shares a first name with any is named in full (RowSummary). */
    val memberNames: List<String> = emptyList(),
    val spam: Boolean = false,
    /** Where it sits among the pinned conversations, as the person ordered them; lower first. */
    val pinRank: Int = Int.MAX_VALUE,
    /** Whether a swipe can archive it from the phone: a merged conversation's archive is a shared row. */
    val canArchive: Boolean = true,
    /** Whether it can be merged with another conversation (one person, not spam, not merged already: the PC's CanMerge); false in the sample. */
    val canMerge: Boolean = false,
    /**
     * Ids in [messages] the open thread leaves out for now (ThreadCopy.draw): newer than the copy it draws (the list's newest line, a pushed message),
     * they come at the bottom with the page that brings what came before them. The row still shows them.
     */
    val threadLeavesOut: Set<String> = emptySet(),
    /**
     * The messages hold its newest page from the server, and [olderAvailable] says whether more lie behind it. Always true in the sample. Not loaded, its
     * open thread draws none of the server's yet (ThreadCopy.thread) and shows that it is loading.
     */
    val loaded: Boolean = true,
    /** Its messages are the server's, read since it was opened (not only the copy kept on the phone). */
    val fresh: Boolean = true,
    /** Its page was asked for and did not come while connected: the thread says it couldn't load, with Try again. */
    val loadFailed: Boolean = false,
    val olderAvailable: Boolean = false,
    /** A merged conversation's "Always send with": the member conversation it is pinned to, or null. */
    val pinnedRoute: String? = null,
    /** A merged conversation's route when nothing else says (MergedRoute): which member, why, and the messages around it; null for one conversation. */
    val route: com.wrenchware.messages.live.MergedRoute? = null,
    /** A merged conversation's [route] is the previews' guess, not one to send by until its look-back ends (RouteLooks); null when it stands. */
    val routeWait: RouteWait? = null,
    /** When [pinnedRoute] was set: pinning again is a new pin, whose one-time reminder on Send asks again (RouteConfirmation). */
    val pinnedAt: java.time.Instant? = null,
    /** All provider conversations shown here, including Voice call records which are history but never send routes. */
    val sourceChatIds: List<String> = emptyList(),
    /** Counterpart names and service-supplied numbers, including members hidden behind a merge's chosen title. Never logged. */
    val searchNames: List<String> = emptyList(),
    val searchPhones: List<String> = emptyList(),
    /**
     * A Google Voice call record of a call answered, made or not picked up: no row or unread of its own, only found by searching (the PC's
     * IsQuietCall). A missed call and a voicemail are not.
     */
    val quietCall: Boolean = false,
    /**
     * What [typing] is doing instead of typing, where the service says (Hermes: "Using terminal: date -u"); null for plain typing. Never drawn: the app shows
     * the dots and "typing…" as for any service. A new step counts as new typing, which opens the typing bubble again below what came.
     */
    val typingStatus: String? = null,
    /**
     * When the conversation list last saw activity in it, as the server's list gives it (a merge's, as the PC's MergedConversations words its row): the
     * time its row shows (RowSummary). Null when the list gives none, and in a conversation the list does not hold yet.
     */
    val lastActivity: Instant? = null,
    /** A Hermes thread's repeating prompts, as the server keeps them, earliest in the day first; empty anywhere else. */
    val repeats: List<com.wrenchware.messages.live.RepeatRow> = emptyList(),
    /** Sends the server holds as not sent or unsure that this phone's rows don't already show: the banner above the message box. */
    val sendNotes: List<SendNote> = emptyList(),
) {
    val merged get() = id.startsWith("merged:") || members.size > 1
    /** A Hermes profile's thread: never merged, so its one member says. */
    val hermes get() = members.singleOrNull()?.service == Service.Hermes
    val encrypted get() = members.all { it.encrypted }
    /**
     * When the newest message came, which places it in the list (InboxOrder); null with nothing in it yet (a conversation New chat just opened, a Hermes
     * thread nothing was said in). A message kept for later and a send of this phone's that did not go never count: the PC's list goes by the server's
     * time, which neither moves (inbox-order-cases.json).
     */
    val activity: Instant? get() = newest?.at
    /**
     * The newest message by its instant, whatever order [messages] holds them in: this phone's sends follow the server's messages, so a Not sent row stays
     * after a reply that came later. Of two at the same instant, the later in [messages], which the thread orders by the service's own order after the time.
     * One kept for later and a send that did not go never count. It places the row ([activity]) and gives its line and time (RowSummary). Worked out once
     * for each Chat, as the list reads it at every comparison.
     */
    val newest: Message? by lazy(LazyThreadSafetyMode.PUBLICATION) {
        messages.fold(null as Message?) { best, it -> if (it.scheduledFor == null && it.notSent == null && (best == null || !it.at.isBefore(best.at))) it else best }
    }
    val services get() = members.map { it.service }.distinct()
    /** The member a message goes through when nothing else says: a merge's [route], else its first (one conversation's only) member. A merge's may be only
     * a guess while [routeWait]: it orders call buttons and the like, but a send goes by [sendRoute]. */
    val automaticRoute: Member get() = route?.let { r -> members.firstOrNull { it.chatId == r.chatId } } ?: members.first()
    /** The member a message is sent through when nothing else says: [automaticRoute], or none while a merge's route waits on its look-back. */
    val sendRoute: Member? get() = automaticRoute.takeIf { routeWait == null }
}

/** What a merged conversation's route waits on before it is one to send by (Chat.routeWait). */
enum class RouteWait {
    /** Its look-back through the older pages is under way: no route yet, unless the person picks one. */
    Looking,
    /** The look-back could not tell where the person last wrote: the person picks in Send using. */
    Unchecked,
}

/**
 * A starred message, as the PC's Saved Messages keeps it (SavedMessages.cs): the conversation it was saved from ([chatId], a merge's member, under the
 * name it had then) and the message as it was then. [key] names it for Unstar.
 */
data class SavedItem(val key: String, val chatId: String, val title: String, val message: Message, val savedAt: java.time.Instant)

/**
 * Every saved message, newest saved first, and the messages they are as "conversation\nmessage" (both as the thread shows them; the sample's conversation
 * is the list's), for Star or Unstar.
 */
data class SavedList(val items: List<SavedItem> = emptyList(), val ids: Set<String> = emptySet()) {
    fun has(listId: String, message: Message) = idOf(listId, message) in ids

    companion object {
        fun idOf(listId: String, message: Message) = "${message.chatId ?: listId}\n${message.id}"
    }
}

/** The PC's views (its View menu): the conversations a list shows. Its Services filter narrows any of them. */
sealed interface InboxView {
    data object All : InboxView
    data object Unread : InboxView
    data object Voicemail : InboxView
    /** Conversations with a reminder set (the PC's Remind me later; Gmail's Snoozed). */
    data object Reminders : InboxView
    /** Conversations with a message waiting to send later. */
    data object Scheduled : InboxView
    data object Drafts : InboxView
    data object Saved : InboxView
    data object Archive : InboxView
    data object Spam : InboxView
    data class OfLabel(val label: Label) : InboxView
}

/**
 * The services the drawer offers. Hermes only once a Hermes thread exists, which needs a profile set up on the server's page: a server that runs
 * Hermes with no profile shows none, so someone who never uses Hermes never sees it. Kept while it is the chosen filter.
 */
fun servicesShown(chats: List<Chat>, chosen: Service?): List<Service> =
    Service.entries.filter { it != Service.Hermes || chats.any { chat -> chat.hermes } || chosen == Service.Hermes }
