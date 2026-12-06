package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.RowJson
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.time.Instant

/** The rules the phone's shared edits keep as the PC keeps them (SharedEdits.kt), on fixed rows: no server. Run by android/Test-Protocol.ps1. */
class SharedEditsTest {
    @Test fun addedAccountDraftsDoNotUseTheLegacyOwner() {
        val a = "messenger:account:" + "a".repeat(32) + ":same"
        val b = "messenger:account:" + "b".repeat(32) + ":same"
        val first = DraftRows.key("sample", a, null)
        org.junit.Assert.assertNotNull(first)
        assertEquals(first, DraftRows.key("sample", a, "another-legacy-owner"))
        org.junit.Assert.assertNotEquals(first, DraftRows.key("sample", b, null))
        assertEquals(null, DraftRows.key("sample", "messenger:same", null))
    }

    private val now = Instant.parse("2026-10-17T12:00:00Z")

    private fun chat(id: String, network: String, account: String, person: String) = ChatSummary(
        id = id, accountId = account, title = person, network = network, type = "single", lastActivity = now,
        participants = listOf(ChatParticipant(person, person, isSelf = false), ChatParticipant("me", "Me", isSelf = true)), participantCount = 2,
    )

    private val grandmaTexts = chat("gvoice:me:t.grandma", "Google Voice", "gvoice:me", "p:+15550177")
    private val grandmaCalls = chat("gvoice:me:c.grandma", "Google Voice", "gvoice:me", "p:+15550177")
    private val grandmaGoogle = chat("google-direct:grandma", "Google Messages", "google-direct:paired", "p:grandma")
    private val dad = chat("google-direct:dad", "Google Messages", "google-direct:paired", "p:dad")
    private val dadVoice = chat("gvoice:me:t.dad", "Google Voice", "gvoice:me", "p:+15550100")

    private val merge = "merged:00112233445566778899aabbccddeeff"
    private fun merged(): JsonElement = MergeEdits.create(null, merge, "Grandma", listOf(grandmaGoogle, grandmaTexts).map(MergeEdits::snapshot))

    private fun refusal(block: () -> Unit) = assertThrows(EditRefused::class.java) { block() }.message

    @Test
    fun aGoogleVoicePersonMergedOnceIsRefusedElsewhere() {
        // Grandma's call records are her Voice history too: another merge cannot take them, in the PC's words.
        assertEquals(MergeEdits.VOICE_MERGED, refusal { MergeEdits.create(merged(), "merged:1", "", listOf(grandmaCalls, dad).map(MergeEdits::snapshot)) })
        // Nor this one by its Add (the PC takes them in by itself).
        assertEquals(MergeEdits.VOICE_MERGED, refusal { MergeEdits.add(merged(), merge, listOf(MergeEdits.snapshot(grandmaCalls)), now, emptyList(), emptyList()) })
        // Someone else's Voice history is free.
        val dads = MergeEdits.create(merged(), "merged:2", "Dad", listOf(dad, dadVoice).map(MergeEdits::snapshot))
        assertEquals(2, MergeEdits.groups(dads).size)
        // A conversation merged by name is refused as the PC refuses it.
        assertEquals(MergeEdits.ALREADY_MERGED, refusal { MergeEdits.create(merged(), "merged:3", "", listOf(grandmaTexts, dad).map(MergeEdits::snapshot)) })
    }

    @Test
    fun theConversationsAMergeHoldsByItsVoicePersonAreKnown() {
        val merges = RowJson.decodeFromJsonElement(ListSerializer(MergeRow.serializer()), merged())
        assertEquals(setOf(grandmaCalls.id), MergeEdits.mergedVoiceHistories(merges, listOf(grandmaCalls, grandmaTexts, grandmaGoogle, dad, dadVoice)))
        assertEquals(emptySet<String>(), MergeEdits.mergedVoiceHistories(emptyList(), listOf(grandmaCalls)))
    }

