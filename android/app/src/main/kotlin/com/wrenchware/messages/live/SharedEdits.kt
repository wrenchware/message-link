package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.RowJson
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.time.Instant

// The shared rows the phone writes, made as the PC makes them (the PC's files are named at each). Pure functions over the rows, so the checks on the
// PC can hold each against the PC's own reading. Rows are .NET's default JSON: PascalCase names, nulls written, times in ISO 8601.

/** A change that no longer applies, in words for the person (the PC's own, where it has them). */
class EditRefused(message: String) : IllegalStateException(message)

/**
 * Merged conversations: one row, an array of every merge (MergedConversations.cs). Edited as JSON, field by field, so the members' snapshots the PC wrote
 * go back exactly as they were; a new member's snapshot is made with every property written (the PC reads its lists without checking for null).
 */
object MergeEdits {
    const val MAX_MEMBERS = 8

    // Every property written, the lists included; the newest message is left out (a snapshot only draws a member not listed yet, and the message
    // record's enums are numbers in the PC's JSON).
    private val SnapshotJson = Json(RowJson) { explicitNulls = true }

    fun snapshot(chat: ChatSummary): JsonObject = SnapshotJson.encodeToJsonElement(ChatSummary.serializer(), chat.copy(preview = null)) as JsonObject

    fun groups(row: JsonElement?): List<JsonObject> = (row as? JsonArray)?.mapNotNull { it as? JsonObject } ?: emptyList()

    private fun idOf(group: JsonObject) = (group["Id"] as? JsonPrimitive)?.contentOrNull
    private fun members(group: JsonObject) = (group["Members"] as? JsonArray)?.mapNotNull { it as? JsonObject } ?: emptyList()
    private fun memberId(member: JsonObject) = (member["Id"] as? JsonPrimitive)?.contentOrNull
    private fun merged(groups: List<JsonObject>) = groups.flatMap { g -> members(g).mapNotNull(::memberId) }.toSet()

    /**
     * Whether the PC would let [chat] be merged (MergedConversations.CanMerge): one person, not spam, not merged already.
     * Never a Hermes thread, which is kept apart from every other conversation for privacy, so it is neither suggested nor
     * offered.
     */
    fun canMerge(chat: ChatSummary) = !isHermes(chat.id) && chat.memberChatIds.isEmpty() && chat.type == "single" && !chat.isSpam &&
        chat.participants.any { it.isSelf != true } && !chat.id.startsWith("merged:")

    // The PC's words for a merge it refuses (MergedConversations.Conflict, AddMembersAsync).
    const val ALREADY_MERGED = "A selected conversation is already merged."
    const val VOICE_MERGED = "That Google Voice history is already merged."
    const val FULL = "A merged conversation holds up to eight conversations."

    /**
     * Whether [candidate] is the same Google Voice person as [member] (MergedConversations.SameVoicePerson): one account, one to one, the same people
     * besides the account each as many times, and the candidate not spam. Voice keeps a person's texts and each call record as conversations of their own,
     * and the PC takes a person's every one into the merge that holds one of them, so one person's history cannot belong to two merges.
     */
    fun sameVoicePerson(member: ChatSummary, candidate: ChatSummary): Boolean =
        member.network == VOICE && candidate.network == VOICE && member.accountId == candidate.accountId && member.type == "single" &&
            candidate.type == "single" && !candidate.isSpam && sameOthers(member.participants, candidate.participants)

    private const val VOICE = "Google Voice"

    fun isCall(chat: ChatSummary) = chat.isCallHistory || chat.network == VOICE && chat.preview?.callKind != null

    /**
     * The PC's MergedConversations.ReadThrough: the newest activity of a text member that has nothing unread ([unread], the count without a mark as
     * unread), among those the list has ([listed]; a member kept only in the merge row says nothing about being read).
     */
    fun readThrough(members: List<ChatSummary>, listed: (String) -> Boolean, unread: (ChatSummary) -> Int): Instant? =
        members.filter { !isCall(it) && !it.isSpam && unread(it) <= 0 && listed(it.id) }.mapNotNull { it.lastActivity }.maxOrNull()

