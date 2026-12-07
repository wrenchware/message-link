package com.wrenchware.messages.live

import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.Label
import com.wrenchware.messages.model.LabelColour
import com.wrenchware.messages.model.Member
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.model.NotSent
import com.wrenchware.messages.model.OutgoingFile
import com.wrenchware.messages.model.Person
import com.wrenchware.messages.model.Scheduled
import com.wrenchware.messages.model.SendNote
import com.wrenchware.messages.model.Status
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.MessageAttachment
import com.wrenchware.messages.protocol.ScheduledFile
import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneId

/** A reaction asked for and not yet in the service's copy ([before]: that copy's reactions then), drawn over the copy until it changes. */
internal class Reacting(val emoji: String, val remove: Boolean, val before: List<String>)

/**
 * The conversation rows the list publishes, drawn from one [Snapshot] of everything the phone holds: summaries, the shared view, thread copies, sends on
 * their way, scheduled messages, drafts and typing. Drawing changes nothing it is handed: what LiveInbox must keep from a drawing (the ids messages are
 * shown under, the reactions their copies have caught up with) comes back in [Frame.effects], and LiveInbox settles reads, archives, replies and Send
 * later before it hands a snapshot over. What it remembers itself is how far each sent message has been shown to get (Receipts.Steps). The rules it
 * draws by belong to their own modules and case tables (MergedRow, Receipts, ShownUnread, ConversationPreferences).
 */
internal class RowDrawing {
    /** What the other modules give a row, asked as it is drawn. */
    interface Parts {
        /**
         * The messages of [chats] as their thread copies draw them (ThreadCopy.draw), with the copies of sends on their way taken in (Sends.take).
         * Taking them in is the sends' own business: a send whose copy has come is let go there.
         */
        fun copy(chats: List<ChatSummary>, merge: Boolean): Copy
        /** The sends still on their way, as they stand once [copy] took their copies in. */
        fun pending(): List<PendingSend>
        /** How far back every one of [ids] is read (ThreadCopy.readBackTo): a merge shows only that far. */
        fun readBackTo(ids: List<String>): Instant?
        /** A message as its picture is drawn here (OwnPixels.dressed). */
        fun dressed(message: ChatMessage): ChatMessage
        /** Where merge [merge] sends through, of [routes] (MergedRoute.of), and how long its picker waits on looking further back (RouteLooks). */
        fun route(merge: MergeRow, routes: List<ChatSummary>): MergedRoute?
        fun routeWait(mergeId: String, route: MergedRoute?, members: List<String>): com.wrenchware.messages.model.RouteWait?
        fun draft(id: String, view: SharedView, members: List<String>): ShownDraft
        fun typers(chats: List<ChatSummary>, now: Instant): List<Typing.Typer>
        /** [chat]'s unread as the list shows it, with this phone's reads not yet told (ReadState). */
        fun shown(chat: ChatSummary, view: SharedView): ShownUnread
        fun notes(ids: List<String>, view: SharedView): List<SendNote>
        fun notSent(send: PendingSend): NotSent?
        /** The scheduled messages of [ids] asked for here and not yet in the shared rows (SendLater.drawn). */
        fun scheduled(ids: List<String>, rows: List<ScheduledRow>): List<StandIn>
    }

    /** What [Parts.copy] gives: the thread copy's drawing, and which of its messages are sends' own. */
    class Copy(val drawn: ThreadCopy.Drawn, val matched: OutboxMatches)

    /**
     * Everything one publishing draws from, as it is now. [aliases]: a sent message's id to the id its send was shown under; [blocked]: why a
     * conversation takes no message; [started]: conversations started here, listed before anything is said in them; [reacting]: reactions asked for,
     * by message id.
     */
    class Snapshot(
        val view: SharedView,
        val summaries: Map<String, ChatSummary>,
        val aliases: Map<String, String>,
        val blocked: Map<String, String>,
        val started: Set<String>,
        val reacting: Map<String, Reacting>,
        val now: Instant,
    )

    /** What LiveInbox keeps from a drawing: the ids messages were shown under ([shownAs]), reactions whose copies moved on, and rows dropped as repeats. */
    class Effects {
        val shownAs = HashMap<String, String>()
        val reactionsMoved = HashMap<String, Reacting>()
        /** Each row dropped because its id was already drawn: "send" or "server". */
        val repeated = ArrayList<String>()
    }