    /**
     * The PC's merged row takes its time from the newest member with something to show: Messenger dates a thread with no messages by its activity and
     * gives it no snippet, so a newer empty member does not move the time of a Voice member's last text.
     */
    @Test
    fun aMergesTimeIsItsNewestMemberWithSomethingToShow() {
        val text = grandmaTexts.copy(lastActivity = now.minusSeconds(60), preview = ChatMessage(id = "t", chatId = grandmaTexts.id, text = "See you"))
        val empty = grandmaGoogle.copy(lastActivity = now)
        val counts = { member: ChatSummary -> member.unreadCount }
        assertEquals(now.minusSeconds(60), MergeEdits.lastActivity(listOf(empty, text), counts))
        assertEquals(now, MergeEdits.lastActivity(listOf(empty.copy(unreadCount = 1), text), counts))
        // Unread the service still counts but this device read privately shows nothing, as the PC presents it.
        assertEquals(now.minusSeconds(60), MergeEdits.lastActivity(listOf(empty.copy(unreadCount = 1), text)) { 0 })
        assertEquals(now, MergeEdits.lastActivity(listOf(empty.copy(preview = ChatMessage(id = "p", chatId = empty.id, isDeleted = true)), text), counts))
        val metaAi = ChatMessage(id = "m", chatId = "messenger:me:t", senderId = "fb:156025504001094")
        assertEquals(now, MergeEdits.lastActivity(listOf(empty.copy(preview = metaAi), text), counts))
        assertEquals(now, MergeEdits.lastActivity(listOf(empty, text.copy(preview = null)), counts))
        assertEquals(null, MergeEdits.lastActivity(listOf(empty.copy(lastActivity = null), text.copy(preview = null, lastActivity = null)), counts))
    }

    /** The PC's ReadThrough and Counts: an old call record does not hold a merged person bold, and opening the merge does not mark each one read. */
    @Test
    fun oldCallRecordsAreSettledByWhatTheTextsAreReadThrough() {
        val read = grandmaGoogle.copy(lastActivity = now)
        val unreadText = grandmaTexts.copy(unreadCount = 1, lastActivity = now.minusSeconds(60))
        val oldCall = grandmaCalls.copy(unreadCount = 2, isCallHistory = true, lastActivity = now.minusSeconds(3600))
        val sameMoment = grandmaCalls.copy(id = "gvoice:me:c2.grandma", unreadCount = 1, isCallHistory = true, lastActivity = now)
        val newCall = grandmaCalls.copy(id = "gvoice:me:c3.grandma", unreadCount = 1, isCallHistory = true, lastActivity = now.plusSeconds(60))
        val spam = grandmaTexts.copy(id = "gvoice:me:spam", unreadCount = 1, isSpam = true, lastActivity = now.plusSeconds(120))
        val members = listOf(read, unreadText, oldCall, sameMoment, newCall, spam)
        // Read through Google's newest: the unread Voice text and spam say nothing about it, and a member only the merge row holds says nothing either.
        assertEquals(now, MergeEdits.readThrough(members, { true }) { it.unreadCount })
        assertEquals(null, MergeEdits.readThrough(members, { it != read.id }) { it.unreadCount })
        val through = MergeEdits.readThrough(members, { true }) { it.unreadCount }
        assertEquals(listOf(oldCall.id, sameMoment.id), members.filter { MergeEdits.settled(it, through) }.map { it.id })
        assertEquals(false, MergeEdits.settled(unreadText, through))
        assertEquals(false, MergeEdits.settled(oldCall, null))
        // Opening it reads the texts, so only the call newer than all of them is marked on Google Voice; spam is never marked from a merge.
        assertEquals(listOf(read.id, unreadText.id, newCall.id), MergeEdits.toMarkRead(members).map { it.id })
    }

