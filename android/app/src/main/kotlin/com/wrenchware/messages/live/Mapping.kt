package com.wrenchware.messages.live

import com.wrenchware.messages.model.Body
import com.wrenchware.messages.model.CallKind
import com.wrenchware.messages.model.Member
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.model.Person
import com.wrenchware.messages.model.Face
import com.wrenchware.messages.protocol.MessageAttachment
import com.wrenchware.messages.model.Picture
import com.wrenchware.messages.model.Route
import com.wrenchware.messages.model.Service
import com.wrenchware.messages.model.SharedLinks
import com.wrenchware.messages.model.Status
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatSummary

// How the server's records become what the screens draw (model/Inbox.kt), as the PC's view models read them.

/** The service a conversation belongs to, by its id's scope (ProviderScopes). */
fun serviceOf(chatId: String): Service? = when {
    chatId.startsWith("google-direct:") -> Service.GoogleMessages
    chatId.startsWith("messenger:") -> Service.Messenger
    chatId.startsWith("instagram:") -> Service.Instagram
    chatId.startsWith("gvoice:") -> Service.GoogleVoice
    chatId.startsWith(HERMES) -> Service.Hermes
    else -> null
}

/** Hermes's scope (HermesIds.Scope): its chats are hermes:<profile>, its messages hermes:<profile>:<id>. */
const val HERMES = "hermes:"

fun isHermes(chatId: String?) = chatId?.startsWith(HERMES) == true

/**
 * The private reading word of a service (PrivateReading.cs). Hermes has none of its own: its reads are kept only here, so it is never read privately
 * (SharedView.readsPrivately) and Settings does not offer it.
 */
fun wordOf(service: Service): String = when (service) {
    Service.GoogleMessages -> "google-messages"
    Service.Messenger -> "messenger"
    Service.Instagram -> "instagram"
    Service.GoogleVoice -> "google-voice"
    Service.Hermes -> "hermes"
}

/**
 * The line a Hermes thread draws for a message of its own kind, in place of a bubble: a note of the server's ("Hermes isn't reachable.") as it is, and a
 * prompt a repeat sent as a small "Scheduled:" label, cut to a line's worth (a prompt may run to 2,000 characters). Null for any other message, drawn as
 * usual.
 */
fun hermesLineOf(message: ChatMessage): String? {
    if (!isHermes(message.chatId) || message.isDeleted) return null
    val text = message.text?.trim().orEmpty()
    return when (message.type) {
        "system" -> text.ifEmpty { null }
        "scheduled" -> "Scheduled: " + cut(text.replace(Regex("\\s+"), " "), SCHEDULED_LABEL_MAX)
        else -> null
    }
}

private fun cut(words: String, most: Int) = if (words.length <= most) words else words.take(most - 1).trimEnd() + "…"

private const val SCHEDULED_LABEL_MAX = 120

/** What someone typing is doing instead, as one short line ("Using terminal: date -u"); null for plain typing. */
fun typingLine(typer: com.wrenchware.messages.protocol.TypingParticipant): String? {
    val words = typer.status?.lineSequence()?.map { it.trim() }?.firstOrNull { it.isNotEmpty() } ?: return null
    return cut(words, TYPING_LINE_MAX)
}

private const val TYPING_LINE_MAX = 80

fun routeOf(transport: String?): Route? = when (transport?.uppercase()) {
    "RCS" -> Route.Rcs
    "SMS", "SMS/MMS", "MMS" -> Route.Sms
    else -> null
}

fun memberOf(chat: ChatSummary): Member? {
    val service = serviceOf(chat.id) ?: return null
    val route = if (service == Service.GoogleMessages) routeOf(chat.expectedTransport ?: chat.preview?.transport) ?: Route.Unknown else null
    // The one other person of a conversation with one, for its call buttons: Messenger names people fb:<id> (MessengerModels.Person).
    // Google lists the person of some one-to-one conversations twice, the row its phone never shows without a number (the helper's counterpart rule):
    // asked for exactly one other, such a conversation would have no number, and so no Call or Meet.
    val others = if (chat.isGroup) emptyList() else chat.participants.filter { it.isSelf != true && it.id != chat.accountId }
    val other = others.singleOrNull() ?: others.filter { !it.phone.isNullOrBlank() }.singleOrNull()
    return Member(service, route, encrypted = chat.isEncrypted == true, chatId = chat.id, title = chat.title,
        phone = other?.phone?.takeIf { it.isNotBlank() && (service == Service.GoogleMessages || service == Service.GoogleVoice) },
        messengerId = other?.id?.removePrefix("fb:")?.takeIf { service == Service.Messenger && other.id.startsWith("fb:") && it.all(Char::isDigit) },
        instagramName = other?.username?.takeIf { it.isNotBlank() && service == Service.Instagram },
        accountId = chat.accountId.takeIf { it.isNotBlank() })
}