    /**
     * A merged row's time (Chat.lastActivity), as the PC's MergedConversations.Summary gives it: the newest member's with something to show, else the
     * newest member's. Messenger dates a thread with no messages by its activity and gives it no snippet, so a newer empty member would date a Voice
     * member's last text. [unread]: a member's count as this device shows it, read here or not (the PC presents its members so before this rule).
     */
    fun lastActivity(members: List<ChatSummary>, unread: (ChatSummary) -> Int): Instant? =
        members.filter { shows(it, unread(it)) }.ifEmpty { members }.mapNotNull { it.lastActivity }.maxOrNull()

    // The PC's MergedConversations.Shows: a preview the row can draw (Meta AI's reply with no words draws as its notice), or unread a service gave no
    // snippet for.
    private fun shows(member: ChatSummary, unread: Int): Boolean {
        if (unread > 0) return true
        val message = member.preview ?: return false
        return message.isDeleted || message.isHidden || !message.text.isNullOrBlank() || message.attachments.isNotEmpty() || message.callKind != null ||
            message.approval != null || DraftRows.metaAiReply(message)
    }

    /**
     * The PC's MergedConversations.Counts: a call record (a missed call, a voicemail) no newer than what the person has
     * read or answered through is not counted in its merge. The merged history shows only its newest page, so a call from
     * weeks back is never on screen to be read; counted, it would hold the row bold under newer messages that were.
     */
    fun settled(member: ChatSummary, through: Instant?): Boolean {
        val at = member.lastActivity ?: return false
        return isCall(member) && through != null && !at.isAfter(through)
    }

    /**
     * The members opening a merge marks read on their services: never one its service files as spam (as the PC), and no call record that this read
     * settles. Once the text members are read through their newest, an older call record is not counted anywhere, and marking each on Google Voice one
     * by one (hundreds, with the folded records) would change nothing the person sees.
     */
    fun toMarkRead(members: List<ChatSummary>): List<ChatSummary> {
        val through = readThrough(members, { true }) { 0 }
        return members.filter { !it.isSpam && !settled(it, through) }
    }

    /** The PC's MergedConversations.Members: current explicit members, plus every known one-to-one Voice conversation of those same people.
     * These are display/history members only: never write the inferred call records into the shared merge's explicit eight-member row. */
    fun displayMembers(merge: MergeRow, chats: Map<String, ChatSummary>): List<ChatSummary> {
        val direct = merge.members.map { chats[it.id] ?: it.copy(unreadCount = 0, isMarkedUnread = false) }
        val voice = direct.filter { it.network == VOICE }
        if (voice.isEmpty()) return direct.distinctBy { it.id }
        val all = LinkedHashMap<String, ChatSummary>()
        direct.forEach { all[it.id] = it }
        for (candidate in chats.values) if (voice.any { sameVoicePerson(it, candidate) }) all.putIfAbsent(candidate.id, candidate)
        return all.values.toList()
    }

    private fun sameOthers(member: List<ChatParticipant>, candidate: List<ChatParticipant>): Boolean {
        // Called for every known Voice conversation when resolving a merge: preserve multiplicity without allocating sorted ids or maps per pair.
        val count = member.count { it.isSelf != true }
        if (count == 0 || count != candidate.count { it.isSelf != true }) return false
        return member.all { person -> person.isSelf == true ||
            member.count { it.isSelf != true && it.id == person.id } == candidate.count { it.isSelf != true && it.id == person.id } }
    }

