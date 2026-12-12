package com.natvlabs.messagelink.car

import com.natvlabs.messagelink.live.KeptConversation
import com.natvlabs.messagelink.live.MergeEdits
import com.natvlabs.messagelink.live.OfflineInbox
import com.natvlabs.messagelink.live.PreferenceRows
import com.natvlabs.messagelink.live.ReadState
import com.natvlabs.messagelink.live.Remembered
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.JsonPrimitive
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant

class CarConversationsTest {
    private fun at(minute: Long) = Instant.parse("2026-10-19T12:00:00Z").plusSeconds(minute * 60)
    private fun message(chat: String, id: String, minute: Long, outgoing: Boolean = false) =
        ChatMessage(id = id, chatId = chat, text = id, timestamp = at(minute), isOutgoing = outgoing)
    private fun chat(id: String, minute: Long, unread: Int = 0, outgoing: Boolean = false) =
        ChatSummary(id = id, title = id, network = "Google Messages", unreadCount = unread, lastActivity = at(minute), preview = message(id, "$id-last", minute, outgoing))

    @Test fun newestFirstLimitedAndHidingArchivedSpamAndReadOnly() {
        val kept = Remembered(listOf(
            chat("gmessages:a", 1), chat("gmessages:b", 5), chat("gmessages:c", 3),
            chat("gmessages:archived", 9).copy(isArchived = true), chat("gmessages:spam", 8).copy(isSpam = true),
            chat("gmessages:readonly", 7).copy(isReadOnly = true), chat("gmessages:empty", 6).copy(preview = null),
        ))
        assertEquals(listOf("gmessages:b", "gmessages:c"), CarConversations.pick(OfflineInbox(kept), limit = 2).map { it.chat.id })
    }

    @Test fun keptMessagesComeOldestFirstWithTheNewerPreviewAfterThemAndAtMostFive() {
        val kept = Remembered(listOf(chat("gmessages:a", 20, unread = 1)))
        val older = (1L..7L).map { message("gmessages:a", "m$it", it) }
        val picked = CarConversations.pick(OfflineInbox(kept)) { KeptConversation(older.reversed()) }.single()
        assertEquals(listOf("m4", "m5", "m6", "m7", "gmessages:a-last"), picked.messages.map { it.id })
        assertTrue(picked.unread)
        // Without a kept conversation, its newest message alone.
        assertEquals(listOf("gmessages:a-last"), CarConversations.pick(OfflineInbox(kept)).single().messages.map { it.id })
    }

    @Test fun theListsLineFollowsTheThreadsRule() {
        val older = listOf(message("gmessages:a", "m1", 1), message("gmessages:a", "m2", 2).copy(sortKey = "5"))
        // A stand-in (the service's own wording, such as "Sent a photo") is never drawn as a message.
        val standIn = Remembered(listOf(chat("gmessages:a", 3).copy(preview = message("gmessages:a", "google-direct:preview:a", 3))))
        assertEquals(listOf("m1", "m2"), CarConversations.pick(OfflineInbox(standIn)) { KeptConversation(older) }.single().messages.map { it.id })
        // At the same minute as the newest kept message, only a line after it by sort key.
        val before = Remembered(listOf(chat("gmessages:a", 2).copy(preview = message("gmessages:a", "line", 2).copy(sortKey = "4"))))
        assertEquals(listOf("m1", "m2"), CarConversations.pick(OfflineInbox(before)) { KeptConversation(older) }.single().messages.map { it.id })
        val after = Remembered(listOf(chat("gmessages:a", 2).copy(preview = message("gmessages:a", "line", 2).copy(sortKey = "6"))))
        assertEquals(listOf("m1", "m2", "line"), CarConversations.pick(OfflineInbox(after)) { KeptConversation(older) }.single().messages.map { it.id })
    }

    @Test fun ownNewestMessageIsNotUnread() {
        val kept = Remembered(listOf(chat("gmessages:a", 2, unread = 3, outgoing = true)))
        assertFalse(CarConversations.pick(OfflineInbox(kept)).single().unread)
    }

    private val profile = SharedKeys.profileOf("car-space")!!