    @Test
    fun displayMembersIncludeVoiceHistoryOnlyForTheSameAccountAndPeople() {
        val current = grandmaTexts.copy(unreadCount = 1)
        val call = grandmaCalls.copy(unreadCount = 2, isCallHistory = true)
        val otherAccount = call.copy(id = "gvoice:other:call", accountId = "gvoice:other")
        val spam = call.copy(id = "gvoice:me:spam", isSpam = true)
        val group = call.copy(id = "gvoice:me:group", type = "group")
        val sameName = call.copy(id = "gvoice:me:other-person", participants = dadVoice.participants)
        val known = listOf(current, call, otherAccount, spam, group, sameName).associateBy { it.id }
        val merge = MergeRow(id = merge, members = listOf(grandmaGoogle.copy(unreadCount = 99, isMarkedUnread = true), grandmaTexts))
        val shown = MergeEdits.displayMembers(merge, known)
        assertEquals(listOf(grandmaGoogle.id, grandmaTexts.id, grandmaCalls.id), shown.map { it.id })
        assertEquals(0, shown.first().unreadCount)
        assertEquals(false, shown.first().isMarkedUnread)
        assertEquals(3, shown.sumOf { it.unreadCount })
        // Rendering does not add the inferred call to the row that editing writes back.
        assertEquals(2, merge.members.size)
        val onlyCallChosen = MergeEdits.displayMembers(MergeRow(members = listOf(grandmaGoogle, call)), known)
        assertEquals(setOf(grandmaGoogle.id, grandmaTexts.id, grandmaCalls.id), onlyCallChosen.map { it.id }.toSet())
    }

    @Test
    fun voicePeopleMatchExactParticipantMultiplicityWithoutMatchingNames() {
        val person = grandmaTexts.participants.first { it.isSelf != true }
        val repeated = grandmaTexts.copy(participants = listOf(person, person))
        assertEquals(false, MergeEdits.sameVoicePerson(repeated, grandmaCalls))
        assertEquals(true, MergeEdits.sameVoicePerson(repeated, grandmaCalls.copy(participants = listOf(person, person))))
        assertEquals(false, MergeEdits.sameVoicePerson(grandmaTexts.copy(participants = emptyList()), grandmaCalls.copy(participants = emptyList())))
    }

    @Test
    fun aMergeMadeAgainOverItselfIsDone() {
        // This phone's write taken and its answer lost: made again over the server's row, it is there already.
        val row = merged()
        assertEquals(row, MergeEdits.create(row, merge, "Grandma", listOf(grandmaGoogle, grandmaTexts).map(MergeEdits::snapshot)))
        assertEquals(row, MergeEdits.add(row, merge, listOf(MergeEdits.snapshot(grandmaTexts)), now, emptyList(), emptyList()))
    }

    @Test
    fun aReplyIsWordedAsThePcWordsIt() {
        fun message(text: String?, deleted: Boolean = false) = ChatMessage(id = "m", chatId = "google-direct:dad", senderId = "p:dad", timestamp = now, text = text, type = "text", isDeleted = deleted)
        assertEquals("Running late? See you at 6", DraftRows.replyPreview(message("Running late?\nSee you at 6\n")))
        assertEquals("Message deleted", DraftRows.replyPreview(message("gone", deleted = true)))
        assertEquals("x".repeat(160) + "…", DraftRows.replyPreview(message("x".repeat(161))))
        // A reply whose words weren't kept shows the PC's stand-in, drafts saved with the earlier wording included; kept words stay.
        assertEquals("Earlier message", DraftRows.shownPreview(null))
        assertEquals("Earlier message", DraftRows.shownPreview("Reply to an earlier message"))
        assertEquals("Dinner?", DraftRows.shownPreview("Dinner?"))
        // A draft with a reply and no words is still a draft; with neither it is none.
        assertEquals(null, DraftRows.value(""))
        assertEquals("""{"Text":"","ReplyId":"m","ReplyPreview":"Photo"}""", DraftRows.value("", "m", "Photo").toString())
    }
}