    /**
     * The conversations of [chats] a merge does not hold by name but whose Google Voice person it holds: the PC shows them in that merge, so it offers
     * them to no other and refuses them there ([VOICE_MERGED]).
     */
    fun mergedVoiceHistories(merges: List<MergeRow>, chats: Collection<ChatSummary>): Set<String> {
        val voice = merges.flatMap { it.members }.filter { it.network == VOICE }
        if (voice.isEmpty()) return emptySet()
        val named = merges.flatMap { m -> m.members.map { it.id } }.toSet()
        return chats.filter { c -> c.id !in named && voice.any { m -> sameVoicePerson(m, c) || sameVoicePerson(c, m) } }.map { it.id }.toSet()
    }

    // Judged against the merges as the row has them, the members as they were saved (MergedConversations.Conflict).
    private fun voiceTaken(groups: List<JsonObject>, chosen: List<JsonObject>): Boolean {
        val picked = chosen.mapNotNull(::summaryOf)
        return groups.any { g -> members(g).mapNotNull(::summaryOf).any { m -> picked.any { d -> sameVoicePerson(m, d) || sameVoicePerson(d, m) } } }
    }

    private fun summaryOf(member: JsonObject): ChatSummary? = runCatching { RowJson.decodeFromJsonElement(ChatSummary.serializer(), member) }.getOrNull()

    /** A new merge at the end, titled [title] (or the first member's title), of 2 to [MAX_MEMBERS] conversations none of which is merged. */
    fun create(row: JsonElement?, id: String, title: String, members: List<JsonObject>): JsonElement {
        val groups = groups(row)
        val ids = members.mapNotNull(::memberId)
        if (ids.size != members.size || ids.distinct().size != ids.size || ids.size !in 2..MAX_MEMBERS) {
            throw EditRefused("Choose between two and eight one-to-one conversations.")
        }
        // Made again over a row that holds it already (this phone's write was taken): done, as the PC's MergeAsync says. A new id is never there otherwise.
        if (groups.any { idOf(it) == id }) return JsonArray(groups)
        if (ids.any { it in merged(groups) }) throw EditRefused(ALREADY_MERGED)
        if (voiceTaken(groups, members)) throw EditRefused(VOICE_MERGED)
        val name = title.trim().ifEmpty { (members.first()["Title"] as? JsonPrimitive)?.contentOrNull.orEmpty() }
        val group = buildJsonObject {
            put("Id", id)
            put("Title", name)
            put("Members", JsonArray(members))
            put("Archived", false)
            put("Pinned", false)
            put("Muted", false)
            put("MarkedUnread", false)
            put("SnoozedUntil", JsonNull)
            put("SendingRoute", JsonNull)
            put("MutedUntil", JsonNull)
            put("PinnedRoute", JsonNull)
            put("PinEnded", JsonNull)
        }
        return JsonArray(groups + group)
    }

    /**
     * More conversations into merge [mergeId], up to [MAX_MEMBERS]; a route chosen before now counts from now (so it is not undone by the arrival), past
     * every text [shown] on the merge's routes and [addedShown] on the added ones, unless [shown] ended it already (MergedRoute.carried).
     */
    fun add(row: JsonElement?, mergeId: String, added: List<JsonObject>, now: Instant, shown: List<ChatMessage>, addedShown: List<ChatMessage>): JsonElement =
        edit(row, mergeId) { group, groups ->
        val have = members(group)
        val ids = added.mapNotNull(::memberId)
        // Made again over a row that holds them already: done (AddMembersAsync).
        if (ids.isNotEmpty() && ids.all { id -> have.any { memberId(it) == id } }) return@edit group
        if (have.size + added.size > MAX_MEMBERS) throw EditRefused(FULL)
        // As the PC's, every merge counts, this one too: a Voice person it holds takes in their other conversations by itself.
        if (ids.any { it in merged(groups) }) throw EditRefused(ALREADY_MERGED)
        if (voiceTaken(groups, added)) throw EditRefused(VOICE_MERGED)
        val route = group["SendingRoute"] as? JsonObject
        val bumped = route?.let { r ->
            val chosen = RouteChoice((r["ChatId"] as? JsonPrimitive)?.contentOrNull ?: "", (r["ChosenAt"] as? JsonPrimitive)?.contentOrNull?.let { timeOf(it) })
            val carried = MergedRoute.carried(chosen, now, shown, addedShown)
            if (carried != chosen) JsonObject(r + ("ChosenAt" to JsonPrimitive(carried.chosenAt.toString()))) else r
        }
        JsonObject(group + ("Members" to JsonArray(have + added)) + ("SendingRoute" to (bumped ?: JsonNull)))
    }