    private val steps = Receipts.Steps()

    /** One publishing's drawing: the shared rows as they are now, and what follows from them for the whole list. */
    fun frame(snapshot: Snapshot, parts: Parts): Frame = Frame(snapshot, parts)

    inner class Frame internal constructor(private val snapshot: Snapshot, private val parts: Parts) {
        val view = snapshot.view
        private val summaries = snapshot.summaries
        val effects = Effects()
        val merges = view.merges.map { it.copy(members = MergeEdits.displayMembers(it, summaries)) }
        val merged = merges.flatMap { m -> m.members.map { it.id } }.toSet()
        private val labelsById = view.labels.labels.associateBy { it.id }
        private val order = view.pinnedOrder

        /** The id the list shows a provider conversation (or a merge) under. */
        fun listIdOf(id: String) = if (id in merged) merges.first { m -> m.members.any { it.id == id } }.id else id

        /** Every row: the merges, then each conversation in no merge. */
        fun all(): List<Chat> = merges.mapNotNull(::merge) + summaries.values.filter { it.id !in merged }.mapNotNull(::chat)

        /** The row the list shows as [listId]; null when it shows none. */
        fun row(listId: String): Chat? {
            merges.firstOrNull { it.id == listId }?.let { return merge(it) }
            return summaries[listId]?.takeIf { listId !in merged }?.let(::chat)
        }

        private fun labelsOf(id: String) = view.labels.assignments[id].orEmpty().mapNotNull { labelsById[it] }.map { Label(it.name, colourOf(it.color)) }

        // [chat] is drawn through NameRows.named, so a name given to it is already its title; customName says so.
        private fun memberFor(chat: ChatSummary) = memberOf(chat)?.copy(
            blocked = snapshot.blocked[chat.id] ?: if (chat.isReadOnly || MergeEdits.isCall(chat)) LiveInbox.CANNOT_REPLY else null,
            customName = view.name(AvatarRows.idOf(chat)) != null)

        private fun merge(merge: MergeRow): Chat? {
            val members = merge.members.map { NameRows.named(it, view) }
            val ids = members.map { it.id }
            val copy = parts.copy(members, merge = true)
            val messages = messages(ids, members, copy)
            if (messages.isEmpty()) return null
            // Call records and read-only conversations are never a route; with nothing else, the members are listed and none takes a message.
            val routing = members.filter { !MergeEdits.isCall(it) && !it.isReadOnly }
            // In the services' own order, as the PC's picker lists them: which one a message goes by is the answer's (MergedRoute), not the first's.
            val routes = routing.mapNotNull { memberFor(it) }.sortedBy { it.service.ordinal }
            val route = parts.route(merge, routing)
            val draft = parts.draft(merge.id, view, ids)
            val typers = parts.typers(members, snapshot.now)
            val photoId = AvatarRows.conversationId(merge.id)
            val photo = view.avatar(photoId) as? AvatarRows.Choice.Photo
            val shown = ConversationPreferences.ofMerge(merge, members.filter { it.id in summaries }, view, snapshot.now)
            val row = MergedRow.of(members.map { MergedRow.Member(it, parts.shown(it, view), it.id in summaries) }, merge.markedUnread, shown.markedUnread)
            return Chat(
                id = merge.id,
                title = merge.title,
                // The merge wears the first face any member has: a member with none (a folded-in Google Voice call record) would otherwise leave
                // the merge showing an initial.
                people = members.flatMap { peopleOf(it) }.let { all -> listOfNotNull(all.firstOrNull { it.face != null } ?: all.firstOrNull()) }
                    .let { if (photo != null) withPhoto(it, photoId, photo) else it },
                photoId = photoId,
                customPhoto = photo != null,
                members = routes.ifEmpty { members.mapNotNull { memberFor(it)?.copy(blocked = LiveInbox.CANNOT_REPLY) } },
                // Only beside routes: with none, every member is already in the list above. A person's many call records are one number.
                callOnly = if (routes.isEmpty()) emptyList() else {
                    val routed = routes.mapNotNull { it.chatId }.toSet()
                    val numbers = routes.map { MergeSuggestions.phoneKey(it.phone) ?: it.phone }.toSet()
                    members.filter { it.id !in routed }.mapNotNull { memberFor(it)?.copy(blocked = null) }
                        .filter { !it.phone.isNullOrBlank() && (MergeSuggestions.phoneKey(it.phone) ?: it.phone) !in numbers }
                        .distinctBy { MergeSuggestions.phoneKey(it.phone) ?: it.phone }
                },
                labels = labelsOf(merge.id),
                pinned = shown.pinned,
                snoozed = shown.snoozed,
                snoozedUntil = shown.snoozedUntil,
                muted = shown.muted,
                mutedUntil = shown.mutedUntil,
                archived = shown.archived,
                unread = row.count,
                markedUnread = shown.markedUnread,
                draft = draft.text,
                draftReply = draft.reply,
                messages = messages,
                sendNotes = parts.notes(ids, view),
                pinRank = order.indexOf(merge.id).takeIf { it >= 0 } ?: Int.MAX_VALUE,
                canArchive = true,
                threadLeavesOut = copy.drawn.leftOut,
                loaded = copy.drawn.loaded,
                fresh = copy.drawn.fresh,
                loadFailed = copy.drawn.failed,
                olderAvailable = copy.drawn.olderAvailable,
                pinnedRoute = merge.pinnedRoute?.chatId,
                route = route,
                routeWait = parts.routeWait(merge.id, route, ids),
                pinnedAt = merge.pinnedRoute?.pinnedAt,
                sourceChatIds = ids,
                searchNames = members.flatMap { listOf(it.title) + MergeSuggestions.others(it).flatMap { p -> listOfNotNull(p.displayName, p.username) } }.distinct(),
                searchPhones = members.flatMap { MergeSuggestions.others(it).mapNotNull { p -> p.phone } }.distinct(),
                typing = typers.map(::personOf),
                typingStatus = typers.firstOrNull()?.let { typingLine(it.who) },
                lastActivity = row.lastActivity,
            )
        }

        private fun chat(source: ChatSummary): Chat? {
            // Named on any device (NameRows): the title, and the people's names above what they write.
            val chat = NameRows.named(source, view)
            val member = memberFor(chat) ?: return null
            val copy = parts.copy(listOf(chat), merge = false)
            val messages = messages(listOf(chat.id), listOf(chat), copy)
            // A Hermes profile's thread is listed before anything is said in it: it is where the person starts.
            if (messages.isEmpty() && chat.id !in snapshot.started && !isHermes(chat.id)) return null
            // A photo chosen on any device (AvatarRows): a group drawn from its members' faces wears it as its own picture, anything else as its face.
            val draft = parts.draft(chat.id, view, listOf(chat.id))
            val typers = parts.typers(listOf(chat), snapshot.now)
            val photoId = AvatarRows.idOf(chat)
            val photo = view.avatar(photoId) as? AvatarRows.Choice.Photo
            val people = peopleOf(chat)
            val asGroup = chat.isGroup && people.size > 1
            val picture = groupPictureOf(chat)
            val shown = ConversationPreferences.of(chat, view, snapshot.now)
            return Chat(
                id = chat.id,
                title = chat.title,
                people = if (photo != null && !asGroup) withPhoto(people, photoId, photo) else people,
                memberNames = memberNamesOf(chat),
                members = listOf(member),
                group = chat.isGroup,
                picture = if (photo != null && asGroup) AvatarRows.faceOf(photoId, photo, picture) else picture,
                photoId = photoId,
                customPhoto = photo != null,
                nameId = photoId,
                customName = view.name(photoId) != null,
                labels = labelsOf(chat.id),
                pinned = shown.pinned,
                snoozed = shown.snoozed,
                snoozedUntil = shown.snoozedUntil,
                muted = shown.muted,
                mutedUntil = shown.mutedUntil,
                archived = shown.archived,
                unread = parts.shown(chat, view).count,
                markedUnread = shown.markedUnread,
                draft = draft.text,
                draftReply = draft.reply,
                messages = messages,
                sendNotes = parts.notes(listOf(chat.id), view),
                spam = chat.isSpam,
                pinRank = order.indexOf(chat.id).takeIf { it >= 0 } ?: Int.MAX_VALUE,
                // Instagram archives on the person's devices' shared row; Hermes is never archived.
                canArchive = ConversationPreferences.canArchive(chat.id),
                // Worked out here, once for the whole list (a merge picker asking for each row would be seconds of work).
                canMerge = MergeEdits.canMerge(chat),
                searchNames = MergeSuggestions.others(chat).flatMap { listOfNotNull(it.displayName, it.username) },
                searchPhones = MergeSuggestions.others(chat).mapNotNull { it.phone },
                threadLeavesOut = copy.drawn.leftOut,
                loaded = copy.drawn.loaded,
                fresh = copy.drawn.fresh,
                loadFailed = copy.drawn.failed,
                olderAvailable = copy.drawn.olderAvailable,
                typing = typers.map(::personOf),
                typingStatus = typers.firstOrNull()?.let { typingLine(it.who) },
                lastActivity = chat.lastActivity,
                repeats = if (isHermes(chat.id)) view.repeats.map { it.second }.filter { it.chatId == chat.id }.sortedBy { it.minute } else emptyList(),
                quietCall = ShownUnread.quietCall(chat),
            )
        }

        // The messages of one or more provider conversations in reading order (time, then sort key, then id, as MergedChatReader merges them), the
        // newest known one standing in for a conversation not opened yet, the sends still on their way after them, and the scheduled ones last.
        private fun messages(ids: List<String>, chats: List<ChatSummary>, copy: Copy): List<Message> {
            val server = copy.drawn.messages
            val aliases = snapshot.aliases
            val byId = chats.associateBy { it.id }
            val readers = Receipts.readFacesOf(server, byId)
            // The photos of an album still waiting for its others, which its collage stands for.
            // After the last lookup (120 s), show what did arrive. Only the missing tiles stay Not confirmed yet; hiding the confirmed photos forever
            // would leave their actions unavailable and make a partial album look as though none of it had reached the service.
            val behind = copy.matched.behind
            // A merge shows only as far back as every member is read (readBackTo); the older rows come as paging reaches them.
            val edge = parts.readBackTo(ids)
            val shown = server.filter { it.id !in behind && it.pendingId !in behind && (edge == null || !it.timestamp.isBefore(edge)) }.sortedWith(WholeHistory.order).flatMap { message ->
                val shownId = aliases[message.id] ?: message.pendingId?.let { aliases[it] } ?: message.id
                if (shownId != message.id) effects.shownAs[shownId] = message.id
                val shaped = parts.dressed(message)
                val one = messageOf(shaped, byId[message.chatId], displayId = shownId)
                    ?.let { shown -> if (shown.outgoing && !message.isDeleted) shown.copy(status = steps.shown(shownId, shown.status)) else shown }
                    ?.let { shown -> readers[message.id]?.let { shown.copy(readBy = it) } ?: shown }
                    ?.let { shown -> reactionsOf(message)?.let { shown.copy(reactions = it) } ?: shown }
                    ?.let { shown -> shown.copy(replyTo = shown.replyTo?.let { aliases[it] ?: it }) }
                    ?: return@flatMap emptyList()
                // An album's photos each drawn as a tile of one collage; anything asked of a tile (a reaction, a reply) goes to the album's message.
                albumOf(shaped, one).also { parts -> parts.drop(1).forEach { effects.shownAs[it.id] = message.id } }
            }
            val waiting = parts.pending().filter { it.chatId in ids }.flatMap { send ->
                val chat = byId[send.chatId] ?: return@flatMap emptyList()
                val message = ChatMessage(send.localId, send.chatId, chat.accountId, null, send.at, "", send.text.ifEmpty { null }, "text", isOutgoing = true, replyToId = send.replyTo,
                    transport = chat.expectedTransport,
                    // A file on its way, drawn from the phone's bytes under its own key; an album's photos each under theirs.
                    attachments = send.album?.map { (key, f) -> outgoingOf(f, key) } ?: send.file?.let { f -> listOf(outgoingOf(f, send.localId)) }.orEmpty())
                val one = messageOf(message, chat, status = steps.shown(send.localId, send.status))?.let {
                    it.copy(route = send.route ?: it.route, replyTo = send.replyTo?.let { real -> aliases[real] ?: real }, notSent = parts.notSent(send))
                } ?: return@flatMap emptyList()
                val parts = albumOf(message, one)
                if (send.status != Status.Unconfirmed || send.receiptIds == null) parts
                else albumWaiting(parts, albumCopies(send.chatId, send.receiptIds!!, server, emptySet()), unconfirmed = true)
            }
            // Never two rows under one id, whatever a service hands back: the thread's list takes each id once, and a second one ends the app (an album's
            // copies drawn beside the collage that stands for them, for one). The first is kept: the server's own copy before a send's.
            val used = HashSet<String>()
            return (shown + waiting + kept(ids, byId)).filter { message ->
                used.add(message.id).also { if (!it) effects.repeated += if (message.id.startsWith("local:")) "send" else "server" }
            }
        }

        // A reaction asked for, drawn over the service's copy until that copy's reactions change: then the copy says what is there now.
        private fun reactionsOf(message: ChatMessage): List<String>? {
            val asked = snapshot.reacting[message.id] ?: return null
            val now = message.reactions.map { it.key }
            if (now != asked.before) { effects.reactionsMoved[message.id] = asked; return null }
            return if (asked.remove) now - asked.emoji else now + asked.emoji
        }

        // The kept messages of the conversations [ids], from the server's rows and the stand-ins still waiting for theirs.
        private fun kept(ids: List<String>, byId: Map<String, ChatSummary>): List<Message> {
            val rows = view.scheduled.map { it.second }.filter { it.chatId in ids }
            // What is left to go: a message sent part of the way shows only the files and words that did not.
            val drawn = rows.mapNotNull { row -> kept(row.id, row.chatId, row.textLeft, row.due, row.replyToId, row.status, byId[row.chatId], row.filesLeft) }
            val asked = parts.scheduled(ids, rows).mapNotNull { s -> kept(s.rowId, s.chatId, s.text, s.due, s.replyTo, s.shown, byId[s.chatId], s.drawnFiles) }
            return (drawn + asked).sortedBy { it.scheduledFor }
        }

        private fun kept(
            id: String, chatId: String, text: String, due: Instant, replyTo: String?, state: Scheduled, chat: ChatSummary?, files: List<Pair<Int, ScheduledFile>>,
        ): Message? {
            chat ?: return null
            val message = messageOf(ChatMessage(id, chatId, chat.accountId, null, due, "", text, "text", isOutgoing = true, replyToId = replyTo,
                transport = chat.expectedTransport), chat) ?: return null
            // Each file as a sending message's is drawn: a photo's tile, a clip, a recording or a file's card, under an id of its own.
            val parts = files.mapNotNull { (place, file) ->
                messageOf(ChatMessage(id + LiveInbox.SCHEDULED_PART + place, chatId, chat.accountId, null, due, "", null, "text", isOutgoing = true,
                    attachments = listOf(scheduledAttachment(id, place, file)), transport = chat.expectedTransport), chat)?.copy(status = null)
            }
            return message.copy(scheduledFor = LocalDateTime.ofInstant(due, ZoneId.systemDefault()), scheduled = state, status = null, scheduledFiles = parts)
        }
    }