/** A stable colour for a person without a picture, from their id: the PC's palette has eight. */
fun tintOf(id: String): Int = Math.floorMod(id.hashCode(), 8)

/** Everyone's name in a conversation, the account's own among them (Chat.memberNames). */
fun memberNamesOf(chat: ChatSummary): List<String> = chat.participants.map { it.displayName }

/** The people of a conversation, without the account's own. */
fun peopleOf(chat: ChatSummary): List<Person> {
    val others = chat.participants.filter { it.isSelf != true && it.id != chat.accountId }
    // One person is drawn with the conversation's picture first and their own after it, each tried in turn as the PC tries them
    // (ProviderAvatarReader.AvatarSourceAsync): their own alone, when it cannot be read, leaves a one-to-one Google conversation with its initial. Any
    // conversation that is not a group counts as one person, as the PC judges it: Google lists the person of some one-to-one conversations twice (the
    // server's avatar probe says others=2), and counted by its participants such a conversation would take no picture of its own, the only one Google
    // gives a one-to-one (google-avatar:<chat>).
    val lone = !chat.isGroup || others.size <= 1
    return others.map { Person(it.id, it.displayName.ifBlank { chat.title }, tintOf(it.id), faceOf(chat.id, it.id, if (lone) listOf(chat.avatarUrl, it.avatarUrl) else listOf(it.avatarUrl))) }
        .ifEmpty { listOf(Person(chat.id, chat.title, tintOf(chat.id), faceOf(chat.id, chat.id, chat.avatarUrl))) }
}

/**
 * A group's own picture, which the PC draws before its members' faces (ChatAvatar); null for a conversation [peopleOf] counts as one person, or a group
 * with none. Kept under the conversation as its own person.
 */
fun groupPictureOf(chat: ChatSummary): Face? =
    if (chat.isGroup && chat.participants.count { it.isSelf != true && it.id != chat.accountId } > 1) faceOf(chat.id, chat.id, chat.avatarUrl) else null

/**
 * A face read as the PC reads one (ProviderAvatarReader.AvatarSource): a picture whose source is the avatar, which Google Voice's also carries as its id.
 * Kept under the conversation and person, since Google names the same face differently in every session (the PC keeps them so too).
 */
fun faceOf(chatId: String, personId: String, source: String?): Face? = faceOf(chatId, personId, listOf(source))

/** The same, from [sources] tried in order: one that cannot be read gives way to the next ([Face.next]). */
fun faceOf(chatId: String, personId: String, sources: List<String?>): Face? =
    sources.filterNotNull().filter { it.isNotBlank() }.distinct().foldRight(null as Face?) { source, next ->
        val attachment = MessageAttachment(type = "img", id = source.takeIf { it.startsWith("gvoice-media:") }, sourceUrl = source)
        Face("$chatId\n$personId", source, Picture("avatar:$source", attachment), next)
    }

private val codePattern = Regex("""(?<![\d-])(\d{4,8})(?![\d-])""")

/**
 * What the person writing it is shown as: the server's words, the participant's name, or the conversation's title for a one-to-one. A group's message that
 * names nobody (the list's snippet, which Google and Messenger give without its sender) has no sender rather than the title's first name: "Alex Kim,
 * Sam Kim, …" would put "Alex:" before a snippet that already says "Sam: …", and the row would change to its real sender once the message is read.
 * The PC shows the snippet as it comes too (ChatPreviewText).
 */