    /** One conversation out of merge [mergeId]; two must stay ("Unmerge instead"), and a route that named it is cleared. */
    fun remove(row: JsonElement?, mergeId: String, memberId: String): JsonElement = edit(row, mergeId) { group, _ ->
        val have = members(group)
        if (have.none { memberId(it) == memberId }) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
        if (have.size - 1 < 2) throw EditRefused("Unmerge instead")
        fun named(field: String) = ((group[field] as? JsonObject)?.get("ChatId") as? JsonPrimitive)?.contentOrNull == memberId
        var next = JsonObject(group + ("Members" to JsonArray(have.filter { memberId(it) != memberId })))
        if (named("SendingRoute")) next = JsonObject(next + ("SendingRoute" to JsonNull))
        if (named("PinnedRoute")) next = JsonObject(next + ("PinnedRoute" to JsonNull))
        next
    }

    /** Merge [mergeId] is undone: its conversations are listed on their own again. */
    fun unmerge(row: JsonElement?, mergeId: String): JsonElement {
        val groups = groups(row)
        if (groups.none { idOf(it) == mergeId }) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
        return JsonArray(groups.filter { idOf(it) != mergeId })
    }

    /** The merge's own settings ("Archived", "Pinned", "Muted", "MutedUntil", "MarkedUnread", "SnoozedUntil"). */
    fun set(row: JsonElement?, mergeId: String, fields: Map<String, JsonElement>, now: Instant): JsonElement = edit(row, mergeId) { group, _ ->
        // A timed mute that has run out is cleared by any change (MergedConversations.Settled).
        val expired = (group["MutedUntil"] as? JsonPrimitive)?.contentOrNull?.let { timeOf(it) }?.let { it <= now } == true
        val settled = if (expired) group + ("Muted" to JsonPrimitive(false)) + ("MutedUntil" to JsonNull) else group
        JsonObject(settled + fields)
    }

    /**
     * The service chosen in Send using (MergedConversations: SendingRoute), until a newer incoming message elsewhere; choosing another service ends a pin
     * on a different one, as on the PC, and choosing the pinned one keeps it. [shown]: the messages this phone shows on the merge's routes, list previews
     * included; the choice counts from past them (MergedRoute.choiceTime).
     */
    fun chooseRoute(row: JsonElement?, mergeId: String, chatId: String, now: Instant, shown: List<ChatMessage>): JsonElement = edit(row, mergeId) { group, _ ->
        val pin = group["PinnedRoute"] as? JsonObject
        val keep = (pin?.get("ChatId") as? JsonPrimitive)?.contentOrNull == chatId
        JsonObject(group + ("SendingRoute" to route(chatId, "ChosenAt", MergedRoute.choiceTime(now, shown))) + ("PinnedRoute" to if (keep) pin else JsonNull))
    }

    /** "Always send with" (PinSendingRouteAsync): the pin and the choice both, so taking the pin off later leaves the route where it is. */
    fun pinRoute(row: JsonElement?, mergeId: String, chatId: String, now: Instant): JsonElement = edit(row, mergeId) { group, _ ->
        JsonObject(group + ("PinnedRoute" to route(chatId, "PinnedAt", now)) + ("SendingRoute" to route(chatId, "ChosenAt", now)) + ("PinEnded" to JsonNull))
    }

