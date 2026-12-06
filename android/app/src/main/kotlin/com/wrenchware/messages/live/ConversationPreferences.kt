package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.ServiceMute
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonPrimitive
import java.time.Instant

/**
 * Pin, mute, archive, marked unread and Remind me later: how a row shows them, worked out from the shared rows and what the service reports, and the rows
 * a change to one writes. The rule is the table of cases in tests/MessageLink.ContractTests/Fixtures/conversation-preferences-cases.json, which this
 * (ConversationPreferencesTest) and the PC's LocalPreferenceChatReader and MergedConversations (ConversationPreferenceCaseChecks) are both held to. The
 * phone's list, the car and the surfaces outside the app ask this; LiveInbox writes what a change returns through its SharedWriter.
 */
object ConversationPreferences {
    /** What a row shows. A timed mute's end and a reminder's moment are given only while they are still to come. */
    data class Shown(
        val pinned: Boolean = false,
        val muted: Boolean = false,
        val mutedUntil: Instant? = null,
        val archived: Boolean = false,
        val markedUnread: Boolean = false,
        val snoozedUntil: Instant? = null,
    ) {
        val snoozed: Boolean get() = snoozedUntil != null
    }

    /** [chat], a provider conversation, at [now]. */
    fun of(chat: ChatSummary, view: SharedView, now: Instant): Shown {
        val (muted, until) = muteOf(chat, view, now)
        return Shown(
            pinned = row(view, chat.id, PINNED)?.value == true,
            muted = muted,
            mutedUntil = until,
            archived = archived(chat, view),
            markedUnread = markedUnread(chat, view),
            snoozedUntil = view.snooze(chat.id)?.takeIf { it.isAfter(now) },
        )
    }

    /**
     * [merge] at [now], with [listed] its members the list shows this run. Its own settings are its merges row; its members' pins, mutes, archives and
     * reminders are theirs alone. It is marked unread while a member listed now was marked unread before the merge (an answered call aside), until a read
     * or Mark as read takes that mark off ([markUnread]).
     */
    fun ofMerge(merge: MergeRow, listed: List<ChatSummary>, view: SharedView, now: Instant): Shown {
        val muted = merge.muted && (merge.mutedUntil == null || merge.mutedUntil.isAfter(now))
        return Shown(
            pinned = merge.pinned,
            muted = muted,
            mutedUntil = merge.mutedUntil.takeIf { muted },
            archived = merge.archived,
            markedUnread = merge.markedUnread || listed.any { !ShownUnread.quietCall(it) && markedUnread(it, view) },
            // The merge's reminder row while it is still to come, then the merge's own field.
            snoozedUntil = view.snooze(merge.id)?.takeIf { it.isAfter(now) } ?: merge.snoozedUntil?.takeIf { it.isAfter(now) },
        )
    }

    /** Marked unread on a device: the conversation's own row. A flag the service reports is not a preference. */
    fun markedUnread(chat: ChatSummary, view: SharedView?): Boolean = view?.let { row(it, chat.id, MARKED_UNREAD)?.value == true } ?: false

    /** Archived: the service's own archive, or for Instagram, which cannot archive from here, the archive on the person's devices until something arrives. */
    fun archived(chat: ChatSummary, view: SharedView): Boolean = chat.isArchived || archivedHere(chat, view)

    /** Whether [chatId]'s archive is the person's devices' own row: Instagram's. */
    fun archivesHere(chatId: String): Boolean = serviceOf(chatId)?.archivesHere == true

    /** Whether [chatId] can be archived at all: not a Hermes conversation, which no device archives. */
    fun canArchive(chatId: String): Boolean = !isHermes(chatId)

    /** The archive rows of [chats] an arrival has lifted, to delete: gone, a reply sent afterwards can't put the conversation back in Archived. */
    fun lifted(profile: String, chats: Collection<ChatSummary>, view: SharedView): List<String> = chats.filter { chat ->
        archivesHere(chat.id) && row(view, chat.id, ARCHIVED)?.takeIf { it.value }?.at?.let { arrivedSince(chat, it) } == true
    }.map { PreferenceRows.key(profile, it.id, ARCHIVED) }

    // ---- Changes ----

    /** What a change writes: the merge's own fields first (a gone merge refuses them, and then nothing is written), then rows by key, null deleting one. */
    data class Change(val mergeFields: Map<String, JsonElement> = emptyMap(), val rows: List<Pair<String, JsonElement?>> = emptyList())

    /** Pin or unpin [id]: a merge's own field, or the conversation's row with it first in the pinned order ([order], that row now). */
    fun pin(profile: String, id: String, pinned: Boolean, merge: Boolean, order: JsonElement?): Change =
        if (merge) Change(mapOf(PINNED to JsonPrimitive(pinned)))
        else Change(rows = listOf(
            PreferenceRows.key(profile, id, PINNED) to if (pinned) PreferenceRows.on() else PreferenceRows.off(),
            PreferenceRows.pinnedOrderKey(profile) to PreferenceRows.pinnedOrder(order, id, pinned),
        ))

