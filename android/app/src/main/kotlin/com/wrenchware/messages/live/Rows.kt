package com.wrenchware.messages.live

import com.wrenchware.messages.model.Scheduled
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.Iso
import com.wrenchware.messages.protocol.RowJson
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.KSerializer
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.MapSerializer
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.jsonPrimitive
import java.time.Instant

// The shared rows the phone draws from, in the shapes the PC writes them (src/MessageLink.Presentation/Services: MergedConversations, LabelStore,
// ComposerDrafts, ReadHereMarks; src/MessageLink.Backends/Services/LocalChatPreferenceStore), read with RowJson (PascalCase).

/** A merged conversation (MergedConversation): 2 to 8 provider conversations shown as one, with the merge's own settings. */
@Serializable
data class MergeRow(
    val id: String = "",
    val title: String = "",
    /** The members as they were last seen, so a member not listed yet can still be drawn. */
    val members: List<ChatSummary> = emptyList(),
    val archived: Boolean = false,
    val pinned: Boolean = false,
    val muted: Boolean = false,
    val markedUnread: Boolean = false,
    val snoozedUntil: Iso? = null,
    val sendingRoute: RouteChoice? = null,
    val mutedUntil: Iso? = null,
    val pinnedRoute: PinnedRoute? = null,
)

/** The service the person last chose to send with (ManualSendingRoute); a newer arrival elsewhere clears it. */
@Serializable
data class RouteChoice(val chatId: String = "", val chosenAt: Iso? = null)

/** "Always send with" this member (PinnedSendingRoute). */
@Serializable
data class PinnedRoute(val chatId: String = "", val pinnedAt: Iso? = null)

@Serializable
data class LabelRow(val id: String = "", val name: String = "", val color: String = "blue")

/** The labels in the order they were made, and which each conversation wears, by the id the list shows (a provider chat, or merged:...). */
@Serializable
data class LabelBook(val labels: List<LabelRow> = emptyList(), val assignments: Map<String, List<String>> = emptyMap())

/** A conversation's unsent words (SavedDraft). */
@Serializable
data class DraftRow(val text: String = "", val replyId: String? = null, val replyPreview: String? = null)

/** One per-conversation setting made on a device (LocalChatPreferenceStore.Entry): times in Unix milliseconds. */
@Serializable
data class PreferenceRow(val version: Int = 1, val value: Boolean = false, val at: Long? = null, val until: Long? = null)

/**
 * A message the server keeps to send later (ScheduledSend). [state] and [reason] are names (protocol 38, ScheduledRowJson): state waiting, sending (on its
 * way: nothing takes it back) or notSent; reason none, closed, offline, refused, late, account, scheduling, moved or unconfirmed. [files] (protocol 37): the
 * photos and files it carries, of which the first [sentFiles] went, and the words too when [textSent] (a message sent part of the way, held as not sent).
 */
@Serializable
data class ScheduledRow(
    val id: String = "",
    val chatId: String = "",
    val text: String = "",
    val due: Iso = Instant.EPOCH,
    val replyToId: String? = null,
    val replyPreview: String? = null,
    val state: String = "waiting",
    val reason: String = "none",
    val files: List<com.wrenchware.messages.protocol.ScheduledFile> = emptyList(),
    val sentFiles: Int = 0,
    val textSent: Boolean = false,
) {
    /** The files still to go, each with its place in [files] (which names it to the server). */
    val filesLeft: List<Pair<Int, com.wrenchware.messages.protocol.ScheduledFile>> get() = files.withIndex().drop(sentFiles).map { it.index to it.value }
    /** The words still to go: none once they went. */
    val textLeft: String get() = if (textSent) "" else text

    /** How the message is drawn and worded (scheduledWords). A reason the phone does not know is drawn as not sent. */
    val status: Scheduled get() = when (state) {
        "sending" -> Scheduled.Sending
        "notSent" -> when (reason) {
            // Not sent with no reason: held by a restore before its time (ServerScheduledSends.HeldByRestore).
            "none" -> Scheduled.NotSentRestored
            "closed" -> Scheduled.NotSentClosed
            "offline" -> Scheduled.NotSentOffline
            "refused" -> Scheduled.NotSentRefused
            "late" -> Scheduled.NotSentLate
            "account" -> Scheduled.NotSentAccount
            "unconfirmed" -> Scheduled.Unconfirmed
            else -> Scheduled.NotSent
        }
        else -> if (reason == "scheduling") Scheduled.Scheduling else Scheduled.Waiting
    }
}

/**
 * The server's record of a send its service refused ([state] "failed") or whose outcome it can't tell ("unknown"), from any device (SharedUnsettledSend):
 * no words, only where and when. [scheduledId]: one the server fired from Send later. Removed for every device by outbox.dismiss.
 */
@Serializable
data class UnsettledRow(
    val operationId: String = "",
    val chatId: String = "",
    val state: String = "",
    val createdAt: Iso = Instant.EPOCH,
    val scheduledId: String? = null,
) {
    val refused get() = state == "failed"
}