    /** Takes the pin off (UnpinSendingRouteAsync): the service it named stays the choice as if chosen now. */
    fun unpinRoute(row: JsonElement?, mergeId: String, now: Instant, shown: List<ChatMessage>): JsonElement = edit(row, mergeId) { group, _ ->
        val pinned = ((group["PinnedRoute"] as? JsonObject)?.get("ChatId") as? JsonPrimitive)?.contentOrNull ?: return@edit group
        JsonObject(group + ("PinnedRoute" to JsonNull) + ("SendingRoute" to route(pinned, "ChosenAt", MergedRoute.choiceTime(now, shown))))
    }

    private fun route(chatId: String, at: String, now: Instant) = JsonObject(mapOf("ChatId" to JsonPrimitive(chatId), at to JsonPrimitive(now.toString())))

    /** The members' ids of merge [mergeId], as the row has them. */
    fun memberIds(row: JsonElement?, mergeId: String): List<String> =
        groups(row).firstOrNull { idOf(it) == mergeId }?.let { members(it).mapNotNull(::memberId) } ?: emptyList()

    private fun edit(row: JsonElement?, mergeId: String, change: (JsonObject, List<JsonObject>) -> JsonObject): JsonElement {
        val groups = groups(row)
        val index = groups.indexOfFirst { idOf(it) == mergeId }
        if (index < 0) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
        return JsonArray(groups.toMutableList().also { it[index] = change(groups[index], groups) })
    }
}

/** Labels: one row, the book of labels in the order they were made and which each conversation wears (LabelBook.cs). */
object LabelEdits {
    const val MAX_NAME = 32
    /** LabelColors' keys; an unknown colour reads as red. */
    val Colours = listOf("red", "orange", "yellow", "green", "teal", "blue", "purple", "pink")

    fun book(row: JsonElement?): LabelBook = row?.let { runCatching { RowJson.decodeFromJsonElement(LabelBook.serializer(), it) }.getOrNull() } ?: LabelBook()

    private fun encode(book: LabelBook): JsonElement {
        val known = book.labels.map { it.id }.toSet()
        val assignments = book.assignments.mapValues { (_, ids) -> ids.filter { it in known }.distinct() }.filterValues { it.isNotEmpty() }
        return RowJson.encodeToJsonElement(LabelBook.serializer(), book.copy(assignments = assignments))
    }

    /** Control characters made spaces, trimmed, at most [MAX_NAME] characters without splitting one in two; null when nothing is left. */
    fun cleanName(name: String?): String? {
        var text = name?.map { if (it.isISOControl()) ' ' else it }?.joinToString("")?.trim() ?: return null
        if (text.length > MAX_NAME) text = text.substring(0, if (text[MAX_NAME - 1].isHighSurrogate()) MAX_NAME - 1 else MAX_NAME).trimEnd()
        return text.ifEmpty { null }
    }

    private fun taken(book: LabelBook, clean: String, except: String?) = book.labels.any { it.id != except && it.name.equals(clean, ignoreCase = true) }

    private fun assign(map: MutableMap<String, List<String>>, chatId: String, labelId: String) {
        val have = map[chatId].orEmpty()
        if (labelId !in have) map[chatId] = have + labelId
    }

    /** A new label, on [applyTo] at once when it was made from a conversation. */
    fun create(row: JsonElement?, id: String, name: String, colour: String, applyTo: String?): JsonElement {
        val book = book(row)
        val clean = cleanName(name) ?: throw EditRefused("A label needs a name.")
        if (book.labels.any { it.id == id }) return encode(book)
        if (taken(book, clean, null)) throw EditRefused("A label with this name already exists.")
        val assignments = book.assignments.toMutableMap()
        if (applyTo != null) assign(assignments, applyTo, id)
        return encode(LabelBook(book.labels + LabelRow(id, clean, colour.takeIf { it in Colours } ?: "red"), assignments))
    }