    private companion object {
        // The first face as [photo], the one it had kept behind it for when the photo cannot be read.
        fun withPhoto(people: List<Person>, id: String, photo: AvatarRows.Choice.Photo) =
            people.mapIndexed { i, person -> if (i == 0) person.copy(face = AvatarRows.faceOf(id, photo, person.face)) else person }

        // The person typing, wearing the face their messages wear: a typing frame carries none, and the bubble would otherwise show an initial where
        // the person's own messages show their picture. What they are doing instead, where the service says, is typingLine's (Hermes: "Using terminal").
        fun personOf(typer: Typing.Typer): Person {
            val chat = typer.chat
            val who = typer.who
            val face = chat.participants.firstOrNull { it.id == who.userId }?.let { faceOf(chat.id, it.id, it.avatarUrl) }
                ?: peopleOf(chat).let { people -> people.firstOrNull { it.id == who.userId } ?: people.singleOrNull()?.takeIf { !chat.isGroup } }?.face
            return Person(who.userId, who.displayName, tintOf(who.userId), face)
        }

        // An unknown colour reads as red, as on the PC (LabelColors).
        fun colourOf(word: String) = LabelColour.entries.firstOrNull { it.name.equals(word, ignoreCase = true) } ?: LabelColour.Red
    }
}

/** A file on its way, as its message's attachment, under [key]: the phone's own bytes draw it until the server's copy does. */
internal fun outgoingOf(f: OutgoingFile, key: String) = MessageAttachment(
    f.name, if (f.isPicture) "img" else if (f.isVideo) "video" else if (f.isVoiceNote) "audio" else "file",
    f.mimeType, f.length.takeIf { it > 0 }, isVoiceNote = f.isVoiceNote, id = key, width = f.width?.toDouble(), height = f.height?.toDouble(), durationSeconds = f.voiceSeconds,
)
