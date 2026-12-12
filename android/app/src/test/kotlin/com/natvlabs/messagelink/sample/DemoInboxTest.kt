package com.natvlabs.messagelink.sample

import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Scheduled
import com.natvlabs.messagelink.model.Status
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/**
 * The demo: the live inbox's own code over the made-up server in the app (SampleServer), with nothing on the network. These hold what a hand-made
 * sample could not do: older pages, the other side's receipts and answers, a message's own options and their edit and delete, reminders and mutes
 * that end, labels made from nowhere, merges and Send later.
 */
class DemoInboxTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val server = SampleServer(scope, SampleServer.Pace(100, 100, 200))
    private val inbox = LiveInbox(scope, server, "0.1-test")

    @After
    fun stop() {
        inbox.close()
        server.close()
        scope.cancel()
    }

    private suspend fun until(what: String, condition: (List<Chat>) -> Boolean): List<Chat> = try {
        withTimeout(10_000) { inbox.chats.first(condition) }
    } catch (e: Exception) {
        throw AssertionError("$what never held; last: ${inbox.chats.value.joinToString { "${it.id}=${it.messages.size}/${it.unread}" }}", e)
    }

    private fun List<Chat>.of(id: String) = single { it.id == id }

    private suspend fun started(): List<Chat> {
        inbox.start()
        return until("the demo's list") { list -> list.any { it.id.startsWith("merged:") } && list.any { it.id == SampleWorld.messenger("danielle") && it.draft != null } }
    }

    @Test
    fun listsWhatTheSampleHolds() = runBlocking<Unit> {
        val list = started()
        val becca = list.single { it.title == "Becca" }
        assertTrue("Becca is one merged, pinned conversation", becca.merged && becca.pinned)
        assertEquals(listOf("Family"), becca.labels.map { it.name })
        assertEquals("Sounds good, I'll bring the", list.of(SampleWorld.messenger("danielle")).draft)
        val book = list.of(SampleWorld.google("book"))
        assertTrue("Book club has a reminder", book.snoozed && book.snoozedUntil != null)
        assertTrue(list.of(SampleWorld.google("landlord")).archived)
        val tommy = until("Tommy's message for later") { l -> l.of(SampleWorld.messenger("tommy")).messages.any { it.scheduledFor != null } }.of(SampleWorld.messenger("tommy"))
        assertEquals(Scheduled.Waiting, tommy.messages.single { it.scheduledFor != null }.scheduled)
    }

    @Test
    fun opensOlderPagesAndSendsAreAnswered() = runBlocking<Unit> {
        started()
        val leoId = SampleWorld.messenger("tommy")
        inbox.open(leoId)
        val opened = until("Tommy opened") { l -> l.of(leoId).loaded }.of(leoId)
        assertTrue("more lies behind the first page", opened.olderAvailable)
        val first = opened.messages.size
        inbox.loadOlder(leoId).join()
        until("the older page") { l -> l.of(leoId).messages.size > first }
        // A send walks the service's words, and the made-up person answers it.
        val local = inbox.send(leoId, "Dinner tomorrow?", opened.members.first(), null).ids.single()
        until("the send read") { l -> l.of(leoId).messages.any { it.id == local && it.status == Status.Read } }
        until("Tommy's answer") { l -> l.of(leoId).messages.any { !it.outgoing && (it.body as? Body.Text)?.text == "Sounds good!" } }
    }

    @Test
    fun aSendOfYoursCanBeEditedAndDeleted() = runBlocking<Unit> {
        started()
        val samId = SampleWorld.messenger("danielle")
        inbox.open(samId)
        val danielle = until("Danielle opened") { l -> l.of(samId).loaded }.of(samId)
        val local = inbox.send(samId, "See you Friday", danielle.members.first(), null).ids.single()
        val sent = until("the send delivered") { l -> l.of(samId).messages.any { it.id == local && (it.status == Status.Delivered || it.status == Status.Read) } }
            .of(samId).messages.single { it.id == local }
        val options = inbox.actionOptions(samId, sent.id)
        assertNotNull(options)
        assertTrue("edit and delete are offered on your own Messenger message", options!!.canEdit && options.canDeleteForMe && options.canDeleteForEveryone)
        assertEquals(LiveInbox.Edited.Done, inbox.editMessage(samId, sent.id, "See you Friday", "See you Saturday"))
        until("the edit") { l -> l.of(samId).messages.any { it.edited && (it.body as? Body.Text)?.text == "See you Saturday" } }
        val edited = inbox.chats.value.of(samId).messages.single { it.edited }
        assertTrue(inbox.deleteMessage(samId, edited.id, forEveryone = false))
        until("the delete") { l -> l.of(samId).messages.none { it.edited } }
        // Someone else's message offers no edit.
        val theirs = inbox.chats.value.of(samId).messages.first { !it.outgoing }
        assertFalse(inbox.actionOptions(samId, theirs.id)!!.canEdit)
    }

    /** Send later with a photo in the demo: drawn from the start, taken back whole with Edit, and sent with its words at its time. */
    @Test
    fun keepsAPhotoForLater() = runBlocking<Unit> {
        started()
        withTimeout(10_000) { inbox.canScheduleFiles.first { it } }
        val tommy = SampleWorld.messenger("tommy")
        val chat = inbox.chats.value.of(tommy)
        val photo = com.natvlabs.messagelink.model.OutgoingFile("cake.png", "image/png", ByteArray(2048) { (it % 7).toByte() }, 300, 200)
        inbox.schedule(tommy, "For Sunday", Instant.now().plusSeconds(3600), chat.members.first(), null, listOf(photo))
        val kept = until("kept with its photo") { l -> l.of(tommy).messages.any { it.scheduled == Scheduled.Waiting && it.scheduledFiles.size == 1 && (it.body as? Body.Text)?.text == "For Sunday" } }
            .of(tommy).messages.single { it.scheduledFiles.size == 1 }
        val tile = kept.scheduledFiles.single().body as Body.Photo
        assertTrue(photo.bytes.contentEquals(inbox.picture(tile.picture!!, inline = true)))
        val taken = inbox.editScheduled(kept.id, tommy)!!
        assertEquals("For Sunday", taken.text)
        assertTrue(photo.bytes.contentEquals(taken.files.single().bytes))
        until("taken back") { l -> l.of(tommy).messages.none { it.id == kept.id } }
        inbox.open(tommy)
        inbox.schedule(tommy, "Happy birthday", Instant.now().plusMillis(800), chat.members.first(), null, listOf(photo))
        until("sent with its photo at its time") { l ->
            l.of(tommy).messages.any { it.scheduledFor == null && it.outgoing && (it.body as? Body.Photo)?.caption == "Happy birthday" }
        }
    }

    /** A recording kept for later goes at its time as Send now sends one (SendPlan): the recording, then the words as their own message. */
    @Test
    fun aRecordingForLaterSendsItsWordsApart() = runBlocking<Unit> {
        started()
        withTimeout(10_000) { inbox.canScheduleFiles.first { it } }
        val tommy = SampleWorld.messenger("tommy")
        val chat = inbox.chats.value.of(tommy)
        inbox.open(tommy)
        val recording = com.natvlabs.messagelink.model.OutgoingFile("voice.m4a", "audio/mp4", ByteArray(2048) { (it % 5).toByte() }, voiceSeconds = 3.0)
        inbox.schedule(tommy, "Listen to this", Instant.now().plusMillis(800), chat.members.first(), null, listOf(recording))
        val sent = until("sent at its time, the words after") { l ->
            l.of(tommy).messages.any { it.scheduledFor == null && it.outgoing && (it.body as? Body.Text)?.text == "Listen to this" }
        }.of(tommy).messages
        val words = sent.indexOfLast { it.outgoing && (it.body as? Body.Text)?.text == "Listen to this" }
        assertTrue("the recording first", sent.indexOfLast { it.outgoing && it.body is Body.VoiceNote } in 0 until words)
    }

    /** A server below protocol 37 keeps Send later's words alone, so the phone offers it with no files. */
    @Test
    fun anOlderServerKeepsWordsAloneForLater() = runBlocking<Unit> {
        val older = SampleServer(scope, SampleServer.Pace(100, 100, 200), protocol = 36)
        val olderInbox = LiveInbox(scope, older, "0.1-test")
        try {
            olderInbox.start()
            withTimeout(10_000) { olderInbox.canSchedule.first { it } }
            withTimeout(10_000) { olderInbox.link.first { it is com.natvlabs.messagelink.protocol.Link.Connected && it.version == 36 } }
            assertFalse(olderInbox.canScheduleFiles.value)
        } finally {
            olderInbox.close()
            older.close()
        }
    }

    @Test
    fun remindersAndMutesEndAtTheirTime() = runBlocking<Unit> {
        started()
        val dad = SampleWorld.google("dad")
        val soon = Instant.now().plusMillis(1_500)
        inbox.snooze(dad, soon)
        inbox.setMuted(dad, true, soon)
        until("snoozed and muted") { l -> l.of(dad).let { it.snoozed && it.muted } }
        Thread.sleep(2_000)
        // Drawn again by anything that changes the list: past their time, neither holds.
        inbox.setMarkedUnread(dad, true)
        until("woken and unmuted") { l -> l.of(dad).let { !it.snoozed && !it.muted && it.markedUnread } }
    }

    /** The app away and back (its connection let go, InboxStore.setForeground): what the made-up people did meanwhile comes in the replay. */
    @Test
    fun whatHappenedWhileAwayComesBack() = runBlocking<Unit> {
        started()
        val dad = SampleWorld.google("dad")
        inbox.open(dad)
        val chat = until("Dad opened") { l -> l.of(dad).loaded }.of(dad)
        inbox.send(dad, "Leaving now", chat.members.first(), null)
        until("the send") { l -> l.of(dad).messages.any { it.outgoing && (it.body as? Body.Text)?.text == "Leaving now" } }
        inbox.stop()
        Thread.sleep(800)
        inbox.session.start()
        until("Dad's answer, after coming back") { l -> l.of(dad).messages.any { !it.outgoing && (it.body as? Body.Text)?.text == "Sounds good!" } }
    }

    @Test
    fun labelsMergesAndSendLater() = runBlocking<Unit> {
        started()
        inbox.createLabel("Trips", "purple", null)
        withTimeout(10_000) { while (inbox.labels().none { it.name == "Trips" }) kotlinx.coroutines.delay(20) }
        val courtney = SampleWorld.instagram("courtney")
        val jess = SampleWorld.instagram("jess")
        inbox.merge(listOf(courtney, jess), "Courtney and Jess")
        until("the new merge") { l -> l.any { it.merged && it.title == "Courtney and Jess" } && l.none { it.id == courtney } }
        val dad = SampleWorld.google("dad")
        val chat = inbox.chats.value.of(dad)
        inbox.schedule(dad, "Running late", Instant.now().plusMillis(800), chat.members.first(), null)
        until("kept for later") { l -> l.of(dad).messages.any { it.scheduledFor != null && (it.body as? Body.Text)?.text == "Running late" } }
        until("sent at its time") { l -> l.of(dad).messages.any { it.scheduledFor == null && (it.body as? Body.Text)?.text == "Running late" } }
    }
}