    fun rename(row: JsonElement?, id: String, name: String): JsonElement {
        val book = book(row)
        val clean = cleanName(name) ?: throw EditRefused("A label needs a name.")
        if (book.labels.none { it.id == id }) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
        if (taken(book, clean, id)) throw EditRefused("A label with this name already exists.")
        return encode(book.copy(labels = book.labels.map { if (it.id == id) it.copy(name = clean) else it }))
    }

    fun recolour(row: JsonElement?, id: String, colour: String): JsonElement {
        val book = book(row)
        if (book.labels.none { it.id == id }) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
        return encode(book.copy(labels = book.labels.map { if (it.id == id) it.copy(color = colour.takeIf { c -> c in Colours } ?: "red") else it }))
    }

    /** The label goes, and comes off every conversation. */
    fun delete(row: JsonElement?, id: String): JsonElement {
        val book = book(row)
        return encode(LabelBook(book.labels.filter { it.id != id }, book.assignments.mapValues { (_, ids) -> ids - id }))
    }

    /** Puts label [labelId] on [chatId] (the id the list shows: a provider conversation, or merged:...), or takes it off. */
    fun set(row: JsonElement?, chatId: String, labelId: String, on: Boolean): JsonElement {
        val book = book(row)
        if (on && book.labels.none { it.id == labelId }) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
        val assignments = book.assignments.toMutableMap()
        if (on) assign(assignments, chatId, labelId) else assignments[chatId] = assignments[chatId].orEmpty() - labelId
        return encode(book.copy(assignments = assignments))
    }

    /** A deleted conversation's labels go with it (LabelStore.Forget). */
    fun forget(row: JsonElement?, chatId: String): JsonElement {
        val book = book(row)
        return encode(book.copy(assignments = book.assignments - chatId))
    }

    /** A merged row wears every label its conversations wore, and theirs come off (LabelStore.Merge). */
    fun merge(row: JsonElement?, mergedId: String, memberIds: List<String>): JsonElement {
        val book = book(row)
        val assignments = book.assignments.toMutableMap()
        for (member in memberIds.filter { it != mergedId }.distinct()) assignments.remove(member)?.forEach { assign(assignments, mergedId, it) }
        return encode(book.copy(assignments = assignments))
    }

    /** Unmerging hands the merged row's labels to each of its conversations (LabelStore.Unmerge). */
    fun unmerge(row: JsonElement?, mergedId: String, memberIds: List<String>): JsonElement {
        val book = book(row)
        val assignments = book.assignments.toMutableMap()
        val ids = assignments.remove(mergedId) ?: return encode(book)
        for (member in memberIds.filter { it != mergedId }.distinct()) ids.forEach { assign(assignments, member, it) }
        return encode(book.copy(assignments = assignments))
    }

    /** A conversation taken out of a merge keeps copies of the merge's labels. */
    fun copy(row: JsonElement?, fromId: String, toId: String): JsonElement {
        val book = book(row)
        val assignments = book.assignments.toMutableMap()
        book.assignments[fromId].orEmpty().forEach { assign(assignments, toId, it) }
        return encode(book.copy(assignments = assignments))
    }
}

/** Per-conversation settings made on a device (LocalChatPreferenceStore, ReplicaRows): last writer wins, one row a setting. */
object PreferenceRows {
    fun key(profile: String, chatId: String, setting: String) = SharedKeys.chatPreferenceKey(profile, chatId, setting)

    /** On, until [until] (Unix ms) or turned off; [at] for an archive here, so a newer arrival can lift it. */
    fun on(until: Long? = null, at: Long? = null): JsonElement = RowJson.encodeToJsonElement(PreferenceRow.serializer(), PreferenceRow(1, true, at, until))

    /** Off. A mute the service reports is set aside by naming its end ([ServiceMute] key: its end in ms, -1 for none). */
    fun off(setAside: Long? = null): JsonElement = RowJson.encodeToJsonElement(PreferenceRow.serializer(), PreferenceRow(1, false, null, setAside))