    @Test fun markedUnreadCountsAsThePhonesListDoesUntilReadInTheCar() {
        // Two conversations marked unread on a device (MarkedUnread rows); a flag the service reports is no mark (ConversationPreferences).
        val first = chat("gmessages:a", 2)
        val device = chat("gmessages:b", 1)
        val flagged = chat("gmessages:c", 0).copy(isMarkedUnread = true)
        val marks = listOf(first, device).associate { PreferenceRows.key(profile, it.id, "MarkedUnread") to PreferenceRows.on() }
        val kept = Remembered(listOf(first, device, flagged), shared = marks, profile = profile)
        assertEquals(listOf(true, true, false), CarConversations.pick(OfflineInbox(kept)).map { it.unread })
        // Read in the car: read there until something newer arrives, though the mark itself stays for the phone and PC.
        val readInCar = mapOf(first.id to at(2))
        assertEquals(listOf(false, true, false), CarConversations.pick(OfflineInbox(kept), readHere = readInCar).map { it.unread })
        val newer = kept.copy(chats = listOf(chat("gmessages:a", 3), device, flagged))
        assertTrue(CarConversations.pick(OfflineInbox(newer), readHere = readInCar).first().unread)
    }

    @Test fun theCarsOwnReadCoversTheServicesCount() {
        val kept = Remembered(listOf(chat("gmessages:a", 2, unread = 2)))
        assertFalse(CarConversations.pick(OfflineInbox(kept), readHere = mapOf("gmessages:a" to at(2))).single().unread)
        assertTrue(CarConversations.pick(OfflineInbox(kept), readHere = mapOf("gmessages:a" to at(1))).single().unread)
    }

    @Test fun archivedHereIsLeftOutUntilSomethingArrivesAfterIt() {
        val instagram = chat("instagram:a", 5).copy(network = "Instagram")
        val archived = mapOf(PreferenceRows.key(profile, instagram.id, "Archived") to PreferenceRows.on(at = at(6).toEpochMilli()))
        val kept = Remembered(listOf(instagram, chat("gmessages:b", 1)), shared = archived, profile = profile)
        assertEquals(listOf("gmessages:b"), CarConversations.pick(OfflineInbox(kept)).map { it.chat.id })
        val wrote = kept.copy(chats = listOf(chat("instagram:a", 7).copy(network = "Instagram"), chat("gmessages:b", 1)))
        assertEquals(listOf("instagram:a", "gmessages:b"), CarConversations.pick(OfflineInbox(wrote)).map { it.chat.id })
        // Only a service that cannot archive itself has an archive here: Google Messages' row is the PC's own business.
        val google = Remembered(listOf(chat("gmessages:c", 5)), shared = mapOf(PreferenceRows.key(profile, "gmessages:c", "Archived") to PreferenceRows.on(at = at(6).toEpochMilli())), profile = profile)
        assertEquals(1, CarConversations.pick(OfflineInbox(google)).size)
    }

    @Test fun aMergeMarkedUnreadShowsOnItsNewestMember() {
        val older = chat("gmessages:a", 1)
        val newest = chat("instagram:a", 3).copy(network = "Instagram")
        val key = SharedKeys.Merges.keyOf(profile)
        val merge = MergeEdits.create(null, "merged:a", "A", listOf(older, newest).map(MergeEdits::snapshot))
        val marked = MergeEdits.set(merge, "merged:a", mapOf("MarkedUnread" to JsonPrimitive(true)), at(4))
        val kept = Remembered(listOf(older, newest), shared = mapOf(key to marked), profile = profile)
        val shown = CarConversations.pick(OfflineInbox(kept)).single()
        assertEquals("instagram:a", shown.chat.id)
        assertTrue(shown.unread)
        assertFalse(CarConversations.pick(OfflineInbox(kept), readHere = mapOf(newest.id to at(3))).single().unread)
        assertFalse(CarConversations.pick(OfflineInbox(kept.copy(shared = mapOf(key to merge)))).single().unread)
        // A member marked unread before the merge marks the whole merge, so the member the car shows for it.
        val memberMarked = kept.copy(shared = mapOf(key to merge, PreferenceRows.key(profile, older.id, "MarkedUnread") to PreferenceRows.on()))
        assertTrue(CarConversations.pick(OfflineInbox(memberMarked)).single().unread)
        // So does one older than the rows the head keeps: the phone's list still shows the merge marked.
        assertTrue(CarConversations.pick(OfflineInbox(memberMarked.copy(chats = listOf(newest)))).single().unread)
    }

