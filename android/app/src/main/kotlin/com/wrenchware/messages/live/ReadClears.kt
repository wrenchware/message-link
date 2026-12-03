package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.Methods
import com.wrenchware.messages.protocol.ProtocolSession
import com.wrenchware.messages.protocol.SharedKeys
import com.wrenchware.messages.protocol.SharedRow
import com.wrenchware.messages.protocol.SharedWrite
import com.wrenchware.messages.protocol.StateGetParams
import com.wrenchware.messages.protocol.StateGetResult
import com.wrenchware.messages.protocol.StatePutParams
import com.wrenchware.messages.protocol.StatePutResult
import com.wrenchware.messages.protocol.WireJson
import com.wrenchware.messages.protocol.paramsOf
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import java.time.Instant

/**
 * What reading a conversation clears on every device (the PC's MarkedUnread_Cleared and ChatMenu): its mark as unread and
 * its reminder, and for a merge the merge's own mark and reminder and each member's (a member marked unread before it was
 * merged would keep the merge bold). One rule for the open inbox (LiveInbox.clearOnRead, through its SharedWriter) and for
 * Mark as read from a notification or the car with the app closed ([clear], on that action's own connection): without the
 * latter, a conversation marked unread would stay bold on every device after it was read there.
 */
object ReadClears {
    class Plan(
        /** MarkedUnread rows to turn off: last writer wins. */
        val off: List<String>,
        /** Reminder rows to delete: last writer wins. */
        val unsnooze: List<String>,
        /** The merge's own fields to reset in the merges row, which is written only over the row it was made from; empty for none. */
        val mergeFields: Map<String, JsonElement>,
    ) {
        val isEmpty get() = off.isEmpty() && unsnooze.isEmpty() && mergeFields.isEmpty()
    }

    /** What reading [id] clears: [merge] is its merge row when [id] is a merge, and [members] its members then ([id] alone otherwise). */
    fun plan(view: SharedView, profile: String, id: String, merge: MergeRow?, members: List<String>, now: Instant): Plan {
        val off = ArrayList<String>()
        val unsnooze = ArrayList<String>()
        fun own(chatId: String) {
            if (view.preference(chatId, MARKED_UNREAD)?.value == true) off += PreferenceRows.key(profile, chatId, MARKED_UNREAD)
            if (view.snooze(chatId)?.isAfter(now) == true) unsnooze += PreferenceRows.snoozeKey(profile, chatId)
        }
        if (merge == null) {
            own(id)
            return Plan(off, unsnooze, emptyMap())
        }
        // The merge's own reminder row goes whenever the merge names one, run out or not, as the merge's field is cleared with it.
        if (merge.snoozedUntil != null || view.snooze(id) != null) unsnooze += PreferenceRows.snoozeKey(profile, id)
        members.forEach(::own)
        return Plan(off, unsnooze, mergeFields(merge))
    }

    private fun mergeFields(merge: MergeRow): Map<String, JsonElement> = buildMap {
        if (merge.markedUnread) put(MARKED_UNREAD, JsonPrimitive(false))
        if (merge.snoozedUntil != null) put("SnoozedUntil", JsonNull)
    }

    /** What [clear] did, for the diary: the rows it wrote, and why it stopped short when it did. */
    data class Outcome(val cleared: Int, val stopped: String? = null)

    /** One call on the action's connection: [method], its params, and whether it changes anything. */
    fun interface Call {
        suspend operator fun invoke(method: String, params: JsonObject, mutating: Boolean): JsonElement
    }

    /**
     * Clears what reading [chatId] clears, from the server's rows as they are now, after a Mark as read from a notification or the car that the server took.
     * [chats]: the list kept on the phone, which says which conversations a merge holds (MergeEdits.displayMembers). Preference and reminder rows are written
     * whatever the server holds. The merges row only over the row read, and again over another device's that came first, up to [SharedWriter.REPLAYS] times
     * as the inbox's writer does; then it is let go, and so is anything the caller's time runs out on: never sent later, where it could take off a mark as
     * unread made after the read.
     */
    suspend fun clear(call: Call, profile: String, chats: Map<String, ChatSummary>, chatId: String, now: Instant): Outcome {
        val mergesKey = SharedKeys.keyOf(profile, SharedKeys.Merges, SharedKeys.MergesRow)
        var mergesRow = get(call, listOf(mergesKey))[mergesKey]
        val merges = SharedView(mergesRow?.value?.let { mapOf(mergesKey to it) }.orEmpty(), profile).merges
        // A notification names the member a message came to; the list (and the car) shows its merge.
        val merge = merges.firstOrNull { it.id == chatId } ?: merges.firstOrNull { m -> MergeEdits.displayMembers(m, chats).any { it.id == chatId } }
        val members = merge?.let { MergeEdits.displayMembers(it, chats).map { member -> member.id } } ?: listOf(chatId)
        val keys = members.flatMap { listOf(PreferenceRows.key(profile, it, MARKED_UNREAD), PreferenceRows.snoozeKey(profile, it)) } +
            listOfNotNull(merge?.let { PreferenceRows.snoozeKey(profile, it.id) })
        val rows = get(call, keys).mapValues { it.value.value!! }
        val plan = plan(SharedView(rows, profile), profile, merge?.id ?: chatId, merge, members, now)
        var cleared = 0
        val plain = plan.off.map { SharedWrite(it, PreferenceRows.off()) } + plan.unsnooze.map { SharedWrite(it, null) }
        if (plain.isNotEmpty()) cleared += put(call, plain).results.count { it.status == WRITTEN }
        if (merge == null || plan.mergeFields.isEmpty()) return Outcome(cleared)
        var losses = 0
        while (true) {
            val row = mergesRow ?: return Outcome(cleared, "merge_gone")
            // Made again over the row the server holds: another device may have cleared it already, or taken the merge apart.
            val group = SharedView(mapOf(mergesKey to row.value!!), profile).merges.firstOrNull { it.id == merge.id } ?: return Outcome(cleared, "merge_gone")
            val fields = mergeFields(group)
            if (fields.isEmpty()) return Outcome(cleared)
            val next = MergeEdits.set(row.value, merge.id, fields, now)
            val result = put(call, listOf(SharedWrite(mergesKey, next, row.rev))).results.firstOrNull { it.key == mergesKey }
            when (result?.status) {
                WRITTEN -> return Outcome(cleared + 1)
                "conflict" -> {
                    if (++losses > SharedWriter.REPLAYS) return Outcome(cleared, "busy")
                    val current = result.current
                    mergesRow = when {
                        current == null || current.deleted -> null
                        current.sizeOnly -> get(call, listOf(mergesKey))[mergesKey]
                        else -> current
                    }
                }
                else -> return Outcome(cleared, result?.status ?: "unanswered")
            }
        }
    }

    // The rows that hold a value; a deleted row or one not there is none.
    private suspend fun get(call: Call, keys: List<String>): Map<String, SharedRow> =
        WireJson.decodeFromJsonElement(StateGetResult.serializer(), call(Methods.StateGet, paramsOf(StateGetParams(keys)), false))
            .rows.filter { !it.deleted && it.value != null }.associateBy { it.key }

    // Each put under its own id, sent once: one whose answer is lost is not sent again.
    private suspend fun put(call: Call, writes: List<SharedWrite>): StatePutResult =
        WireJson.decodeFromJsonElement(StatePutResult.serializer(), call(Methods.StatePut, paramsOf(StatePutParams(ProtocolSession.newOperationId(), writes)), true))

    private const val MARKED_UNREAD = "MarkedUnread"
    private const val WRITTEN = "written"
}