    fun pinnedOrderKey(profile: String) = SharedKeys.PinnedOrder.keyOf(profile)

    /** Pinning puts the conversation first; unpinning takes it out (ChatListViewModel). */
    fun pinnedOrder(row: JsonElement?, chatId: String, pinned: Boolean): JsonElement {
        val have = (row as? JsonArray)?.mapNotNull { (it as? JsonPrimitive)?.contentOrNull }?.filter { it.isNotBlank() }?.distinct().orEmpty() - chatId
        return JsonArray((if (pinned) listOf(chatId) + have else have).map(::JsonPrimitive))
    }

    /** Remind me later (SharedKeys.Snooze, SharedRows.Snoozes): a row naming the profile, the conversation and when; none deletes it. */
    fun snooze(profile: String, chatId: String, until: Instant): JsonElement = buildJsonObject {
        put("Version", 1)
        put("Profile", profile)
        put("ChatId", chatId)
        put("Until", until.toString())
    }
}

/** Drafts (ComposerDrafts.SavedDraft), filed as the PC files them (DraftOwners.FileUnder). */
object DraftRows {
    /** The key, or null for a Messenger conversation while its account is not known: unfiled words are not shared. */
    fun key(profile: String, chatId: String, messengerScope: String?): String? {
        val filed = if (chatId.startsWith("messenger:") && !chatId.startsWith("messenger:account:")) profile + "\nowner:" + (messengerScope ?: return null) else profile
        return SharedKeys.Draft.keyOf(filed, chatId)
    }

    /** The draft's row; null (delete it) when there is nothing in it: no words and no reply (ComposerViewModel.IsEmpty). */
    fun value(text: String, replyId: String? = null, replyPreview: String? = null): JsonElement? =
        if (text.isEmpty() && replyId == null) null else buildJsonObject {
            put("Text", text)
            put("ReplyId", replyId?.let(::JsonPrimitive) ?: JsonNull)
            put("ReplyPreview", replyPreview?.let(::JsonPrimitive) ?: JsonNull)
        }

    /** What a reply shows when the answered message's own words weren't kept, as the PC shows it (ComposerDrafts.ReplyLine). Shown only, never saved. */
    private const val EARLIER_MESSAGE = "Earlier message"
    /** The stand-in a draft saved before that wording carries, by the phone or the PC. */
    private const val EARLIER_WORDING = "Reply to an earlier message"

    /** A reply's kept words as the composer shows them: the stand-in when none were kept. */
    fun shownPreview(kept: String?): String = if (kept == null || kept == EARLIER_WORDING) EARLIER_MESSAGE else kept

    /** Meta AI's account on Messenger and what stands for a reply of it with no words (MetaAiMessages). */
    private const val META_AI = "fb:156025504001094"
    private const val META_AI_REPLY = "Meta AI reply — open in Messenger"

    /** A reply of Meta AI's with no words, which the PC draws as its notice (MetaAiMessages.Text). */
    fun metaAiReply(message: ChatMessage): Boolean =
        message.chatId.startsWith("messenger:") && message.senderId == META_AI && !message.isOutgoing && message.text.isNullOrBlank() &&
            message.attachments.isEmpty()