    @Test fun aConversationInTwoMergesStaysOutWhereEitherLeavesItOut() {
        // Merge rows from two devices can name the same member: an archived merge keeps it out, and so does a merge where another member is newer.
        val a = chat("gmessages:a", 3, unread = 1)
        val b = chat("gmessages:b", 1)
        val c = chat("gmessages:c", 2)
        val key = SharedKeys.Merges.keyOf(profile)
        val archived = MergeEdits.set(MergeEdits.create(null, "merged:ab", "AB", listOf(a, b).map(MergeEdits::snapshot)), "merged:ab", mapOf("Archived" to JsonPrimitive(true)), at(4))
        val both = kotlinx.serialization.json.JsonArray((archived as kotlinx.serialization.json.JsonArray) +
            (MergeEdits.create(null, "merged:ac", "AC", listOf(a, c).map(MergeEdits::snapshot)) as kotlinx.serialization.json.JsonArray))
        val kept = Remembered(listOf(a, b, c), shared = mapOf(key to both), profile = profile)
        assertEquals(2, OfflineInbox(kept).merged.size)
        assertEquals(emptyList<String>(), CarConversations.pick(OfflineInbox(kept)).map { it.chat.id })
    }

    /** An older member still unread holds its merge unread, and the car's own Mark as read covers the whole merge until something newer arrives. */
    @Test fun theCarsReadOfAMergeCoversEveryMember() {
        val older = chat("gmessages:a", 1, unread = 2)
        val newest = chat("instagram:a", 3).copy(network = "Instagram")
        val merge = MergeEdits.create(null, "merged:a", "A", listOf(older, newest).map(MergeEdits::snapshot))
        val kept = Remembered(listOf(older, newest), shared = mapOf(SharedKeys.Merges.keyOf(profile) to merge), profile = profile)
        val shown = CarConversations.pick(OfflineInbox(kept)).single()
        assertEquals(newest.id, shown.chat.id)
        assertTrue(shown.unread)
        assertFalse(CarConversations.pick(OfflineInbox(kept), readHere = mapOf(newest.id to at(3))).single().unread)
        val newer = kept.copy(chats = listOf(older.copy(lastActivity = at(4)), newest))
        assertTrue(CarConversations.pick(OfflineInbox(newer), readHere = mapOf(newest.id to at(3))).single().unread)
    }

    /** A missed call on Google Voice after the texts holds the merge unread, as the list folds it in, though the car lists no call record. */
    @Test fun aMissedCallTheListFoldsInHoldsTheMergeUnread() {
        val people = listOf(ChatParticipant("me", "Me", isSelf = true), ChatParticipant("p", "Person"))
        fun voice(id: String, minute: Long) = chat(id, minute).copy(network = "Google Voice", accountId = "me", type = "single", participants = people)
        val texts = chat("gmessages:a", 1)
        val voiceTexts = voice("gvoice:me:t.a", 2)
        val call = voice("gvoice:me:c.a", 5).let { it.copy(isCallHistory = true, unreadCount = 1, preview = it.preview!!.copy(callKind = "missed")) }
        val merge = MergeEdits.create(null, "merged:a", "A", listOf(texts, voiceTexts).map(MergeEdits::snapshot))
        val kept = Remembered(listOf(texts, voiceTexts, call), shared = mapOf(SharedKeys.Merges.keyOf(profile) to merge), profile = profile)
        val shown = CarConversations.pick(OfflineInbox(kept)).single()
        assertEquals(voiceTexts.id, shown.chat.id)
        assertTrue(shown.unread)
    }