/**
 * A prompt the server sends to a Hermes thread on the same days at the same time (RepeatingSend), written by it alone. [days] has bit 0 for Sunday through
 * bit 6 for Saturday; [minute] is minutes after midnight in the server's own time zone. [lastOutcome]: "sending", "sent", "skipped" or "failed".
 */
@Serializable
data class RepeatRow(
    val id: String = "",
    val chatId: String = "",
    val text: String = "",
    val days: Int = 0,
    val minute: Int = 0,
    val createdAt: Iso? = null,
    val nextDue: Iso? = null,
    val lastAt: Iso? = null,
    val lastOutcome: String? = null,
) {
    val time: java.time.LocalTime get() = java.time.LocalTime.of((minute / 60).coerceIn(0, 23), minute % 60)

    /** "Weekdays at 7:00 AM · Morning brief", the time as [clock] writes one. */
    fun summary(clock: (java.time.LocalTime) -> String): String = "${RepeatDays.text(days)} at ${clock(time)} · ${text.lineSequence().first().trim()}"
}

/** The days of a repeat as the PC's RepeatRule names them, and the masks its choices stand for (bit 0 Sunday). */
object RepeatDays {
    const val EVERY_DAY = 0b111_1111
    const val WEEKDAYS = 0b011_1110
    const val WEEKENDS = 0b100_0001

    fun bitOf(day: java.time.DayOfWeek) = 1 shl (day.value % 7)

    /** Monday first, as the week is written here. */
    val week: List<java.time.DayOfWeek> = java.time.DayOfWeek.entries

    /** "Every day", "Weekdays", "Weekends", or the short names in week order ("Mon, Wed"). */
    fun text(days: Int, locale: java.util.Locale = java.util.Locale.getDefault()): String = when (days and EVERY_DAY) {
        EVERY_DAY -> "Every day"
        WEEKDAYS -> "Weekdays"
        WEEKENDS -> "Weekends"
        else -> week.filter { days and bitOf(it) != 0 }.joinToString(", ") { it.getDisplayName(java.time.format.TextStyle.SHORT, locale) }
    }
}

/** What the shared rows say, read for one profile; [messengerScope] is the signed-in Messenger account's one-way scope (DraftOwners), null when unknown. */
class SharedView(private val rows: Map<String, JsonElement>, private val profile: String?, private val messengerScope: String? = null) {
    private fun <T> read(category: String, id: String, serializer: KSerializer<T>): T? {
        val key = SharedKeys.keyOf(profile ?: return null, category, id)
        return rows[key]?.let { runCatching { RowJson.decodeFromJsonElement(serializer, it) }.getOrNull() }
    }

    val merges: List<MergeRow> by lazy {
        read(SharedKeys.Merges, SharedKeys.MergesRow, ListSerializer(MergeRow.serializer()))?.filter { it.members.size in 2..8 } ?: emptyList()
    }

    val labels: LabelBook by lazy { read(SharedKeys.Labels, SharedKeys.LabelsRow, LabelBook.serializer()) ?: LabelBook() }

    /** Pinned conversations in the order the person put them, by the id the list shows. */
    val pinnedOrder: List<String> by lazy { read(SharedKeys.Preferences, SharedKeys.PinnedOrderRow, ListSerializer(String.serializer())) ?: emptyList() }

    /** Read on this or another device while the service could not be told (private reading), until the moment named. */
    val readHere: Map<String, Instant> by lazy {
        read(SharedKeys.Preferences, SharedKeys.ReadHereRow, MapSerializer(String.serializer(), com.wrenchware.messages.protocol.InstantSerializer)) ?: emptyMap()
    }

    /** A conversation's draft with words in it: what the list shows as its draft (a reply alone shows none, as on the PC). */
    fun draft(chatId: String): DraftRow? = draftRow(chatId)?.takeIf { it.text.isNotBlank() }

    // Each conversation's row read once a view: the list asks for the words and the reply of every conversation, and a key is a hash to work out. Safe
    // to read from any thread, as one view is kept for as long as the rows do not change (LiveInbox.shared).
    private class Read(val row: DraftRow?)
    private val drafts = java.util.concurrent.ConcurrentHashMap<String, Read>()

    /**
     * A conversation's draft: words, or a reply chosen with or without them (ComposerDrafts.IsEmpty: a row with neither is none). A Messenger
     * conversation's is filed under its account as well (DraftOwners.FileUnder), so another Messenger account signed in later never shows it; while the
     * account is not known there is none to find.
     */
    fun draftRow(chatId: String): DraftRow? = drafts.getOrPut(chatId) { Read(readDraft(chatId)) }.row

    private fun readDraft(chatId: String): DraftRow? {
        val base = profile ?: return null
        val filed = if (chatId.startsWith("messenger:")) base + "\nowner:" + (messengerScope ?: return null) else base
        val value = rows[SharedKeys.keyOf(filed, SharedKeys.Draft, chatId)] ?: return null
        return runCatching { RowJson.decodeFromJsonElement(DraftRow.serializer(), value) }.getOrNull()?.takeIf { it.text.isNotEmpty() || it.replyId != null }
    }