    /**
     * One line of the message a draft answers, as the PC words it for its reply (MessageItemViewModel.PreviewText), kept in the row for when the message
     * is not loaded. The PC also reads the words as markup first (MessageText.PlainText); the phone draws them as they come, and keeps them so here.
     */
    fun replyPreview(message: ChatMessage): String {
        if (message.isDeleted) return "Message deleted"
        if (message.isHidden) return "Message unavailable"
        val media = message.attachments.firstOrNull()
        val mediaLabel = media?.let {
            when {
                it.isGif -> "GIF"
                it.isSticker -> "Sticker"
                it.isVoiceNote -> "Voice message"
                it.mimeType?.startsWith("image/", ignoreCase = true) == true || it.type == "img" -> "Photo"
                it.type == "video" -> "Video"
                it.type == "audio" -> audioLabel(it.name, isVoiceNote = false)
                else -> "File"
            }
        }
        val readable = when {
            metaAiReply(message) -> META_AI_REPLY
            // A reply Hermes wrote is Markdown, read without its marks as the PC reads it (MessageText.IsMarkdown, Readable).
            isHermes(message.chatId) && !message.isOutgoing && !message.isHidden && !message.text.isNullOrBlank() ->
                com.wrenchware.messages.ui.conversation.HermesMarkdown.plainText(message.text)
            else -> message.text
        }
        val text = (if (readable.isNullOrBlank()) mediaLabel ?: message.type ?: "Message" else readable).trimEnd('\n').replace('\r', ' ').replace('\n', ' ')
        return if (text.length > 160) text.substring(0, 160) + "…" else text
    }

    /**
     * What a recording alone is called in a preview, a quote and a notification (the PC's RecordingLabel.Preview). Messenger and Instagram hand a voice
     * message over as plain audio named "Voice message", so a name that reads as words is said as it is; a file's name or a service's identifier (Google
     * Messages' GUIDs) is "Audio".
     */
    fun audioLabel(name: String?, isVoiceNote: Boolean): String {
        if (isVoiceNote) return "Voice message"
        val words = name?.trim().orEmpty()
        return if (words.length in 1..AUDIO_LABEL_MOST && !fileEnding.containsMatchIn(words) && '/' !in words && '\\' !in words && !identifier(words)) words
        else "Audio"
    }

    private const val AUDIO_LABEL_MOST = 40
    private val fileEnding = Regex("\\.[A-Za-z0-9]{1,5}$")

    /** Hexadecimal and separators, long enough that nobody typed it (RecordingLabel.IsIdentifier). */
    private fun identifier(value: String): Boolean {
        if (value.length < 16) return false
        var digits = 0
        for (character in value) {
            if (character == '-' || character == '_') continue
            if (character !in '0'..'9' && character.lowercaseChar() !in 'a'..'f') return false
            digits++
        }
        return digits >= 16
    }
}

/** Read-here marks (ReadHereMarks.cs): one row, conversation to the moment it was read privately; two devices edit it, so it is kept by the later. */
object ReadHereEdits {
    const val KEPT = 2000

    fun key(profile: String) = SharedKeys.ReadHere.keyOf(profile)

    fun marks(row: JsonElement?): Map<String, Instant> = (row as? JsonObject)?.mapNotNull { (id, value) ->
        timeOf(value.jsonPrimitive.content)?.let { id to it }
    }?.toMap() ?: emptyMap()

    /** Marks [chatId] read here as of [at], keeping a later mark already there, and the newest [KEPT]. */
    fun mark(row: JsonElement?, chatId: String, at: Instant): JsonElement {
        val marks = marks(row).toMutableMap()
        if (marks[chatId]?.let { it >= at } != true) marks[chatId] = at
        return encode(marks)
    }

    /** Takes off the marks the service has caught up with: [settled] by conversation, each up to the moment named. */
    fun drop(row: JsonElement?, settled: Map<String, Instant>): JsonElement {
        val marks = marks(row).filterNot { (id, at) -> settled[id]?.let { it >= at } == true }
        return encode(marks)
    }

    private fun encode(marks: Map<String, Instant>): JsonElement =
        JsonObject(marks.entries.sortedByDescending { it.value }.take(KEPT).associate { it.key to JsonPrimitive(it.value.toString()) })
}

// The PC writes a moment with its offset (2024-01-15T16:21:44-05:00), which Instant.parse does not take on every Android.
private fun timeOf(text: String): Instant? = runCatching { java.time.OffsetDateTime.parse(text).toInstant() }.getOrNull()