    /**
     * The car's Mark as read on a merge tells each member a read reaches that has something unread, up to the message the car reads it to (both
     * MergedConversation's, merge-read-cases.json); the car's own marks are not something to tell.
     */
    @Test fun theCarsReadOfAMergeTellsEveryUnreadMember() {
        val older = chat("gmessages:a", 1, unread = 2)
        val read = chat("messenger:a", 2).copy(network = "Messenger")
        val newest = chat("instagram:a", 3).copy(network = "Instagram")
        val merge = MergeEdits.create(null, "merged:a", "A", listOf(older, read, newest).map(MergeEdits::snapshot))
        val kept = Remembered(listOf(older, read, newest), shared = mapOf(SharedKeys.Merges.keyOf(profile) to merge), profile = profile)
        val shown = CarConversations.pick(OfflineInbox(kept)).single()
        assertEquals(newest.id, shown.chat.id)
        assertEquals(listOf(ReadState.Ask(older.id, "${older.id}-last")), shown.reads)
        // A member marked unread on a device is told too, as the phone tells it.
        val marked = kept.copy(shared = kept.shared + (PreferenceRows.key(profile, read.id, "MarkedUnread") to PreferenceRows.on()))
        assertEquals(listOf(older.id, read.id), CarConversations.pick(OfflineInbox(marked)).single().reads.map { it.chatId })
        // Nothing unread is told nothing, the car's own read included; the merge's own mark is cleared by the read's clearing (ReadClears).
        val allRead = kept.copy(chats = listOf(older.copy(unreadCount = 0), read, newest))
        assertEquals(emptyList<ReadState.Ask>(), CarConversations.pick(OfflineInbox(allRead)).single().reads)
        // A member with nothing to tell has its kept copy, read from storage, left closed: only the member shown and the one still unread are opened.
        val opened = ArrayList<String>()
        CarConversations.pick(OfflineInbox(kept)) { opened += it; null }
        assertEquals(setOf(newest.id, older.id), opened.toSet())
        assertEquals(listOf(older.id), CarConversations.pick(OfflineInbox(kept), readHere = mapOf(older.id to at(1), newest.id to at(3))).single().reads.map { it.chatId })
    }

    /** A Google Voice conversation the merge folds in (the person's texts beside a call record it names) is shown inside the merge, as on the phone's list. */
    @Test fun aVoiceConversationTheMergeFoldsInIsNotListedApart() {
        val people = listOf(ChatParticipant("me", "Me", isSelf = true), ChatParticipant("p", "Person"))
        fun voice(id: String, minute: Long, unread: Int = 0) = chat(id, minute, unread).copy(network = "Google Voice", accountId = "me", type = "single", participants = people)
        val texts = chat("gmessages:a", 1)
        val call = voice("gvoice:me:c.a", 2).let { it.copy(isCallHistory = true, preview = it.preview!!.copy(callKind = "missed")) }
        val voiceTexts = voice("gvoice:me:t.a", 3, unread = 1)
        val merge = MergeEdits.create(null, "merged:a", "A", listOf(texts, call).map(MergeEdits::snapshot))
        val kept = Remembered(listOf(texts, call, voiceTexts), shared = mapOf(SharedKeys.Merges.keyOf(profile) to merge), profile = profile)
        val shown = CarConversations.pick(OfflineInbox(kept)).single()
        // The newest member the car can reply to stands for it.
        assertEquals(voiceTexts.id, shown.chat.id)
        assertTrue(shown.merged)
        assertTrue(shown.unread)
    }

    /** A member archived on its own service stays in its merge, as on the phone's list: only the merge's own archive leaves the merge out. */
    @Test fun onlyTheMergesOwnArchiveLeavesItOut() {
        val older = chat("gmessages:a", 1)
        val newest = chat("messenger:a", 3).copy(network = "Messenger", isArchived = true)
        val key = SharedKeys.Merges.keyOf(profile)
        val merge = MergeEdits.create(null, "merged:a", "A", listOf(older, newest).map(MergeEdits::snapshot))
        val kept = Remembered(listOf(older, newest), shared = mapOf(key to merge), profile = profile)
        assertEquals(listOf(newest.id), CarConversations.pick(OfflineInbox(kept)).map { it.chat.id })
        val bothArchived = kept.copy(chats = listOf(older.copy(isArchived = true), newest))
        assertEquals(listOf(newest.id), CarConversations.pick(OfflineInbox(bothArchived)).map { it.chat.id })
        val mergeArchived = kept.copy(shared = mapOf(key to MergeEdits.set(merge, "merged:a", mapOf("Archived" to JsonPrimitive(true)), at(4))))
        assertEquals(emptyList<String>(), CarConversations.pick(OfflineInbox(mergeArchived)).map { it.chat.id })
    }

    /** A conversation not merged reads itself up to its newest incoming message, read or not, as before. */
    @Test fun aConversationNotMergedReadsItself() {
        val kept = Remembered(listOf(chat("gmessages:a", 2)))
        val shown = CarConversations.pick(OfflineInbox(kept)).single()
        assertEquals(listOf(ReadState.Ask("gmessages:a", "gmessages:a-last")), shown.reads)
        assertFalse(shown.merged)
    }
}