    /** Whether reading [word]'s conversations is kept from the service. No row means private: the safe answer while nothing has been chosen. */
    fun readsPrivately(word: String): Boolean {
        // Hermes is told of no read: its reads are kept on the server alone, so there is nothing to keep from it.
        if (word !in SharedKeys.PrivateReadingWords) return false
        val key = SharedKeys.keyOf(profile ?: return true, SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + word)
        return rows[key]?.let { runCatching { it.jsonPrimitive.booleanOrNull }.getOrNull() } ?: true
    }

    /** A per-conversation setting ("Pinned", "Muted", "MarkedUnread", "Archived"): its row is keyed hash then setting, as the PC keys it. */
    fun preference(chatId: String, setting: String): PreferenceRow? {
        val key = SharedKeys.keyOf(profile ?: return null, SharedKeys.ChatPreference, chatId) + "." + setting
        return rows[key]?.let { runCatching { RowJson.decodeFromJsonElement(PreferenceRow.serializer(), it) }.getOrNull() }
    }


    /** When "Remind me later" brings [chatId] back (SharedRows.SnoozeKey: {Version, Profile, ChatId, Until}); null when none is set. */
    fun snooze(chatId: String): Instant? {
        val key = SharedKeys.keyOf(profile ?: return null, SharedKeys.Snooze, chatId)
        val row = rows[key] as? kotlinx.serialization.json.JsonObject ?: return null
        val until = (row["Until"] as? kotlinx.serialization.json.JsonPrimitive)?.content ?: return null
        return runCatching { java.time.OffsetDateTime.parse(until).toInstant() }.getOrNull()
    }

    /** The messages the server keeps for later, each with its row's key: only a row under the key its own id gives it here (the PC's whole-list row and another profile's are not). */
    val scheduled: List<Pair<String, ScheduledRow>> by lazy {
        val base = profile ?: return@lazy emptyList()
        rows.entries.filter { it.key.startsWith(SharedKeys.Scheduled + ":") }.mapNotNull { (key, value) ->
            val row = runCatching { RowJson.decodeFromJsonElement(ScheduledRow.serializer(), value) }.getOrNull() ?: return@mapNotNull null
            if (row.id.isEmpty() || row.chatId.isEmpty() || key != SharedKeys.keyOf(base, SharedKeys.Scheduled, row.id)) null else key to row
        }
    }

    /** The server's repeating prompts, each with its row's key: only a row under the key its own id gives it here, as the scheduled ones are read. */
    val repeats: List<Pair<String, RepeatRow>> by lazy {
        val base = profile ?: return@lazy emptyList()
        rows.entries.filter { it.key.startsWith(SharedKeys.Repeat + ":") }.mapNotNull { (key, value) ->
            val row = runCatching { RowJson.decodeFromJsonElement(RepeatRow.serializer(), value) }.getOrNull() ?: return@mapNotNull null
            if (row.id.isEmpty() || row.chatId.isEmpty() || key != SharedKeys.keyOf(base, SharedKeys.Repeat, row.id)) null else key to row
        }
    }

    /**
     * The sends the server holds as refused or of unknown outcome (ServerUnsettledSends), from any device: only a row under the key its own operation id
     * gives it here (the PC's in-process whole-list row, refused:<H(profile, "unsettled")>, and another profile's are not the server's).
     */
    val unsettled: List<UnsettledRow> by lazy {
        val base = profile ?: return@lazy emptyList()
        rows.entries.filter { it.key.startsWith(SharedKeys.Refused + ":") }.mapNotNull { (key, value) ->
            val row = runCatching { RowJson.decodeFromJsonElement(UnsettledRow.serializer(), value) }.getOrNull() ?: return@mapNotNull null
            if (row.operationId.isEmpty() || row.chatId.isEmpty() || key != SharedKeys.keyOf(base, SharedKeys.Refused, row.operationId)) null else row
        }
    }

    /** The saved messages of the accounts [scopes] names (account id to its scope now), newest saved first (SavedRows). Filed by scope, not by profile. */
    fun saved(scopes: Map<String, String>, reader: SavedRows.Reader = SavedRows.Reader()): List<SavedRows.Saved> = reader.list(rows, scopes)

    /** The photo chosen for [id] (AvatarRows), on any device; null when none was. */
    fun avatar(id: String): AvatarRows.Choice? {
        val key = AvatarRows.key(profile ?: return null, id)
        return AvatarRows.choiceOf(key, rows[key] ?: return null)
    }

    /** Whether any name was given (NameRows): without one, the list draws each conversation without looking any up. */
    val hasNames: Boolean by lazy { rows.keys.any { it.startsWith(SharedKeys.ContactName + ":") } }

    /** The name given to [id] (NameRows), on any device; null when none was. */
    fun name(id: String): String? = NameRows.nameOf(rows[NameRows.key(profile ?: return null, id)])

    /** The picture of the photo row [key]; null when it is gone or unreadable. */
    fun avatarBytes(key: String): ByteArray? = if (key.startsWith(AvatarRows.CATEGORY + ":")) AvatarRows.bytesOf(rows[key]) else null

    val known get() = profile != null
}