fun messageOf(message: ChatMessage, chat: ChatSummary?, displayId: String = message.id, status: Status? = null): Message? {
    if (message.isHidden) return null
    val service = serviceOf(message.chatId) ?: return null
    val nameless = message.senderId.isEmpty() && message.senderName.isNullOrBlank()
    // A line that names its writer without saying who (Google's, when the server has not matched the name itself): the one participant by that name, so
    // the newest message is drawn with their face and colour from the start rather than an initial that gives way to them.
    val senderId = message.senderId.ifEmpty { message.senderName?.takeIf { it.isNotBlank() }?.let { named(chat, it) }.orEmpty() }
    val sender = if (message.isOutgoing || nameless && chat?.isGroup == true) null else {
        val listed = chat?.participants?.firstOrNull { it.id == senderId }
        val name = listed?.displayName?.takeIf { message.senderId.isEmpty() }
            ?: message.senderName?.takeIf { it.isNotBlank() }
            ?: listed?.displayName
            ?: chat?.title ?: "Unknown"
        val id = senderId.ifEmpty { message.chatId }
        Person(id, name, tintOf(id), faceOf(message.chatId, id, listed?.avatarUrl))
    }
    val attachment = message.attachments.firstOrNull()
    val text = message.text?.takeIf { it.isNotBlank() }
    val hermesLine = hermesLineOf(message)
    val body: Body = when {
        hermesLine != null -> Body.Text(hermesLine)
        message.isDeleted -> Body.Text("Message deleted")
        message.callKind == "missed" -> Body.Call(CallKind.Missed, "Missed call")
        message.callKind == "voicemail" -> Body.Call(CallKind.Voicemail, duration(attachment?.durationSeconds), text,
            media = attachment?.takeIf { it.id != null }?.let { Picture(it.id!!, it) })
        attachment?.link != null -> (attachment.name?.takeIf { it.isNotBlank() } ?: attachment.link).let { title ->
            Body.Link(
                text ?: attachment.link, title, SharedLinks.hostOf(attachment.link), 0,
                // A reel shared from Messenger comes as a clip whose still is its picture, drawn as a photo's is.
                picture = attachment.takeIf { (it.type == "img" || it.type == "video") && it.id != null }?.let { Picture(it.id!!, it) },
                url = attachment.link,
                description = SharedLinks.description(title, attachment.description, SharedLinks.hostOf(attachment.link)),
                aspect = if ((attachment.width ?: 0.0) > 0 && (attachment.height ?: 0.0) > 0) (attachment.width!! / attachment.height!!).toFloat() else null,
                video = attachment.play || attachment.type == "video" || SharedLinks.plays(attachment.link),
                action = attachment.actionTitle?.takeIf { it.isNotBlank() },
            )
        }
        // A GIF is a picture whatever type it came as: an encrypted Messenger chat's arrives as a clip marked GifPlayback, which the server lists as a
        // "file" of video/mp4 (MessengerModels.Map); taken as a file it would draw as a file card rather than looping.
        attachment != null && (attachment.type == "img" || attachment.type == "video" || attachment.mimeType?.startsWith("video/") == true || attachment.isGif && attachment.id != null) -> Body.Photo(
            0, attachment.caption ?: text,
            aspect = if ((attachment.width ?: 0.0) > 0 && (attachment.height ?: 0.0) > 0) (attachment.width!! / attachment.height!!).toFloat() else 4f / 3f,
            picture = attachment.id?.let { Picture(it, attachment) },
            // A shared reel or video plays (the PC's Play): the picture is its still. A GIF clip plays in the viewer too, and loops in place.
            video = attachment.type == "video" || attachment.play || attachment.mimeType?.startsWith("video/", ignoreCase = true) == true,
        )
        attachment != null && attachment.type == "audio" ->
            Body.VoiceNote((attachment.durationSeconds ?: 0.0).toInt(), media = attachment.id?.let { Picture(it, attachment) },
                label = DraftRows.audioLabel(attachment.name, attachment.isVoiceNote))
        attachment != null -> Body.File(attachment.name ?: "File", attachment.size, text,
            media = attachment.id?.takeUnless { attachment.isDeleted }?.let { Picture(it, attachment) }, deleted = attachment.isDeleted)
        // Not Hermes: its replies talk about code, and a number in one is no sign-in code.
        service != Service.Hermes && text != null && text.contains("code", ignoreCase = true) && codePattern.containsMatchIn(text) ->
            Body.Code(text, codePattern.find(text)!!.groupValues[1])
        else -> Body.Text(text ?: "")
    }
    return Message(
        id = displayId,
        sourceId = message.id,
        outgoing = message.isOutgoing,
        sender = sender,
        service = service,
        // The list's line says nothing of how the message went (until the server passes it on): drawn in the "unknown" blue it would turn RCS or SMS
        // blue as the real message replaced it, so it takes the way the conversation sends now.
        route = if (service != Service.GoogleMessages) null
            else routeOf(message.transport) ?: if (StandIns.isStandIn(message.id)) routeOf(chat?.expectedTransport) else null,
        body = body,
        at = message.timestamp,
        reactions = message.reactions.map { it.key },
        reactedBy = message.reactions.map { reactionBy(it, message, chat) },
        replyTo = message.replyToId,
        status = status ?: if (message.isOutgoing) statusOf(message, chat) else null,
        edited = message.editedAt != null,
        note = message.isDeleted || message.type == "system" || hermesLine != null,
        deleted = message.isDeleted,
        line = hermesLine != null || !message.isDeleted && message.type == "system" && body is Body.Text,
        lineAction = message.action?.takeIf { message.type == "system" && it.title.isNotBlank() && it.url.startsWith("https://") }?.let { it.title to it.url },
        answer = message.action?.takeIf { message.type != "system" && !message.isDeleted && it.title.isNotBlank() && it.url.startsWith("https://") }?.let { it.title to it.url },
        chatId = message.chatId,
        delivery = message.delivery.takeIf { message.isOutgoing && !message.isDeleted },
        approval = message.approval?.takeIf { message.type == "approval" && isHermes(message.chatId) && !message.isOutgoing },
    )
}