    /** Mute until [until] (null: until turned off), or unmute; unmuting a mute the service reports ([service], held now) sets that mute aside. */
    fun mute(profile: String, id: String, muted: Boolean, until: Instant?, merge: Boolean, service: ServiceMute?, now: Instant): Change =
        if (merge) Change(mapOf(MUTED to JsonPrimitive(muted), "MutedUntil" to (until?.takeIf { muted }?.let { JsonPrimitive(it.toString()) } ?: JsonNull)))
        else Change(rows = listOf(PreferenceRows.key(profile, id, MUTED) to when {
            muted -> PreferenceRows.on(until = until?.toEpochMilli())
            service?.holdsAt(now) == true -> PreferenceRows.off(setAside = service.key)
            else -> null
        }))

    /** Mark [id] unread, or take the mark off: a merge's own field, and taken off, its [members]' own marks too, as reading it takes them off (ReadClears). */
    fun markUnread(profile: String, id: String, unread: Boolean, merge: Boolean, members: List<String>, view: SharedView): Change =
        if (merge) Change(
            mapOf(MARKED_UNREAD to JsonPrimitive(unread)),
            if (unread) emptyList() else members.filter { row(view, it, MARKED_UNREAD)?.value == true }.map { PreferenceRows.key(profile, it, MARKED_UNREAD) to PreferenceRows.off() },
        )
        else Change(rows = listOf(PreferenceRows.key(profile, id, MARKED_UNREAD) to if (unread) PreferenceRows.on() else PreferenceRows.off()))

    /** Remind me later at [until], or call it off (null): the snooze row, and a merge's own field as well. */
    fun snooze(profile: String, id: String, until: Instant?, merge: Boolean): Change = Change(
        if (merge) mapOf("SnoozedUntil" to (until?.let { JsonPrimitive(it.toString()) } ?: JsonNull)) else emptyMap(),
        listOf(SharedKeys.Snooze.keyOf(profile, id) to until?.let { PreferenceRows.snooze(profile, id, it) }),
    )

    /** Archive Instagram's [id] on the person's devices from [now], or bring it back (the row goes). */
    fun archiveHere(profile: String, id: String, archived: Boolean, now: Instant): Change =
        Change(rows = listOf(PreferenceRows.key(profile, id, ARCHIVED) to if (archived) PreferenceRows.on(at = now.toEpochMilli()) else null))

    // ---- Reading the rows ----

    // A row of a version this one cannot read counts as none, as the PC reads it.
    private fun row(view: SharedView, chatId: String, setting: String): PreferenceRow? = view.preference(chatId, setting)?.takeIf { it.version == 1 }

    // Muted while this device's mute or the service's holds, until the later of their ends (until turned off beats a moment). The service's mute shows
    // unless that very mute was set aside (a Muted row that is off and names it).
    private fun muteOf(chat: ChatSummary, view: SharedView, now: Instant): Pair<Boolean, Instant?> {
        val row = row(view, chat.id, MUTED)
        val own = row?.takeIf { it.value && (it.until == null || it.until > now.toEpochMilli()) }?.let { true to it.until?.let(Instant::ofEpochMilli) }
        val service = chat.serviceMute?.takeIf { it.holdsAt(now) && !(row?.value == false && row.until == it.key) }?.let { true to it.until }
        return when {
            own != null && service != null -> true to if (own.second == null || service.second == null) null else maxOf(own.second!!, service.second!!)
            else -> own ?: service ?: (false to null)
        }
    }

    // Held until someone else's message comes after it. A row without its moment is no archive: every device writes one.
    private fun archivedHere(chat: ChatSummary, view: SharedView): Boolean {
        if (!archivesHere(chat.id)) return false
        val at = row(view, chat.id, ARCHIVED)?.takeIf { it.value }?.at ?: return false
        return !arrivedSince(chat, at)
    }

    // Whether someone else's message came after [archivedAt] (Unix ms). Outgoing, hidden, deleted and system lines are not arrivals.
    private fun arrivedSince(chat: ChatSummary, archivedAt: Long): Boolean =
        chat.preview?.takeIf { !it.isOutgoing && !it.isHidden && !it.isDeleted && it.type != "system" }?.timestamp?.isAfter(Instant.ofEpochMilli(archivedAt)) == true

    private const val PINNED = "Pinned"
    private const val MUTED = "Muted"
    private const val MARKED_UNREAD = "MarkedUnread"
    private const val ARCHIVED = "Archived"
}