/** Joins a photo's place in its album to the album's id: the second and later photos of one message are drawn under ids of their own. */
const val ALBUM_PART = "\u001Fphoto"

/**
 * A message carrying several photos (a Messenger album) as one message per photo, which the thread draws as one collage (photoRuns), as the PC's
 * PhotoCollage draws one: drawn whole, an album shows its first photo alone. The words, anything it answers and its reactions stay with the first photo,
 * under the message's own id. Anything else comes back as it is.
 */
fun albumOf(message: ChatMessage, shown: Message): List<Message> {
    val first = shown.body as? Body.Photo ?: return listOf(shown)
    val photos = message.attachments
    if (photos.size < 2 || message.isDeleted || photos.any { it.type != "img" || it.id == null || it.link != null }) return listOf(shown)
    return photos.mapIndexed { i, photo ->
        if (i == 0) shown
        else shown.copy(
            id = shown.id + ALBUM_PART + i,
            body = Body.Photo(0, null, aspect = aspectOf(photo), picture = Picture(photo.id!!, photo)),
            reactions = emptyList(), replyTo = null,
        )
    }
}

private fun aspectOf(attachment: MessageAttachment) =
    if ((attachment.width ?: 0.0) > 0 && (attachment.height ?: 0.0) > 0) (attachment.width!! / attachment.height!!).toFloat() else 4f / 3f

/**
 * What the conversation claims of a sent message, by the PC's ReceiptRules and their order (MessageItemViewModel.Stage): still sending and failed first;
 * then Read (one to one, the other person has; a group, every other member has, by name, and only with the member list complete), Delivered, and Sent once
 * the service says it went. A service that says it has no receipts (Google Voice) never shows Read. A state the service did not give shows nothing.
 */
fun statusOf(message: ChatMessage, chat: ChatSummary?): Status? {
    // A message taken back says nothing of how far it got, as on the PC.
    if (message.isDeleted) return null
    val state = message.delivery.sendState?.uppercase() ?: ""
    if (state == "PENDING" || state == "SENDING" || state.startsWith("LOCAL_SENDING") || state == "LOCAL_PENDING") return Status.Sending
    if (state.startsWith("FAIL") || "REJECT" in state) return Status.Failed
    if (isRead(message, chat)) return Status.Read
    if (isDelivered(message, chat)) return Status.Delivered
    return if (state == "SUCCESS") Status.Sent else null
}

// Who made a reaction, as the PC names them (MessageItemViewModel.ReactionChips): this account, someone the conversation lists, whoever wrote the
// message, the one other person of a one-to-one, else Someone.
private fun reactionBy(reaction: com.wrenchware.messages.protocol.MessageReaction, message: ChatMessage, chat: ChatSummary?): com.wrenchware.messages.model.ReactionBy {
    val id = reaction.participantId
    val person = chat?.participants?.firstOrNull { it.id == id }
    if (person?.isSelf == true || id == chat?.accountId) return com.wrenchware.messages.model.ReactionBy(reaction.key, null)
    val name = person?.displayName?.ifBlank { null } ?: message.senderName?.takeIf { id == message.senderId }?.ifBlank { null }
        ?: chat?.takeIf { it.type != "group" }?.title?.ifBlank { null } ?: "Someone"
    return com.wrenchware.messages.model.ReactionBy(reaction.key, Person(id, name, tintOf(id), person?.let { faceOf(chat.id, it.id, it.avatarUrl) }))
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

/**
 * Where each reader's face sits in a group, by the server's message id, as the PC places them (MessageItemViewModel.ReadFaces with
 * ReceiptRules.DeriveReadMarks): a conversation whose service marks where each person stopped (Messenger's readMark) keeps those marks, each reader on
 * the newest loaded message marking them, which may be their own; one whose service only says who has read each message puts each reader on the
 * newest loaded message naming them, never their own. This account is no reader; one the conversation no longer lists still read it, as "Someone".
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

private fun newer(a: ChatMessage, b: ChatMessage) = a.timestamp.isAfter(b.timestamp) || a.timestamp == b.timestamp && a.id > b.id

// The one participant (not this account) [name] belongs to, by their whole name or its first word; null when nobody, or more than one, has it.
private fun named(chat: ChatSummary?, name: String): String? =
    chat?.participants?.filter { it.isSelf != true && (it.displayName == name || it.displayName.substringBefore(' ') == name) }?.singleOrNull()?.id

private fun duration(seconds: Double?): String {
    val whole = (seconds ?: 0.0).toInt().coerceAtLeast(0)
    return "%d:%02d".format(whole / 60, whole % 60)
}

