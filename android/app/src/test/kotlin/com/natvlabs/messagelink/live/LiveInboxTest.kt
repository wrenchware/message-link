package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Scheduled
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.NetworkJoin
import com.natvlabs.messagelink.protocol.ServerAddress
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.launch
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.util.Collections
import java.util.concurrent.TimeUnit

/**
 * The live inbox against the sample-data server, on a desktop JVM (android/Test-Protocol.ps1): what the screens are handed after joining, opening a
 * merged conversation, sending into it and being answered, and reading.
 */
class LiveInboxTest {
    private var server: Process? = null
    private val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var folder: File
    private var port = 0
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    @Before
    fun start() {
        val path = System.getenv("MESSAGES_SAMPLE_SERVER")
        assumeTrue("MESSAGES_SAMPLE_SERVER names no sample server; run android/Test-Protocol.ps1", path != null && File(path).exists())
        folder = Files.createTempDirectory("messages-sample-live").toFile()
        launch(path, 0)
    }

    // The sample server on [at] (0: any free port, read from what it says), on this test's folder.
    private fun launch(path: String, at: Int, vararg options: String) {
        lines.clear()
        port = 0
        val process = ProcessBuilder(path, "--data", folder.absolutePath, "--port", at.toString(), *options).redirectErrorStream(true).start()
        server = process
        Thread { process.inputStream.bufferedReader().forEachLine { lines.add(it) } }.apply { isDaemon = true }.start()
        val clock = System.nanoTime()
        while (port == 0) {
            lines.toList().firstNotNullOfOrNull { Regex("wss://127\\.0\\.0\\.1:(\\d+)").find(it)?.groupValues?.get(1)?.toInt() }?.let { port = it }
            check(System.nanoTime() - clock < TimeUnit.SECONDS.toNanos(30)) { "The sample server did not start" }
            Thread.sleep(20)
        }
    }

    // The sample server again on the same folder (a joined device stays joined, and so do its list revisions), on [at] (0: any free port).
    private fun relaunch(at: Int, vararg options: String) {
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        launch(System.getenv("MESSAGES_SAMPLE_SERVER")!!, at, *options)
    }

    @After
    fun stop() {
        Pushed.live?.let(Pushed::detach)
        scope.cancel()
        server?.destroy()
        server?.waitFor(5, TimeUnit.SECONDS)
        if (::folder.isInitialized) folder.deleteRecursively()
    }

    private suspend fun joined(name: String = "Pixel 10"): SavedServer {
        val address = ServerAddress("127.0.0.1", port)
        // The finish code said for this request, not one said before it (a second device joins in the same run).
        val from = lines.size
        val device = NetworkJoin.join(address, name, "0.1-test", {}, finishCode = {
            withTimeout(5000) {
                var code: String? = null
                while (code == null) {
                    code = lines.toList().drop(from).firstNotNullOfOrNull { Regex("finish code ([A-Z0-9]{3}-[A-Z0-9]{3})").find(it)?.groupValues?.get(1) }
                    if (code == null) delay(10)
                }
                code
            }
        }, keep = {})
        return SavedServer(address, device.deviceId, device.pin, device.token)
    }

    private suspend fun LiveInbox.until(what: String, condition: (List<Chat>) -> Boolean): List<Chat> = try {
        withTimeout(10_000) { chats.first(condition) }
    } catch (e: Exception) {
        throw AssertionError("$what never held; last: ${chats.value.joinToString { "${it.id}=${it.messages.size}/${it.unread}" }}", e)
    }

    @Test
    fun drawsMergesSendsAndReads() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val first = inbox.until("the inbox") { list -> list.any { it.id.startsWith("merged:") } }
        val becca = first.single { it.title == "Becca" }
        assertTrue("Becca is one merged conversation", becca.merged && first.none { it.id == "google-direct:becca" || it.id == "instagram:sample:chat:becca" })
        assertEquals(2, becca.unread)
        assertEquals(listOf("Family"), becca.labels.map { it.name })
        assertEquals("Sounds good, I'll bring the", first.single { it.id == "messenger:danielle" }.draft)
        // Not opened yet: only its newest message, which is what the screen draws before the history comes, never each member's newest with a gap between.
        assertEquals(listOf(becca.messages.maxOf { it.time }), becca.messages.map { it.time }.distinct())
        // Opened: both members' history in one thread, and read (Google tells its service; Instagram has no row, so it is private and told nothing).
        inbox.open(becca.id)
        val opened = inbox.until("Becca opened and read") { list -> list.single { it.id == becca.id }.let { it.loaded && it.unread == 0 } }.single { it.id == becca.id }
        assertTrue(opened.messages.map { it.service }.toSet().size == 2)
        assertTrue(opened.messages.any { (it.body as? Body.Photo)?.picture != null })
        // Sent: its row at once, under the id the screen keeps, then delivered and read under the same id, and Becca's answer after it. Every word it
        // shows on the way is written down: Sending first (a receipt alone is not Sent, as on the PC), and never a step back.
        val shown = java.util.Collections.synchronizedList(mutableListOf<Status>())
        val watching = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
            inbox.chats.collect { list ->
                list.firstOrNull { it.id == becca.id }?.messages?.firstOrNull { it.outgoing && (it.body as? Body.Text)?.text == "On my way" }?.status
                    ?.let { if (shown.lastOrNull() != it) shown += it }
            }
        }
        val local = inbox.send(becca.id, "On my way", opened.members.first(), null).ids.single()
        inbox.until("the send's row") { list -> list.single { it.id == becca.id }.messages.any { it.id == local } }
        val read = inbox.until("the send read") { list -> list.single { it.id == becca.id }.messages.any { it.id == local && it.status == Status.Read } }
        watching.cancel()
        assertEquals("On my way", (read.single { it.id == becca.id }.messages.single { it.id == local }.body as Body.Text).text)
        val steps = listOf(Status.Sending, Status.Sent, Status.Delivered, Status.Read)
        assertEquals("first words $shown", Status.Sending, shown.first())
        assertTrue("never a step back: $shown", shown.zipWithNext().all { (a, b) -> steps.indexOf(b) > steps.indexOf(a) })
        inbox.until("Becca's answer") { list -> list.single { it.id == becca.id }.messages.last().let { !it.outgoing } }
        inbox.close()
    }

    /**
     * Opening a merged conversation says in the diary where its row's newest message now comes from, how its thread changed, and what each publishing was
     * for: kinds, counts and milliseconds, never a name, a word or an id.
     */
    @Test
    fun openingSaysWhatChangedInKindsAndCounts() = runBlocking {
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, joined(), "0.1-test", log = logs::add)
        inbox.start()
        val becca = inbox.until("the inbox") { list -> list.any { it.id.startsWith("merged:") } }.single { it.title == "Becca" }
        inbox.open(becca.id)
        inbox.until("Becca opened") { list -> list.single { it.id == becca.id }.loaded }
        said(logs, "her row drawn from her conversations") { it.startsWith("live row source changed why=open_") && it.contains(">held=") }
        said(logs, "her thread as it opened") { it.startsWith("thread changed why=open_") && it.contains(" service=merged ") && it.contains(" since_open_ms=") }
        inbox.keep()
        said(logs, "what publishing one row was for") { it.startsWith("perf publish_one ") && it.contains(" why=") && it.contains("open_page:") }
        val diary = logs.toList().filter { line -> listOf("thread ", "live row source ", "merge route ", "perf ").any { line.startsWith(it) } }
        for (line in diary) assertTrue(line, listOf("Becca", "becca", "google-direct", "instagram:", "merged:").none { line.contains(it) })
        inbox.close()
    }

    /**
     * What a person does to a conversation from the phone holds when the app is opened again, for every kind, merges included: Archive on Google,
     * Messenger, Voice, Instagram (on their devices) and a merge, Undo straight after, Mark as unread then read, Spam and Not spam, and Delete. A second
     * run of the inbox against the same server reads each back, as reopening the app does; then someone writing in the archived merge brings it back to
     * the inbox, as the PC does.
     */
    @Test
    fun conversationActionsHoldWhenTheAppOpensAgain() = runBlocking {
        val server = joined()
        val first = LiveInbox(scope, server, "0.1-test")
        first.start()
        val list = first.until("the inbox") { l -> l.any { it.id == "google-direct:landlord" } && l.any { it.title == "Becca" && it.merged } }
        val becca = list.single { it.title == "Becca" }.id
        val voice = list.first { !it.merged && it.members.singleOrNull()?.service == com.natvlabs.messagelink.model.Service.GoogleVoice }.id
        val instagram = list.first { !it.merged && it.members.singleOrNull()?.service == com.natvlabs.messagelink.model.Service.Instagram }.id
        val archived = listOf("google-direct:dad", "messenger:danielle", voice, instagram, becca)
        for (id in archived) assertTrue("archive $id", first.archive(id, true))
        first.until("all archived") { l -> archived.all { id -> l.single { it.id == id }.archived } }
        // Undo, straight after: back in the inbox.
        assertTrue(first.archive("google-direct:dad", false))
        first.until("Dad back") { l -> !l.single { it.id == "google-direct:dad" }.archived }
        first.setMarkedUnread("messenger:tommy", true)
        first.until("Tommy marked unread") { l -> l.single { it.id == "messenger:tommy" }.markedUnread }
        first.setMarkedUnread("messenger:tommy", false)
        first.until("Tommy read again") { l -> !l.single { it.id == "messenger:tommy" }.markedUnread }
        assertTrue(first.setSpam("google-direct:pharmacy", true))
        first.until("the pharmacy in spam") { l -> l.single { it.id == "google-direct:pharmacy" }.spam }
        // Block confirmed after Google filed the conversation in Spam (it does within seconds of a new text): still asked, as the menu offered it.
        assertTrue("block once in spam", first.setSpam("google-direct:pharmacy", true))
        assertTrue(first.setSpam("google-direct:pharmacy", false))
        assertTrue(first.deleteChat("google-direct:landlord"))
        first.until("Landlord gone") { l -> l.none { it.id == "google-direct:landlord" } }
        // The shared rows on their way before this run lets go.
        delay(1_500)
        first.close()

        val second = LiveInbox(scope, server, "0.1-test")
        second.start()
        val again = second.until("the actions, read back") { l ->
            val byId = l.associateBy { it.id }
            archived.filter { it != "google-direct:dad" }.all { byId[it]?.archived == true } && byId["google-direct:dad"]?.archived == false &&
                byId["messenger:tommy"]?.markedUnread == false && byId["google-direct:pharmacy"]?.spam == false && "google-direct:landlord" !in byId
        }
        assertTrue(again.single { it.id == "google-direct:pharmacy" }.spam.not())
        // Someone writes in the archived merge: the server returns it to the inbox, and the phone shows it.
        say("Becca Back in the inbox?")
        second.until("Becca back on her message") { l -> !l.single { it.id == becca }.archived }
        second.close()
    }

    @Test fun mergePickerIncludesArchivedCandidatesWithoutOpeningOrReadingChats() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val before = inbox.until("complete sample list") { list -> list.any { it.id == "google-direct:landlord" } }
        val unread = before.associate { it.id to it.unread }
        val options = inbox.mergeOptions("messenger:danielle").options
        assertTrue(options.any { it.chat.id == "google-direct:landlord" && it.chat.archived })
        assertTrue(options.none { it.chat.id == "messenger:danielle" || it.chat.group || it.chat.merged || it.chat.id == "google-direct:becca" })
        assertEquals(unread, inbox.chats.value.associate { it.id to it.unread })
        // The sample does not expose either archive source: keep local search available and say that server history wasn't searched.
        val found = inbox.historySearch.first("sample", null)
        assertTrue(found.hits.isEmpty())
        assertNotNull(found.warning)
        assertEquals(unread, inbox.chats.value.associate { it.id to it.unread })
        inbox.close()
    }

    /**
     * Danielle's Google Messages conversation from years ago is past the list, kept only among the server's saved Google conversations
     * (accounts.google.knownConversations). The merge picker offers and suggests it, as the PC's does; offering it lists, opens and reads nothing, and
     * merging it keeps every unread count and lists it inside the merge.
     */
    @Test fun mergePickerOffersSavedGoogleConversationsPastTheList() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val before = inbox.until("complete sample list") { list -> list.any { it.id == "google-direct:landlord" } }
        fun carried(list: List<Chat>) = list.any { chat -> chat.id == "google-direct:danielle-old" || chat.members.any { it.chatId == "google-direct:danielle-old" } }
        assertFalse("the list does not carry it", carried(before))
        val unread = before.associate { it.id to it.unread }
        val choices = inbox.mergeOptions("messenger:danielle")
        val saved = choices.options.single { it.chat.id == "google-direct:danielle-old" }
        assertEquals("Same name", saved.reason)
        assertTrue(saved.chat.archived)
        assertEquals(listOf("messenger:danielle"), choices.merge.map { it.id })
        assertFalse("offering it lists nothing", carried(inbox.chats.value))
        assertEquals(unread, inbox.chats.value.associate { it.id to it.unread })
        // A conversation offered, then deleted while the picker is open, is merged with nothing.
        assertTrue(choices.options.any { it.chat.id == "google-direct:landlord" })
        assertTrue(inbox.deleteChat("google-direct:landlord"))
        inbox.merge(listOf("messenger:danielle", "google-direct:landlord"), "Danielle").join()
        assertFalse(inbox.chats.value.any { chat -> chat.merged && chat.members.any { it.chatId == "messenger:danielle" } })
        inbox.merge(listOf("messenger:danielle", "google-direct:danielle-old"), "Danielle")
        val after = inbox.until("merged with the saved conversation") { list ->
            list.any { chat -> chat.merged && chat.members.map { it.chatId }.toSet() == setOf("messenger:danielle", "google-direct:danielle-old") }
        }
        assertEquals(unread - "messenger:danielle" - "google-direct:landlord", after.filter { it.id in unread && it.id != "messenger:danielle" }.associate { it.id to it.unread })
        inbox.close()
    }

    /** With the server gone, the picker still offers the conversations the phone has, within a few seconds, rather than waiting to reconnect. */
    @Test fun mergePickerOffersLoadedConversationsWithoutTheServer() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("complete sample list") { list -> list.any { it.id == "google-direct:landlord" } }
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val options = withTimeout(10_000) { inbox.mergeOptions("messenger:danielle") }.options
        assertTrue(options.any { it.chat.id == "google-direct:landlord" })
        assertTrue(options.none { it.chat.id == "google-direct:danielle-old" })
        inbox.close()
    }

    /** What the phone keeps (InboxCache), in memory: a desktop JVM has no Android keystore to seal it with. */
    private class Kept : InboxMemory, KeptFeed {
        @Volatile var kept: Remembered? = null
        override fun readHead() = kept?.let { InboxMemory.headOf(it) }
        override fun read() = kept
        override fun write(remembered: Remembered) { kept = remembered }
        override fun forget() { kept = null }
        val conversations = java.util.concurrent.ConcurrentHashMap<String, KeptConversation>()
        override fun readConversation(chatId: String) = conversations[chatId]
        override fun writeConversation(chatId: String, kept: KeptConversation) { conversations[chatId] = kept }
        override fun keepsConversation(chatId: String) = conversations.containsKey(chatId)
        @Volatile var sends: List<KeptSend> = emptyList()
        /** Holds a write of the sends until it is released, as a slow disk would. */
        @Volatile var slowSends: java.util.concurrent.CountDownLatch? = null
        override fun readSends() = sends
        @Volatile var sendsFail = false
        override fun writeSends(kept: List<KeptSend>) { slowSends?.await(); check(!sendsFail) { "disk" }; sends = kept }
        @Volatile var replies: List<KeptReply> = emptyList()
        override fun readReplies() = replies
        override fun writeReplies(kept: List<KeptReply>) { replies = kept }
        // As InboxCache takes a push's read on the phone: rows into the list, changes into the copies kept at their start; no start-over, listed or paged answer.
        override fun keepFed(result: com.natvlabs.messagelink.protocol.HistoryFeedResult, done: Pair<String, Set<String>?>?) {
            var kept = kept ?: return
            if (result.reset || done?.second != null || result.next != null) return
            for (row in result.rows) kept = Pushed.replacing(kept, row)
            for (change in result.changes) {
                val copy = conversations[change.chatId] ?: continue
                conversations[change.chatId] = ThreadCopy.taking(copy, change) ?: continue
            }
            if (done != null) kept = kept.copy(listRevision = done.first)
            this.kept = kept
        }
        override fun keepAdvanced(expected: Remembered?, change: (Remembered) -> Remembered): Boolean {
            val now = kept ?: return false
            if (now.feed != expected?.feed || now.position != expected?.position) return false
            kept = change(now)
            return true
        }
        override fun aheadSince(chatId: String) = conversations[chatId]?.takeIf { it.messages.isNotEmpty() }?.revision
        override fun keepAhead(chatId: String, since: String?, result: com.natvlabs.messagelink.protocol.HistorySyncResult): Boolean {
            conversations[chatId] = ThreadCopy.syncedKept(conversations[chatId], since, result) ?: return false
            return true
        }
    }

    /** [inbox] made the one pushes go to, and a push's read into it chosen as PushCatchUp chooses one. */
    private suspend fun pushTarget(inbox: LiveInbox, memory: Kept): PushTarget {
        Pushed.attach(inbox)
        return PushTarget.choose(memory) { true }
    }

    // Someone writes, as typed into the sample server's window: "<who> <words>".
    private fun say(line: String) {
        server!!.outputStream.apply { write((line + "\n").toByteArray()); flush() }
    }

    private suspend fun said(lines: List<String>, what: String, condition: (String) -> Boolean): String = try {
        withTimeout(10_000) { while (lines.toList().none(condition)) delay(20); lines.toList().first(condition) }
    } catch (e: Exception) {
        throw AssertionError("$what never said; said: ${lines.toList().takeLast(20)}", e)
    }

    /**
     * The list's newest conversations are kept ahead of opening them, from what the server holds (protocol 34), never Instagram's; the next list read finds
     * them kept and reads none again.
     */
    @Test
    fun theListsNewestConversationsAreKeptBeforeTheyAreOpened() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, saved, "0.1-test", memory, logs::add)
        inbox.start()
        val line = said(logs, "the walk ahead") { it.startsWith("live kept ahead ") }
        val kept = Regex("kept=(\\d+)").find(line)!!.groupValues[1].toInt()
        assertTrue("some kept: $line", kept > 0)
        assertEquals(line, kept, memory.conversations.size)
        assertTrue(memory.conversations.keys.none { it.startsWith("instagram:") })
        assertTrue(memory.conversations.values.all { it.revision != null && it.messages.isNotEmpty() })
        inbox.close()
        val againLogs = Collections.synchronizedList(mutableListOf<String>())
        val again = LiveInbox(scope, saved, "0.1-test", memory, againLogs::add)
        again.start()
        said(againLogs, "the next list read") { it.startsWith("live list feed ") }
        delay(500)
        assertTrue("nothing read again: ${againLogs.filter { it.startsWith("live kept ahead") }}", againLogs.none { it.startsWith("live kept ahead") && !it.contains("kept=0") })
        again.close()
    }

    @Test
    fun aRevisionUsesItsWholeCopyWhenTheHeadIsFromAnOlderWrite() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val first = LiveInbox(scope, saved, "0.1-test", memory)
        first.start()
        withTimeout(10_000) { while (memory.kept?.listRevision == null) delay(20) }
        first.close()
        val whole = memory.kept!!
        val dad = whole.chats.single { it.id == "google-direct:dad" }
        val old = dad.copy(unreadCount = 777)
        val gone = dad.copy(id = "google-direct:gone-from-whole")
        val oldHead = Remembered(listOf(old, gone), whole.shared, profile = whole.profile,
            feed = com.natvlabs.messagelink.protocol.FeedPosition("older-host-run", 1))
        val split = object : InboxMemory {
            override fun readHead() = oldHead
            override fun read() = whole
            override fun write(remembered: Remembered) {}
            override fun forget() {}
        }
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val next = LiveInbox(scope, saved, "0.1-test", split, logs::add)
        next.start()
        said(logs, "the retained revision's feed") { it.startsWith("live list feed ") && it.contains("reset=false") }
        val restored = next.chats.value
        assertEquals(dad.unreadCount, restored.single { it.id == dad.id }.unread)
        assertTrue(restored.none { it.id == gone.id })
        next.close()
    }

    /**
     * Mark old calls and voicemails read picks only Voice's call records still unread from before the cutoff, newest first: not a recent one, not one
     * already read, not a texting thread, not spam.
     */
    @Test
    fun oldCallRecordsAreVoicesUnreadCallsFromBeforeTheCutoff() = runBlocking {
        val saved = joined()
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val cutoff = java.time.Instant.parse("2026-10-19T00:00:00Z")
        fun row(id: String, at: String, unread: Int = 1, call: Boolean = true, spam: Boolean = false) = com.natvlabs.messagelink.protocol.ChatSummary(
            id = "gvoice:sample:$id", accountId = "gvoice:sample", title = "Synthetic $id", network = "Google Voice", type = "single",
            lastActivity = java.time.Instant.parse(at), unreadCount = unread, isCallHistory = call, isSpam = spam,
            preview = com.natvlabs.messagelink.protocol.ChatMessage(id = "message-$id", chatId = "gvoice:sample:$id", senderId = "someone", timestamp = java.time.Instant.parse(at), callKind = "missed"),
        )
        val rows = listOf(
            row("older", "2026-09-01T12:00:00Z"), row("old", "2026-10-10T12:00:00Z"), row("recent", "2026-10-25T12:00:00Z"),
            row("read", "2026-10-01T12:00:00Z", unread = 0), row("t.texts", "2026-10-01T12:00:00Z", call = false), row("spam", "2026-10-01T12:00:00Z", spam = true),
        )
        val inbox = LiveInbox(scope, saved, "0.1-test", Kept().apply { kept = Remembered(rows) })
        inbox.start()
        inbox.until("the kept rows") { list -> list.size == rows.size }
        assertEquals(listOf("gvoice:sample:old", "gvoice:sample:older"), inbox.oldCallRecords(cutoff))
        inbox.close()
    }

    /**
     * A Voice call answered, made or not picked up has no row of its own (the PC's IsQuietCall): not in Messages, Unread, Archive or a label,
     * and not counted unread, but found by searching. A missed call, a voicemail and a texting thread keep their rows.
     */
    @Test
    fun quietVoiceCallsHaveNoRowButAreFoundBySearching() = runBlocking {
        val saved = joined()
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val at = java.time.Instant.parse("2026-10-27T12:00:00Z")
        fun row(id: String, kind: String?, unread: Int = 0, call: Boolean = kind != null) = com.natvlabs.messagelink.protocol.ChatSummary(
            id = "gvoice:sample:$id", accountId = "gvoice:sample", title = "Synthetic $id", network = "Google Voice", type = "single",
            lastActivity = at, unreadCount = unread, isCallHistory = call,
            preview = com.natvlabs.messagelink.protocol.ChatMessage(id = "message-$id", chatId = "gvoice:sample:$id", senderId = "someone", timestamp = at,
                text = "Synthetic", type = if (call) "system" else "text", callKind = kind),
        )
        val rows = listOf(row("answered", "incoming", unread = 1), row("made", "outgoing"), row("unanswered", "unanswered"),
            row("missed", "missed", unread = 1), row("voicemail", "voicemail", unread = 1), row("t.texts", null, unread = 1))
        val inbox = LiveInbox(scope, saved, "0.1-test", Kept().apply { kept = Remembered(rows) })
        inbox.start()
        val chats = inbox.until("the kept rows") { list -> list.size == rows.size }
        val quiet = chats.filter { it.quietCall }.map { it.id }.toSet()
        assertEquals(setOf("gvoice:sample:answered", "gvoice:sample:made", "gvoice:sample:unanswered"), quiet)
        val listed = chats.filter { InboxViews.lists(it, InboxView.All) }.map { it.id }.toSet()
        assertEquals(setOf("gvoice:sample:missed", "gvoice:sample:voicemail", "gvoice:sample:t.texts"), listed)
        assertEquals(3, chats.count { InboxViews.lists(it, InboxView.Unread) })
        assertTrue(chats.filter { it.id in quiet }.all { InboxViews.lists(it, InboxView.All, searching = true) })
        val answered = chats.single { it.id == "gvoice:sample:answered" }
        assertFalse(InboxViews.lists(answered.copy(archived = true), InboxView.Archive))
        assertTrue(InboxViews.lists(answered.copy(archived = true), InboxView.Archive, searching = true))
        inbox.close()
    }

    /**
     * The surfaces outside the app (notifications, the car, the share sheet, a notification's actions) read the kept head through OfflineInbox: over one
     * head, its rows, names, unread, archive and merges are the live list's own.
     */
    @Test
    fun theOfflineInboxAnswersAsTheLiveListDraws() = runBlocking {
        val saved = joined()
        // Only the synthetic head is read: no connection can change it while the two are compared.
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val at = java.time.Instant.parse("2026-11-29T12:00:00Z")
        fun row(id: String, network: String, unread: Int = 0, group: Boolean = false, folded: String? = null, marked: Boolean = false,
            account: String = "account", person: String = "person:$id", call: Boolean = false): com.natvlabs.messagelink.protocol.ChatSummary {
            val people = if (group) listOf(com.natvlabs.messagelink.protocol.ChatParticipant("p1", "Synthetic one"), com.natvlabs.messagelink.protocol.ChatParticipant("p2", "Synthetic two"))
                else listOf(com.natvlabs.messagelink.protocol.ChatParticipant(person, "Synthetic $id"))
            return com.natvlabs.messagelink.protocol.ChatSummary(
                id = id, accountId = account, title = "Synthetic $id", network = network, type = if (group) "group" else "single", lastActivity = at, unreadCount = unread,
                isMarkedUnread = marked, mergedIntoChatId = folded, isCallHistory = call, participants = people, participantCount = people.size,
                preview = com.natvlabs.messagelink.protocol.ChatMessage(id = "message:$id", chatId = id, senderId = people.first().id, timestamp = at, text = "Synthetic",
                    type = if (call) "call" else "text", callKind = if (call) "missed" else null),
            )
        }
        val named = row("google-direct:named", "Google Messages", unread = 2)
        val group = row("google-direct:group", "Google Messages", unread = 1, group = true)
        val archivedHere = row("instagram:archived", "Instagram", unread = 1)
        val markedHere = row("google-direct:marked", "Google Messages")
        val markedThere = row("messenger:marked", "Messenger", marked = true)
        val folded = row("google-direct:folded", "Google Messages", folded = "google-direct:named")
        val first = row("google-direct:first", "Google Messages")
        val second = row("messenger:second", "Messenger", unread = 3)
        val voice = row("gvoice:sample:t.voice", "Google Voice", account = "gvoice:sample", person = "voice-person")
        // Not named in the merge row: the list folds a Voice conversation of a member's person into its merge (MergedConversation).
        val call = row("gvoice:sample:call", "Google Voice", unread = 1, account = "gvoice:sample", person = "voice-person", call = true)
        val chats = listOf(named, group, archivedHere, markedHere, markedThere, folded, first, second, voice, call)
        val profile = com.natvlabs.messagelink.protocol.SharedKeys.profileOf("synthetic-offline-space")!!
        val mergesKey = com.natvlabs.messagelink.protocol.SharedKeys.Merges.keyOf(profile)
        val shared = mapOf(
            mergesKey to MergeEdits.create(null, "merged:synthetic", "Synthetic merged", listOf(first, second, voice).map(MergeEdits::snapshot)),
            NameRows.key(profile, AvatarRows.idOf(named)) to NameRows.value("Given name")!!,
            NameRows.key(profile, AvatarRows.personId(group.network, "p2")) to NameRows.value("Given member")!!,
            // A merge member named on its own: the merge keeps its name, the member carries its.
            NameRows.key(profile, AvatarRows.idOf(first)) to NameRows.value("Given first")!!,
            PreferenceRows.key(profile, archivedHere.id, "Archived") to PreferenceRows.on(at = at.plusSeconds(60).toEpochMilli()),
            PreferenceRows.key(profile, markedHere.id, "MarkedUnread") to PreferenceRows.on(),
            // A member marked unread before the merge marks the merge (ConversationPreferences.ofMerge).
            PreferenceRows.key(profile, second.id, "MarkedUnread") to PreferenceRows.on(),
        )
        val head = Remembered(chats, shared = shared, profile = profile)
        val inbox = LiveInbox(scope, saved, "0.1-test", Kept().apply { kept = head })
        inbox.start()
        val live = inbox.until("the kept rows") { list -> list.size == 7 }.associateBy { it.id }
        inbox.close()
        val offline = OfflineInbox(head)

        val merge = offline.merged.single()
        val members = merge.ids
        val drawn = live.getValue(merge.id)
        assertEquals(drawn.title, merge.merge.title)
        assertEquals(drawn.archived, merge.merge.archived)
        assertTrue(drawn.markedUnread && offline.markedUnread(merge))
        assertEquals(drawn.sourceChatIds.toSet(), members.toSet())
        assertTrue(call.id in members)
        // A member named on any device is drawn with that name and says so, as Add to contacts asks (contactOffers); the others are as the service names them.
        val given = drawn.members.single { it.chatId == first.id }
        assertEquals("Given first", given.title)
        assertTrue(given.customName)
        assertTrue(drawn.members.filter { it.chatId != first.id }.none { it.customName })
        // A member's id or the merge's own gives the whole merge, as ConversationNotifications clears it.
        assertEquals(setOf(merge.id) + drawn.sourceChatIds, offline.merges.of(call.id).toSet())
        assertEquals(offline.merges.of(first.id).toSet(), offline.merges.of(merge.id).toSet())
        // Every other kept conversation is a row of its own, named, counted and archived as the list draws it.
        val alone = offline.chats.filter { it.id !in members }
        assertEquals(live.keys - merge.id, alone.map { it.id }.toSet())
        alone.forEach { chat ->
            val shown = live.getValue(chat.id)
            assertEquals(chat.id, shown.title, offline.named(chat).title)
            assertEquals(chat.id, shown.people.map { it.name }, peopleOf(offline.named(chat)).map { it.name })
            assertEquals(chat.id, shown.unread, offline.unread(chat))
            assertEquals(chat.id, shown.archived, offline.archived(chat))
        }
        // The cases this head was built to hold, so the comparison above is not over rows that all look alike.
        assertEquals("Given name", offline.named(named).title)
        assertEquals("Given member", offline.givenName(group, "p2"))
        assertTrue(offline.archived(archivedHere))
        assertEquals(1, offline.unread(markedHere))
        // A flag the service reports is not a mark as unread (ConversationPreferences): no service sends one.
        assertEquals(0, offline.unread(markedThere))
        assertTrue(folded.id in live)
    }

    @Test
    fun aHundredFoldedCallsOpenFromTheirPreviewsWithoutHistoryRequests() = runBlocking {
        val saved = joined()
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val at = java.time.Instant.parse("2026-10-17T12:00:00Z")
        val calls = (0..100).map { n ->
            val id = "gvoice:sample:call-$n"
            val person = if (n == 100) "second-synthetic-person" else "first-synthetic-person"
            com.natvlabs.messagelink.protocol.ChatSummary(
                id = id, accountId = "gvoice:sample", title = "Synthetic call", network = "Google Voice", type = "single", lastActivity = at,
                isCallHistory = true, participants = listOf(com.natvlabs.messagelink.protocol.ChatParticipant(person, "Synthetic person", isSelf = false)),
                preview = com.natvlabs.messagelink.protocol.ChatMessage(id = "message-$n", chatId = id, senderId = person, timestamp = at.plusSeconds(n.toLong()), callKind = "missed"),
            )
        }
        val id = "merged:synthetic-calls"
        val profile = com.natvlabs.messagelink.protocol.SharedKeys.profileOf("synthetic-calls-space")!!
        val key = com.natvlabs.messagelink.protocol.SharedKeys.Merges.keyOf(profile)
        val memory = Kept().apply { kept = Remembered(calls,
            shared = mapOf(key to MergeEdits.create(null, id, "Synthetic calls", listOf(calls.first(), calls.last()).map(MergeEdits::snapshot))), profile = profile) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("all call previews folded") { list -> list.singleOrNull()?.sourceChatIds?.size == 101 }
        // No server is reachable: even one history request would keep open waiting for a connection.
        withTimeout(2000) { inbox.open(id).join() }
        val opened = inbox.chats.value.single()
        assertTrue(opened.loaded && opened.merged)
        assertEquals(101, opened.messages.size)
        assertTrue(opened.members.all { it.blocked != null })
        assertTrue(memory.conversations.isEmpty())
        inbox.close()
    }

    @Test
    fun voiceCallRecordsFollowTheirMergedPersonIncludingLaterArrivals() = runBlocking {
        val saved = joined()
        // Only the sealed, synthetic cache is exercised here. No connection can read or mark anything while the rows are checked.
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val at = java.time.Instant.parse("2026-10-17T12:00:00Z")
        fun row(id: String, network: String, account: String, person: String, unread: Int = 0, call: Boolean = false): com.natvlabs.messagelink.protocol.ChatSummary {
            val message = com.natvlabs.messagelink.protocol.ChatMessage(
                id = "message:$id", chatId = id, senderId = person, timestamp = at, text = "Synthetic history",
                type = if (call) "call" else "text", callKind = if (call) "missed" else null,
            )
            return com.natvlabs.messagelink.protocol.ChatSummary(
                id = id, accountId = account, title = "Synthetic person", network = network, type = "single", lastActivity = at,
                unreadCount = unread, isCallHistory = call, preview = message,
                participants = listOf(com.natvlabs.messagelink.protocol.ChatParticipant(person, "Synthetic person", isSelf = false)), participantCount = 1,
            )
        }
        val google = row("google-direct:synthetic", "Google Messages", "google-direct:sample", "google-person")
        val text = row("gvoice:sample:t.person", "Google Voice", "gvoice:sample", "voice-person", unread = 1)
        val call = row("gvoice:sample:call", "Google Voice", "gvoice:sample", "voice-person", unread = 2, call = true)
            .let { it.copy(participants = listOf(it.participants.single().copy(phone = "+13125550111"))) }
        val otherAccount = call.copy(id = "gvoice:other:call", accountId = "gvoice:other", preview = call.preview!!.copy(id = "other-call", chatId = "gvoice:other:call"))
        val id = "merged:synthetic-voice"
        val profile = com.natvlabs.messagelink.protocol.SharedKeys.profileOf("synthetic-voice-space")!!
        val key = com.natvlabs.messagelink.protocol.SharedKeys.Merges.keyOf(profile)
        val memory = Kept().apply { kept = Remembered(listOf(google, text, call, otherAccount),
            shared = mapOf(key to MergeEdits.create(null, id, "Synthetic merged person", listOf(google, text).map(MergeEdits::snapshot))), profile = profile) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        val first = inbox.until("Voice history folded") { list -> list.any { it.id == id && call.id in it.sourceChatIds } }
        val merged = first.single { it.id == id }
        assertTrue(first.none { it.id == text.id || it.id == call.id })
        assertTrue(first.any { it.id == otherAccount.id })
        // The call is no newer than what the person has read through (Google's conversation, read at the same moment): not counted, as on the PC.
        assertEquals(1, merged.unread)
        assertEquals(setOf(google.id, text.id, call.id), merged.sourceChatIds.toSet())
        assertTrue(merged.messages.any { it.chatId == call.id && it.body is Body.Call })
        assertTrue(merged.members.none { it.chatId == call.id })
        // No message goes through a call record, but its number can be called.
        assertEquals(listOf("+13125550111"), merged.callOnly.map { it.phone })
        val later = call.copy(id = "gvoice:sample:later", unreadCount = 1, lastActivity = at.plusSeconds(30),
            preview = call.preview!!.copy(id = "later-call", chatId = "gvoice:sample:later", timestamp = at.plusSeconds(30)))
        inbox.fetched(later, later.preview!!).join()
        val arrived = inbox.until("later call folded") { list -> list.any { it.id == id && later.id in it.sourceChatIds } }
        // Newer than the read-through, it counts.
        assertEquals(2, arrived.single { it.id == id }.unread)
        assertEquals("A person's many call records are one number", 1, arrived.single { it.id == id }.callOnly.size)
        assertTrue(arrived.none { it.id == later.id })
        inbox.fetched(later.copy(isSpam = true), later.preview!!).join()
        val spam = inbox.until("spam call outside the merge") { list -> list.any { it.id == later.id && it.spam } }
        assertTrue(later.id !in spam.single { it.id == id }.sourceChatIds)
        assertEquals(1, spam.single { it.id == id }.unread)
        // An answered call still unread, newer than every text, leaves nothing to do: never counted alone, nor in its merge (as on the PC).
        val answered = later.copy(id = "gvoice:sample:answered", lastActivity = at.plusSeconds(60),
            preview = later.preview!!.copy(id = "answered-call", chatId = "gvoice:sample:answered", timestamp = at.plusSeconds(60), callKind = "incoming"))
        inbox.fetched(answered, answered.preview!!).join()
        val quiet = inbox.until("answered call folded") { list -> list.any { it.id == id && answered.id in it.sourceChatIds } }
        assertEquals(1, quiet.single { it.id == id }.unread)
        inbox.close()
    }

    /** Opens [ids] one after another and waits for each copy to be kept with a revision, so the server's feed has copies to patch. */
    private suspend fun keepCopies(inbox: LiveInbox, memory: Kept, vararg ids: String) {
        for (id in ids) {
            inbox.open(id)
            inbox.until("$id opened") { list -> list.single { it.id == id }.loaded }
            withTimeout(10_000) { while (memory.conversations[id]?.revision == null) delay(20) }
            inbox.close(id).join()
        }
    }

    /**
     * The list from the server's one ordered feed: a phone with nothing kept starts over with every row, and the next run, after the server
     * restarted, reads on from the revision it kept, with no start-over.
     */
    @Test
    fun resyncAfterServerRestartUsesTheKeptListRevision() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val firstLog = Collections.synchronizedList(mutableListOf<String>())
        val first = LiveInbox(scope, saved, "0.1-test", memory, firstLog::add)
        first.start()
        assertTrue(said(firstLog, "the first read of the feed") { it.startsWith("live list feed ") }.contains("reset=true"))
        withTimeout(10_000) { while (memory.kept?.listRevision == null) delay(20) }
        first.close()
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        launch(System.getenv("MESSAGES_SAMPLE_SERVER"), port)
        val log = Collections.synchronizedList(mutableListOf<String>())
        val next = LiveInbox(scope, saved, "0.1-test", memory, log::add)
        next.start()
        val feed = said(log, "the feed after the restart") { it.startsWith("live list feed ") }
        assertTrue("read on from the kept revision: $feed", feed.contains("reset=false"))
        assertTrue(next.chats.value.any { it.id == "google-direct:dad" })
        next.close()
    }

    @Test
    fun opensWithTheListItKept() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val first = LiveInbox(scope, saved, "0.1-test", memory)
        first.start()
        first.until("the inbox") { list -> list.any { it.id.startsWith("merged:") } }
        withTimeout(10_000) { while (memory.kept == null) delay(20) }
        // A conversation opened is kept too, its messages and all.
        first.open("google-direct:dad")
        val dadSeen = first.until("Dad opened") { list -> list.single { it.id == "google-direct:dad" }.loaded }.single { it.id == "google-direct:dad" }.messages.size
        withTimeout(10_000) { while (memory.conversations["google-direct:dad"] == null) delay(20) }
        first.close()
        // The server is gone: whatever the next run shows came from what was kept.
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val next = LiveInbox(scope, saved, "0.1-test", memory)
        next.start()
        val shown = next.until("the kept list") { list -> list.any { it.id.startsWith("merged:") } }
        assertEquals(listOf("Family"), shown.single { it.title == "Becca" }.labels.map { it.name })
        assertEquals(false, next.loading.value)
        assertEquals(true, next.ready.value)
        // Opened with no server: its messages are drawn from the copy kept, not its newest one alone.
        next.open("google-direct:dad")
        val dad = next.until("Dad's kept messages") { list -> list.single { it.id == "google-direct:dad" }.messages.size >= dadSeen }
        assertTrue(dadSeen > 1 && dad.single { it.id == "google-direct:dad" }.messages.size == dadSeen)
        next.close()
    }

    /**
     * The next run of the app resumes the server's feed where the last one had acted (Remembered.feed): what came while it was closed arrives as the
     * server's replay, and the list reads on from its kept revision, so opening the app never waits on a whole read.
     */
    @Test
    fun resumesWhereTheLastRunActed() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val first = LiveInbox(scope, saved, "0.1-test", memory)
        first.start()
        first.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        withTimeout(10_000) { while (memory.kept?.feed == null || memory.kept?.listRevision == null) delay(20) }
        first.close()
        val keptAt = memory.kept!!.feed!!.seq
        // While the app is closed, Dad writes.
        say("Dad Are you coming tonight?")
        val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
        val next = LiveInbox(scope, saved, "0.1-test", memory, { lines += it })
        next.start()
        next.until("Dad's message, brought by the replay") { list ->
            list.firstOrNull { it.id == "google-direct:dad" }?.messages?.lastOrNull()?.let { (it.body as? Body.Text)?.text } == "Are you coming tonight?"
        }
        val subscribed = said(lines, "the subscription") { it.startsWith("open step=subscribed") }
        assertTrue(subscribed, "resync=false" in subscribed && "replay=0" !in subscribed)
        said(lines, "the replay caught up") { it.startsWith("open step=caught_up") }
        assertTrue(said(lines, "the list read") { it.startsWith("live list feed ") }.contains("reset=false"))
        // What it keeps now resumes from further on.
        withTimeout(10_000) { while ((memory.kept?.feed?.seq ?: 0) <= keptAt) delay(20) }
        next.close()
    }

    /**
     * A push's catch-up with the app closed is one read of the feed from the kept list's revision: a PC send in one conversation and a message in
     * another reach the copies kept on the phone, the kept list reads on from where it got, the shared-state position stays for the screens, and nothing is
     * marked read.
     */
    @Test
    fun aPushCatchesUpOtherThreadsAndPcSendsWithoutMarkingRead() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:danielle" } }
        keepCopies(inbox, memory, "messenger:danielle", "google-direct:dad")
        withTimeout(10_000) { while (memory.kept?.feed == null || memory.kept?.listRevision == null) { inbox.keep(); delay(50) } }
        inbox.close()
        val position = memory.kept!!.feed
        val revision = memory.kept!!.listRevision
        val sending = saved.connect("0.1-test-pc")
        try {
            sending.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.SendTextParams(
                    java.util.UUID.randomUUID().toString(), "messenger:danielle", "Sent from the PC while the phone was away")),
                com.natvlabs.messagelink.protocol.SendReceipt.serializer())
        } finally { sending.close() }
        say("Dad A whole-text push wakes the phone")
        delay(500)
        val connection = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            val before = connection.call(com.natvlabs.messagelink.protocol.Methods.ChatsGet,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ChatIdParams("google-direct:dad")),
                com.natvlabs.messagelink.protocol.ChatSummary.serializer())
            val refreshed = com.natvlabs.messagelink.push.PushRefresh.read(connection, memory.readHead(), memory.kept!!.listRevision,
                take = { result, _, done -> memory.keepFed(result, done) })
            assertTrue("rows and changes: $refreshed", refreshed >= 2)
            assertTrue(memory.conversations["messenger:danielle"]!!.messages.any { it.isOutgoing && it.text == "Sent from the PC while the phone was away" })
            assertTrue(memory.conversations["google-direct:dad"]!!.messages.any { it.text == "A whole-text push wakes the phone" })
            assertEquals("foreground must still replay the shared changes", position, memory.kept!!.feed)
            assertNotEquals("the kept list reads on from where this got", revision, memory.kept!!.listRevision)
            val after = connection.call(com.natvlabs.messagelink.protocol.Methods.ChatsGet,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ChatIdParams("google-direct:dad")),
                com.natvlabs.messagelink.protocol.ChatSummary.serializer())
            assertTrue(before.unreadCount > 0)
            assertEquals("background catch-up must not mark read", before.unreadCount, after.unreadCount)
        } finally { connection.close() }
    }

    @Test
    fun aPushRefreshesTheBackgroundInboxStillHeldByTheScreens() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        inbox.open("google-direct:dad")
        inbox.until("Dad opened") { list -> list.single { it.id == "google-direct:dad" }.loaded }
        withTimeout(10_000) { while (memory.kept?.feed == null) delay(20) }
        inbox.setForeground(false).join()
        inbox.stop()
        val target = pushTarget(inbox, memory)
        say("Dad Arrived while the activity was stopped")
        delay(500)
        val connection = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            com.natvlabs.messagelink.push.PushRefresh.read(connection, memory.readHead(), target.feedSince(null),
                take = { result, from, done -> assertTrue(target.take(result, from, done)) })
            inbox.until("background message in the held inbox") { list ->
                list.single { it.id == "google-direct:dad" }.messages.any { (it.body as? Body.Text)?.text == "Arrived while the activity was stopped" }
            }
            withTimeout(10_000) {
                while (memory.conversations["google-direct:dad"]?.messages?.none { it.text == "Arrived while the activity was stopped" } != false) delay(20)
            }
        } finally { connection.close(); inbox.close() }
    }

    /**
     * A Hermes thread open and on screen is read at once, as any other (a report is an ordinary incoming message, so the
     * phone's immediate read is what clears it): the server's own count for the thread goes to 0, and the read reaches no Hermes. The sample's Hermes counts
     * no requests, so the last is read from the server's log: no send, reply or turn line of the backend's after the read.
     */
    /**
     * A message arriving is brought by the server's own frames, with nothing read back for it: in the conversation on screen it is drawn and read at once,
     * and a conversation in the list moves with its newest line and unread count. The diary says each read back, by why.
     */
    @Test
    fun anArrivingMessageIsBroughtByTheFramesWithNoReadBack() = runBlocking {
        val logs = Collections.synchronizedList(mutableListOf<String>())
        // Each read made on the phone, as its notifications hear of it: the sample's own counts don't say whether a read was asked.
        val readHere = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, joined(), "0.1-test", log = logs::add, readOnPhone = { id, _ -> readHere += id })
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:danielle" } && list.any { it.id == "messenger:crew" } }
        inbox.open("messenger:danielle")
        inbox.until("Danielle opened and read") { list -> list.single { it.id == "messenger:danielle" }.let { it.loaded && it.unread == 0 } }
        withTimeout(5000) { while ("messenger:danielle" !in readHere) delay(20) }
        val crewBefore = inbox.chats.value.single { it.id == "messenger:crew" }.unread
        val from = logs.size
        val readBefore = readHere.size
        say("messenger:danielle Coming over at six")
        inbox.until("Danielle's message in his thread") { list ->
            list.single { it.id == "messenger:danielle" }.messages.any { (it.body as? Body.Text)?.text == "Coming over at six" }
        }
        withTimeout(5000) { while (readHere.drop(readBefore).none { it == "messenger:danielle" }) delay(20) }
        say("messenger:crew Running late")
        inbox.until("the crew's row with its newest line and one more unread") { list ->
            list.single { it.id == "messenger:crew" }.let { crew ->
                crew.unread > crewBefore && crew.messages.lastOrNull()?.let { (it.body as? Body.Text)?.text } == "Running late"
            }
        }
        val reads = logs.toList().drop(from).filter { it.startsWith("live row read ") || it.startsWith("live message read ") }
        assertEquals("read back for an arriving message", emptyList<String>(), reads)
        inbox.close()
    }
    /**
     * Instagram's frames don't carry all it changed (the server builds its rows from its last whole read and holds only whole messages), so a message
     * arriving in an open Instagram conversation is still read back, row and message, and read at once.
     */
    @Test
    fun anArrivingInstagramMessageOnScreenIsStillReadBack() = runBlocking {
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val readHere = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, joined(), "0.1-test", log = logs::add, readOnPhone = { id, _ -> readHere += id })
        inbox.start()
        val becca = inbox.until("the inbox") { list -> list.any { it.title == "Becca" } }.single { it.title == "Becca" }
        inbox.open(becca.id)
        inbox.until("Becca opened") { list -> list.single { it.id == becca.id }.loaded }
        withTimeout(5000) { while (becca.id !in readHere) delay(20) }
        val from = logs.size
        val readBefore = readHere.size
        say("instagram:sample:chat:becca Seen the photos?")
        inbox.until("her Instagram message in the merged thread") { list ->
            list.single { it.id == becca.id }.messages.any { (it.body as? Body.Text)?.text == "Seen the photos?" }
        }
        withTimeout(5000) { while (readHere.drop(readBefore).none { it == becca.id }) delay(20) }
        val reads = logs.toList().drop(from).filter { it.startsWith("live row read ") || it.startsWith("live message read ") }
        assertTrue("row and message read back: $reads", "live row read why=event" in reads && "live message read why=open" in reads)
        inbox.close()
    }

    @Test
    fun anOpenHermesThreadIsReadAtOnceAndHermesIsToldNothing() = runBlocking {
        val saved = joined()
        val inbox = LiveInbox(scope, saved, "0.1-test")
        inbox.start()
        // The sample's Research profile leaves its answer unread.
        val research = "hermes:research"
        inbox.until("Research unread") { list -> list.any { it.id == research && it.unread == 1 } }
        val connection = saved.connect("0.1-test")
        try {
            suspend fun summary() = connection.call(com.natvlabs.messagelink.protocol.Methods.ChatsGet,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ChatIdParams(research)),
                com.natvlabs.messagelink.protocol.ChatSummary.serializer())
            assertEquals(1, summary().unreadCount)
            val from = lines.size
            inbox.open(research)
            inbox.until("Research opened and read") { list -> list.single { it.id == research }.let { it.loaded && it.unread == 0 } }
            withTimeout(5000) { while (summary().unreadCount != 0) delay(20) }
            val hermes = lines.toList().drop(from).filter { line -> listOf(" hermes send ", " hermes reply ", " hermes turn ").any { line.contains(it) } }
            assertEquals("the read reached Hermes: $hermes", emptyList<String>(), hermes)
        } finally { connection.close(); inbox.close() }
    }

    /**
     * An answer of a push's read that the screens did not take (they were in front with their own feed) commits nothing of that read, and holds back no
     * later one, even when that read was cut off before its last answer: a read from the same place afterwards commits where it reached.
     */
    @Test
    fun aSkippedPushReadHoldsNoLaterOneBack() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        withTimeout(10_000) { while (memory.kept?.feed == null) delay(20) }
        val at = inbox.feedRevision()
        inbox.fedByPush(com.natvlabs.messagelink.protocol.HistoryFeedResult(revision = "skipped"), inbox.pushReadVersion(), at).join()
        inbox.setForeground(false).join()
        inbox.stop()
        val target = pushTarget(inbox, memory)
        say("Dad Arrived after a skipped read")
        delay(500)
        val connection = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            com.natvlabs.messagelink.push.PushRefresh.read(connection, memory.readHead(), target.feedSince(null),
                take = { result, from, done -> assertTrue(target.take(result, from, done)) })
            assertTrue("the later read committed where it reached", inbox.feedRevision() != at)
        } finally { connection.close(); inbox.close() }
    }

    /** With the screens holding the list, a second push reads the feed on from where the first left the screens' list: only what changed since. */
    @Test
    fun aSecondCatchUpReadsOnlyWhatChangedSinceTheFirst() = runBlocking {
        // Without the sample's Hermes threads: listed first, they move the history walk (one conversation a second, in list order) so that Dad's
        // walk lands between the two catch-ups and reads as a change. A timing of the sample's walk, not of the catch-up, which is what this checks.
        relaunch(0, "--no-hermes")
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        withTimeout(10_000) { while (memory.kept?.feed == null) delay(20) }
        inbox.setForeground(false).join()
        inbox.stop()
        val target = pushTarget(inbox, memory)
        say("Dad The first push of the morning")
        delay(500)
        val first = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        val afterFirst: String?
        try {
            com.natvlabs.messagelink.push.PushRefresh.read(first, memory.readHead(), target.feedSince(null),
                take = { result, from, done -> assertTrue(target.take(result, from, done)) })
            afterFirst = inbox.feedRevision()
        } finally { first.close() }
        say("messenger:danielle The second push of the morning")
        delay(500)
        val changed = Collections.synchronizedSet(HashSet<String>())
        val second = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            com.natvlabs.messagelink.push.PushRefresh.read(second, memory.readHead(), afterFirst,
                take = { result, from, done -> changed += result.changes.map { it.chatId }; assertTrue(target.take(result, from, done)) })
            assertTrue("what changed since the first: $changed", "messenger:danielle" in changed && "google-direct:dad" !in changed)
        } finally { second.close(); inbox.close() }
    }

    @Test
    fun anOutgoingMessageAloneProducesAnEncryptedSyncAndCatchesUp() = runBlocking {
        val pair = java.security.KeyPairGenerator.getInstance("EC").apply {
            initialize(java.security.spec.ECGenParameterSpec("secp256r1"))
        }.generateKeyPair()
        val point = com.natvlabs.messagelink.push.PushCrypto.encode(pair.public as java.security.interfaces.ECPublicKey)
        val secret = ByteArray(16) { it.toByte() }
        val address = object : PushAddress {
            override val packageName = "com.natvlabs.messagelink.dev"
            override suspend fun tokenFor(offer: com.natvlabs.messagelink.protocol.PushOffer) = "sample-push-token"
            override fun publicKey() = point
            override fun auth() = secret
        }
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory, pushes = address)
        inbox.start()
        withTimeout(10_000) { inbox.pushOn.first { it } }
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:crew" } }
        inbox.setForeground(false).join()
        inbox.stop()
        val connection = saved.connect("0.1-test-pc")
        try {
            // A second sample connection uses the same test token; mark it absent so it does not count as the phone being in front. A group never
            // generates a sample auto-reply: the only cause of this push must be the outgoing send, with no incoming notification to mask the gap.
            connection.call(com.natvlabs.messagelink.protocol.Methods.ClientState,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ClientStateParams(false, false,
                    com.natvlabs.messagelink.protocol.SharedKeys.PrivateReadingWords, true)))
            connection.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.SendTextParams(
                    java.util.UUID.randomUUID().toString(), "messenger:crew", "A send from Windows with no incoming reply")),
                com.natvlabs.messagelink.protocol.SendReceipt.serializer())
            val file = File(folder, "pushes/0001.txt")
            withTimeout(5000) { while (!file.isFile || file.length() == 0L) delay(20) }
            val opened = com.natvlabs.messagelink.push.PushCrypto.decrypt(java.util.Base64.getDecoder().decode(file.readText()), pair.private, point, secret)
            val push = com.natvlabs.messagelink.protocol.WireJson.decodeFromString(com.natvlabs.messagelink.protocol.PushMessage.serializer(), String(opened, Charsets.UTF_8))
            assertEquals("sync", push.kind)
            assertEquals("messenger:crew", push.chatId)
            assertEquals(null, push.title)
            assertEquals(null, push.text)
            val target = pushTarget(inbox, memory)
            com.natvlabs.messagelink.push.PushRefresh.read(connection, memory.readHead(), target.feedSince(null),
                take = { result, from, done -> assertTrue(target.take(result, from, done)) })
            inbox.until("outgoing history caught up from its own sync push") { list ->
                list.single { it.id == "messenger:crew" }.messages.any { it.outgoing && (it.body as? Body.Text)?.text == "A send from Windows with no incoming reply" }
            }
        } finally { connection.close(); inbox.close() }
        Unit
    }

    @Test
    fun aConnectionOpenedWithTheAppClosedHoldsBackNoPush() = runBlocking {
        val pair = java.security.KeyPairGenerator.getInstance("EC").apply {
            initialize(java.security.spec.ECGenParameterSpec("secp256r1"))
        }.generateKeyPair()
        val address = object : PushAddress {
            override val packageName = "com.natvlabs.messagelink.dev"
            override suspend fun tokenFor(offer: com.natvlabs.messagelink.protocol.PushOffer) = "sample-push-token"
            override fun publicKey() = com.natvlabs.messagelink.push.PushCrypto.encode(pair.public as java.security.interfaces.ECPublicKey)
            override fun auth() = ByteArray(16) { it.toByte() }
        }
        val saved = joined()
        val inbox = LiveInbox(scope, saved, "0.1-test", Kept(), pushes = address)
        inbox.start()
        withTimeout(10_000) { inbox.pushOn.first { it } }
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:crew" } }
        inbox.setForeground(false).join()
        inbox.stop()
        inbox.close()
        // A notification's Reply, held open while a message comes in from the PC: the phone is still away, so the message is pushed.
        val reply = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        val pc = saved.connect("0.1-test-pc")
        try {
            pc.call(com.natvlabs.messagelink.protocol.Methods.ClientState, com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ClientStateParams(
                false, false, com.natvlabs.messagelink.protocol.SharedKeys.PrivateReadingWords, true)))
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.SendTextParams(
                java.util.UUID.randomUUID().toString(), "messenger:crew", "Sent while a notification's reply was open")), com.natvlabs.messagelink.protocol.SendReceipt.serializer())
            val file = File(folder, "pushes/0001.txt")
            try { withTimeout(5000) { while (!file.isFile || file.length() == 0L) delay(20) } }
            catch (e: kotlinx.coroutines.TimeoutCancellationException) { throw AssertionError("no push while the reply's connection was open", e) }
        } finally { pc.close(); reply.close() }
    }

    @Test
    fun aBackgroundCatchUpMovesTheKeptFeedSoOpeningHasNothingToReplay() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:crew" } }
        val pc = saved.connect("0.1-test-pc")
        // An event while the screens hold the feed, so the copy they keep has a position in it (a phone always has one; a fresh sample may not).
        pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.SendTextParams(
            java.util.UUID.randomUUID().toString(), "messenger:crew", "Sent while the phone looked")), com.natvlabs.messagelink.protocol.SendReceipt.serializer())
        inbox.until("the send seen") { list -> list.single { it.id == "messenger:crew" }.messages.any { (it.body as? Body.Text)?.text == "Sent while the phone looked" } }
        // Kept once the whole first read is done: until then the copy is kept with no position, as a whole read is owed.
        withTimeout(10_000) { while (memory.kept?.feed == null || memory.kept?.position == null || memory.kept?.profile == null) { inbox.keep(); delay(100) } }
        inbox.setForeground(false).join()
        inbox.stop()
        inbox.close()
        val kept = memory.kept!!
        val phone = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            // A send and a shared row written at the PC while the phone was away: a realtime and a shared change in the replay.
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.SendTextParams(
                java.util.UUID.randomUUID().toString(), "messenger:crew", "Sent at the PC before the push")), com.natvlabs.messagelink.protocol.SendReceipt.serializer())
            val key = com.natvlabs.messagelink.protocol.SharedKeys.ContactName.keyOf(kept.profile!!, "synthetic-person")
            pc.call(com.natvlabs.messagelink.protocol.Methods.StatePut, com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.StatePutParams(
                java.util.UUID.randomUUID().toString(), listOf(com.natvlabs.messagelink.protocol.SharedWrite(key, kotlinx.serialization.json.JsonPrimitive("Synthetic Name"))))),
                com.natvlabs.messagelink.protocol.StatePutResult.serializer())
            delay(500)
            var moved: com.natvlabs.messagelink.protocol.FeedPosition? = null
            var rows: Map<String, kotlinx.serialization.json.JsonElement>? = null
            val listed = Collections.synchronizedSet(HashSet<String>())
            com.natvlabs.messagelink.push.PushRefresh.read(phone, kept, kept.listRevision,
                take = { result, _, _ -> listed += result.rows.map { it.id } },
                advance = { feed, replica -> moved = feed; rows = replica.serverSnapshot() })
            assertTrue("the send's row in the feed: $listed", "messenger:crew" in listed)
            assertNotNull("the replay was taken in whole", moved)
            assertTrue("moved past where the phone left", moved!!.seq > kept.feed!!.seq)
            assertEquals(kotlinx.serialization.json.JsonPrimitive("Synthetic Name"), rows!![key])
            // Opening from there: nothing to replay.
            val again = phone.call(com.natvlabs.messagelink.protocol.Methods.EventsSubscribe, com.natvlabs.messagelink.protocol.paramsOf(
                com.natvlabs.messagelink.protocol.EventsSubscribeParams(moved!!.seq, moved!!.epoch)), com.natvlabs.messagelink.protocol.EventsSubscribed.serializer())
            assertTrue("no resync from the moved position", !again.resync)
            assertEquals(moved!!.seq, again.head)
        } finally { phone.close(); pc.close() }
        Unit
    }

    @Test
    fun aLingeringCatchUpReadsASendThatComesAfterIt() = runBlocking {
        val saved = joined()
        val phone = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        val pc = saved.connect("0.1-test-pc")
        try {
            val answers = java.util.concurrent.ConcurrentLinkedQueue<com.natvlabs.messagelink.protocol.HistoryFeedResult>()
            val reading = async(Dispatchers.IO) {
                com.natvlabs.messagelink.push.PushRefresh.read(phone, null, null, take = { result, _, _ -> answers += result }, lingerMs = 4000)
            }
            withTimeout(5000) { while (answers.isEmpty()) delay(20) }
            val words = "Sent at the PC while the phone lingered"
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.SendTextParams(
                    java.util.UUID.randomUUID().toString(), "messenger:crew", words)),
                com.natvlabs.messagelink.protocol.SendReceipt.serializer())
            withTimeout(5000) {
                while (answers.none { answer -> answer.rows.any { it.id == "messenger:crew" && it.preview?.text == words } || answer.changes.any { c -> c.messages.any { it.text == words } } }) delay(20)
            }
            assertTrue(withTimeout(6000) { reading.await() } >= 2)
        } finally { phone.close(); pc.close() }
        Unit
    }

    @Test
    fun aPushReadsOnAfterTheServerRestarted() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        keepCopies(inbox, memory, "google-direct:dad")
        withTimeout(10_000) { while (memory.kept?.listRevision == null) { inbox.keep(); delay(50) } }
        inbox.close()
        val revision = memory.kept!!.listRevision
        relaunch(port)
        say("Dad The server restarted while the phone was away")
        delay(500)
        val connection = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            com.natvlabs.messagelink.push.PushRefresh.read(connection, memory.readHead(), memory.kept!!.listRevision,
                take = { result, _, done -> memory.keepFed(result, done) })
            assertTrue(memory.conversations["google-direct:dad"]!!.messages.any { it.text == "The server restarted while the phone was away" })
            assertNotEquals("the kept list read on, in the same store across the restart", revision, memory.kept!!.listRevision)
        } finally { connection.close() }
    }

    /**
     * A copy held compared with the server's (history.verify): one that followed the server is the same by the fingerprint both compute.
     * Checked now, not half an hour on: the list read at launch held nothing to compare, so it did not start the half hour.
     */
    @Test
    fun aHeldCopyMatchesTheServersByFingerprint() = runBlocking {
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, joined(), "0.1-test", Kept(), logs::add)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        inbox.open("google-direct:dad")
        inbox.until("Dad opened") { list -> list.single { it.id == "google-direct:dad" }.loaded }
        inbox.checkCopies()
        val line = said(logs, "the check") { it.startsWith("live history check ") }
        assertTrue(line, line.contains("same=1") && line.contains("differ=0"))
        inbox.close()
    }

    /** With the screens' own feed running, a push's catch-up reads nothing for them. */
    @Test
    fun aCatchUpReadsNothingOnceTheScreensHaveTheirFeed() = runBlocking {
        val saved = joined()
        val connection = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
        try {
            var taken = 0
            val count = com.natvlabs.messagelink.push.PushRefresh.read(connection, null, null, take = { _, _, _ -> taken++ }, stillWanted = { false })
            assertEquals("the screens' own feed runs: nothing is read for them", 0, count)
            assertEquals(0, taken)
        } finally { connection.close() }
    }

    /**
     * A send into a Messenger conversation held but not read since the server restarted (the morning's first open): it shows once. The real
     * Messenger row's preview is a message of its own, under another id and a moment after the newest (--list-previews); drawn after what a stale
     * conversation holds, it would show the sent message twice until the conversation is read again.
     */
    @Test
    fun aSendIntoAConversationNotReadSinceARestartShowsOnce() = runBlocking {
        relaunch(0, "--list-previews")
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:crew" } }
        inbox.open("messenger:crew")
        val crew = inbox.until("the crew opened") { list -> list.single { it.id == "messenger:crew" }.loaded }.single { it.id == "messenger:crew" }
        inbox.close("messenger:crew").join()
        // The nightly restart: the feed begins again, and the conversation held is not read again until it is next opened.
        relaunch(port, "--list-previews")
        withTimeout(10_000) { while (inbox.link.value is com.natvlabs.messagelink.protocol.Link.Connected) delay(20) }
        withTimeout(20_000) { while (inbox.link.value !is com.natvlabs.messagelink.protocol.Link.Connected) { inbox.session.wake(); delay(200) } }
        delay(1500)
        withTimeout(10_000) { while (inbox.loading.value) delay(20) }
        val words = "Sent into a conversation not read since the restart"
        val local = inbox.send("messenger:crew", words, crew.members.first(), null).ids.single()
        inbox.until("the send's own copy") { list -> list.single { it.id == "messenger:crew" }.messages.any { it.id == local && it.status != Status.Sending } }
        // Its copy, the row's preview of it and anything after: never two of it, for as long as the row and the receipts change.
        val clock = System.nanoTime()
        while (System.nanoTime() - clock < TimeUnit.SECONDS.toNanos(3)) {
            val shown = inbox.chats.value.single { it.id == "messenger:crew" }.messages
            val texts = shown.mapNotNull { (it.body as? Body.Text)?.text }
            assertEquals("the send shown once: ${shown.map { it.id }}", 1, texts.count { it == words })
            assertTrue("nothing shown twice in a row: $texts", texts.zipWithNext().none { (a, b) -> a == b })
            delay(50)
        }
        inbox.close()
    }

    /**
     * A conversation let go from memory draws, on its row, the newest message its copy held, not the service's line for it (--list-previews: Messenger's
     * under an id of its own, a moment after it): the server builds the row from its copy, a quarter of a second after its copy changed, so
     * the row moves to it once that row arrives.
     */
    @Test
    fun aRowLetGoKeepsTheMessageItHeld() = runBlocking {
        // Made-up conversations beside the sample's, so more are opened than are held.
        relaunch(0, "--list-previews", "--scale", "40")
        val inbox = LiveInbox(scope, joined(), "0.1-test", Kept())
        inbox.start()
        val first = inbox.until("the inbox") { list -> list.count { !it.merged } >= ThreadCopy.HELD_CLOSED + 2 }
        val others = first.filter { !it.merged && it.id != "messenger:crew" }.map { it.id }.take(ThreadCopy.HELD_CLOSED)
        fun Chat.newest() = messages.last { it.scheduledFor == null }.id
        inbox.open("messenger:crew")
        val held = inbox.until("the crew opened") { list -> list.single { it.id == "messenger:crew" }.loaded }.single { it.id == "messenger:crew" }.newest()
        inbox.close("messenger:crew")
        assertFalse("its newest is a message of its own", StandIns.isStandIn(held))
        for (id in others) {
            inbox.open(id)
            inbox.until("$id opened") { list -> list.single { it.id == id }.loaded }
            inbox.close(id)
        }
        val after = inbox.until("the crew let go, its row the server's from the copy") { list -> list.single { it.id == "messenger:crew" }.let { !it.loaded && it.newest() == held } }
        assertEquals("the row keeps the message it held", held, after.single { it.id == "messenger:crew" }.newest())
        inbox.close()
    }

    /**
     * A push while the app has no connection (Firebase woke it, or it is just opening): its message is the conversation's newest at once, one more unread,
     * and joins the kept conversation when it is whole; one that is not whole (a photo's "Photo") stays out of the conversation. The same push twice counts
     * once.
     */
    @Test
    fun aPushShowsBeforeAnyConnection() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val first = LiveInbox(scope, saved, "0.1-test", memory)
        first.start()
        first.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        first.open("google-direct:dad")
        first.until("Dad opened") { list -> list.single { it.id == "google-direct:dad" }.loaded }
        withTimeout(10_000) { while (memory.conversations["google-direct:dad"] == null || memory.kept == null) delay(20) }
        first.close(); delay(200)
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        val next = LiveInbox(scope, saved, "0.1-test", memory)
        next.start()
        val dad = next.until("the kept list") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        val push = com.natvlabs.messagelink.protocol.PushMessage(kind = "message", chatId = "google-direct:dad", messageId = "pushed-1", title = "Dad",
            sender = "Dad", text = "Running late", at = java.time.Instant.now(), whole = true)
        next.pushed(push)
        next.pushed(push)
        next.until("the pushed message, newest and unread") { list ->
            list.single { it.id == dad.id }.let { it.unread == dad.unread + 1 && (it.messages.last().body as? Body.Text)?.text == "Running late" }
        }
        withTimeout(10_000) { while (memory.conversations[dad.id]?.messages?.any { it.id == "pushed-1" } != true) delay(20) }
        next.pushed(push.copy(messageId = "pushed-2", text = "Photo", at = java.time.Instant.now().plusSeconds(1), whole = false))
        next.until("the photo's row") { list -> list.single { it.id == dad.id }.unread == dad.unread + 2 }
        delay(300)
        assertTrue(memory.conversations[dad.id]!!.messages.none { it.id == "pushed-2" })
        next.close()
    }

    /**
     * A picture and a file to Dad, with words: each row shows at once (the picture from the phone's own bytes), the bytes go up a chunk at a time, and the
     * rows become the server's, delivered, under the same ids, the picture still drawn. Two files go one by one, so the words follow them as their own
     * message, as the window sends them (SendPlan), though Google takes captions. Nothing needs asking for that, so the words' row shows at once
     * too.
     */
    @Test
    fun sendsAPictureAndAFile() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        // Over one chunk, so the upload takes two.
        val photo = OutgoingFile("garden.png", "image/png", ByteArray(1024 * 1024 + 4096) { (it % 251).toByte() })
        val notes = OutgoingFile("notes.txt", "text/plain", "Tomatoes, basil".toByteArray())
        assertEquals(null, inbox.fileRefusal(dad.id, dad.members.first(), photo))
        val sending = inbox.sendFiles(dad.id, listOf(photo, notes), "From the garden", dad.members.first())
        val ids = sending.ids
        assertEquals(3, ids.size)
        assertEquals(ids, sending.ahead.map { it.id })
        assertEquals("From the garden", (sending.ahead[2].body as Body.Text).text)
        val shown = inbox.until("every row") { list -> list.single { it.id == dad.id }.messages.map { it.id }.containsAll(ids) }
        val first = shown.single { it.id == dad.id }.messages.single { it.id == ids[0] }.body as Body.Photo
        assertArrayEquals(photo.bytes, inbox.picture(first.picture!!, inline = true))
        val done = inbox.until("every one delivered") { list ->
            list.single { it.id == dad.id }.messages.filter { it.id in ids }.let { rows -> rows.size == 3 && rows.all { it.status == Status.Delivered } }
        }.single { it.id == dad.id }.messages
        val picture = done.single { it.id == ids[0] }.body as Body.Photo
        assertEquals(null, picture.caption?.ifEmpty { null })
        assertArrayEquals(photo.bytes, inbox.picture(picture.picture!!, inline = true))
        assertEquals("notes.txt", (done.single { it.id == ids[1] }.body as Body.File).name)
        assertEquals("From the garden", (done.single { it.id == ids[2] }.body as Body.Text).text)
        assertEquals("once", 1, done.count { (it.body as? Body.Text)?.text == "From the garden" })
        inbox.close()
    }

    /**
     * A photo sent on Google comes back under a new key twice while its upload settles, the first two marked previews (the sample does as the helper
     * does). Each key is drawn from the phone's own bytes and none reads as a preview: a second key read as one draws the photo sharp, blurred, sharp.
     */
    @Test
    fun aGooglePhotoSentFromHereNeverReadsAsAPreview() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        val photo = OutgoingFile("garden.png", "image/png", ByteArray(4096) { (it % 251).toByte() })
        val id = inbox.sendFiles(dad.id, listOf(photo), "", dad.members.first()).ids.single()
        val seen = LinkedHashMap<String, String?>()
        inbox.until("the photo under its local key and three of the server's") { list ->
            (list.single { it.id == dad.id }.messages.singleOrNull { it.id == id }?.body as? Body.Photo)?.picture?.let { seen[it.key] = it.attachment.availability }
            seen.size >= 4
        }
        assertEquals(listOf(null, null, null, null), seen.values.toList())
        inbox.close()
    }

    /**
     * Two photos to Danielle on Messenger go as one album (attachments.sendBatch). Asked about while they wait in the composer (prepareFiles), their rows come back
     * with the send, drawn as one collage at once: a tile for each photo, and the words after them, since an album carries none. Messenger keeps the album
     * as one message per photo, named in order by the receipt: each takes its tile's place under the same id, never beside it (two rows under one id
     * crash the app).
     */
    @Test
    fun drawnAheadTextAndReplyKeepTheirTimeRouteAndQuote() = runBlocking {
        relaunch(0, "--send-wait", "1500")
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        val first = inbox.send(dad.id, "First", dad.members.first(), null)
        inbox.until("the first delivered") { list -> list.single { it.id == dad.id }.messages.any { it.id == first.ids.single() && it.status == Status.Delivered } }
        val reply = inbox.send(dad.id, "Answer", dad.members.first(), first.ids.single())
        val own = inbox.until("the inbox's pending reply") { list -> list.single { it.id == dad.id }.messages.any { it.id == reply.ids.single() } }
            .single { it.id == dad.id }.messages.single { it.id == reply.ids.single() }
        assertEquals(reply.ahead.single(), own)
        val done = inbox.until("the reply delivered") { list -> list.single { it.id == dad.id }.messages.any { it.id == reply.ids.single() && it.status == Status.Delivered } }
            .single { it.id == dad.id }.messages.single { it.id == reply.ids.single() }
        assertEquals(first.ids.single(), done.replyTo)
        inbox.close()
    }

    @Test
    fun messengerPhotosGoAsOneAlbumDrawnAtOnce() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val danielle = inbox.until("the inbox") { list -> list.any { it.id == "messenger:danielle" } }.single { it.id == "messenger:danielle" }
        inbox.open(danielle.id)
        inbox.until("Danielle opened") { list -> list.single { it.id == danielle.id }.loaded }
        val photos = listOf(OutgoingFile("one.jpg", "image/jpeg", ByteArray(4096) { 1 }), OutgoingFile("two.jpg", "image/jpeg", ByteArray(4096) { 2 }))
        inbox.prepareFiles(danielle.id, danielle.members.first(), photos)!!.join()
        val sending = inbox.sendFiles(danielle.id, photos, "Both of them", danielle.members.first())
        val album = sending.ids.first()
        assertEquals(listOf(album, album + ALBUM_PART + 1), sending.ahead.take(2).map { it.id })
        assertEquals("Both of them", (sending.ahead[2].body as Body.Text).text)
        val done = inbox.until("the album delivered") { list ->
            list.single { it.id == danielle.id }.messages.let { rows -> rows.any { it.id == album && it.status == Status.Delivered } && rows.any { it.id == album + ALBUM_PART + 1 } }
        }.single { it.id == danielle.id }.messages
        // The server's copies under the tiles' ids, each id once, each drawn from the phone's own bytes.
        assertEquals(done.size, done.map { it.id }.distinct().size)
        assertTrue(done.none { it.id.startsWith("local:") && it.id != album && it.id != album + ALBUM_PART + 1 && it.body is Body.Photo })
        val tiles = listOf(album, album + ALBUM_PART + 1).map { id -> (done.single { it.id == id }.body as Body.Photo).picture!! }
        assertArrayEquals(photos[0].bytes, inbox.picture(tiles[0], inline = true))
        assertArrayEquals(photos[1].bytes, inbox.picture(tiles[1], inline = true))
        inbox.until("the words after them") { list -> list.single { it.id == danielle.id }.messages.any { it.outgoing && (it.body as? Body.Text)?.text == "Both of them" && it.status == Status.Delivered } }
        inbox.close()
    }

    @Test fun aMissingAlbumCopyRevealsWhatArrivedAtTheDeadline() = runBlocking {
        relaunch(0, "--album-missing", "1", "--latency", "150")
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.confirmationMillis = 450
        inbox.start()
        val danielle = inbox.until("the inbox") { it.any { chat -> chat.id == "messenger:danielle" } }.single { it.id == "messenger:danielle" }
        inbox.open(danielle.id)
        inbox.until("Danielle opened") { it.single { chat -> chat.id == danielle.id }.loaded }
        val photos = listOf(OutgoingFile("one.jpg", "image/jpeg", byteArrayOf(1)), OutgoingFile("two.jpg", "image/jpeg", byteArrayOf(2)))
        inbox.prepareFiles(danielle.id, danielle.members.first(), photos)!!.join()
        val sent = inbox.sendFiles(danielle.id, photos, "", danielle.members.first())
        val first = sent.ids.first()
        val missing = first + ALBUM_PART + 1
        val rows = inbox.until("the missing photo unconfirmed and the arrived photo usable") { list ->
            list.single { it.id == danielle.id }.messages.let { rows ->
                rows.any { it.id == missing && it.status == Status.Unconfirmed } && rows.any { it.id == first && it.status in listOf(Status.Sent, Status.Delivered, Status.Read) }
            }
        }.single { it.id == danielle.id }.messages
        assertEquals(rows.size, rows.map { it.id }.distinct().size)
        assertNotNull(inbox.actionOptions(danielle.id, first))
        assertEquals(null, inbox.actionOptions(danielle.id, missing))
        inbox.close()
    }

    @Test fun warmingAnAlbumDoesNotSelectItOnAnotherRoute() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val list = inbox.until("the inbox") { it.any { chat -> chat.id == "google-direct:dad" } }
        val danielle = list.single { it.id == "messenger:danielle" }
        val dad = list.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { it.single { chat -> chat.id == dad.id }.loaded }
        val photos = listOf(OutgoingFile("one.jpg", "image/jpeg", byteArrayOf(1)), OutgoingFile("two.jpg", "image/jpeg", byteArrayOf(2)))
        inbox.prepareFiles(danielle.id, danielle.members.first(), photos)!!.join()
        inbox.prepareFiles(dad.id, dad.members.first(), photos)!!.join()
        val sent = inbox.sendFiles(dad.id, photos, "", dad.members.first())
        assertEquals(sent.files.map { it.first }, sent.ahead.map { it.id })
        assertTrue(sent.ahead.none { ALBUM_PART in it.id })
        inbox.until("both individual photos delivered") { rows -> rows.single { it.id == dad.id }.messages.filter { it.id in sent.ids }.let { it.size == 2 && it.all { m -> m.status == Status.Delivered } } }
        inbox.close()
    }

    @Test
    fun aVideoUploadIsNeverCachedAsItsThumbnail() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        val video = OutgoingFile("sample.mp4", "video/mp4", ByteArray(2048) { 42 })
        val id = inbox.sendFiles(dad.id, listOf(video), "", dad.members.first()).ids.single()
        val sent = inbox.until("the video confirmed") { list -> list.single { it.id == dad.id }.messages.any { it.id == id && it.status == Status.Delivered } }
            .single { it.id == dad.id }.messages.single { it.id == id }
        val media = (sent.body as Body.Photo).picture!!
        inbox.close()
        val thumbnail = kotlinx.coroutines.withTimeoutOrNull(200) { inbox.picture(media, inline = true) }
        assertEquals("an offline thumbnail must not return the original MP4 upload", null, thumbnail)
        Unit
    }

    @Test
    fun aSentVideoKeepsItsPosterButDownloadsTheOriginal() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        val poster = byteArrayOf(0xff.toByte(), 0xd8.toByte(), 1, 2, 3)
        val video = OutgoingFile("sample.mp4", "video/mp4", ByteArray(2048) { 42 }, thumbnail = poster)
        val id = inbox.sendFiles(dad.id, listOf(video), "", dad.members.first()).ids.single()
        val sent = inbox.until("the video confirmed") { list -> list.single { it.id == dad.id }.messages.any { it.id == id && it.status == Status.Delivered } }
            .single { it.id == dad.id }.messages.single { it.id == id }
        val body = sent.body as Body.Photo
        assertTrue(body.video)
        val media = body.picture!!
        val downloaded = File.createTempFile("video-original", ".mp4").apply { delete() }
        try {
            assertTrue(inbox.download(media, downloaded, save = true))
            assertArrayEquals(video.bytes, downloaded.readBytes())
        } finally { downloaded.delete() }
        inbox.close()
        assertArrayEquals("the picked poster survives confirmation without another connection", poster, inbox.picture(media, inline = true))
        Unit
    }

    /**
     * Send later with photos and files (protocol 37) against the server's own schedule: a set the server will not keep comes back for the composer; one it
     * keeps names its photo, which another device draws from the server by its place and takes back whole with Edit; and a file due a moment from now goes
     * at its time.
     */
    @Test
    fun keepsFilesForLater() = runBlocking {
        val saved = joined()
        val inbox = LiveInbox(scope, saved, "0.1-test")
        inbox.start()
        withTimeout(10_000) { inbox.canScheduleFiles.first { it } }
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        // Over one chunk, so its upload takes two.
        val photo = OutgoingFile("garden.png", "image/png", ByteArray(1024 * 1024 + 4096) { (it % 251).toByte() }, 640, 480)
        val notes = OutgoingFile("notes.txt", "text/plain", "Tomatoes, basil".toByteArray())
        // More than one, not all photos: refused by the server's own limit, and each a Not sent row of its own with nothing kept on the server.
        inbox.schedule(dad.id, "From the garden", java.time.Instant.now().plusSeconds(3600), dad.members.first(), null, listOf(photo, notes))
        val notSent = inbox.until("the files Not sent on their rows") { list -> list.single { it.id == dad.id }.messages.count { it.notSent != null } == 2 }
            .single { it.id == dad.id }.messages.filter { it.notSent != null }
        assertTrue("no Retry or Edit", notSent.all { it.notSent!!.reason != null && !it.notSent!!.canRetry && !it.notSent!!.canEdit })
        inbox.until("the refused stand-in gone") { list -> list.single { it.id == dad.id }.messages.none { it.scheduledFor != null } }
        notSent.forEach { inbox.dismissSend(it.notSent!!.sendId).join() }
        // Kept: the row names its photo, drawn under the id media.read knows it by, in its shape.
        inbox.schedule(dad.id, "From the garden", java.time.Instant.now().plusSeconds(3600), dad.members.first(), null, listOf(photo))
        val kept = inbox.until("kept with its photo") { list ->
            list.single { it.id == dad.id }.messages.any { it.scheduledFor != null && it.scheduled == Scheduled.Waiting && it.scheduledFiles.size == 1 }
        }.single { it.id == dad.id }.messages.single { it.scheduledFor != null }
        assertEquals("From the garden", (kept.body as Body.Text).text)
        val tile = kept.scheduledFiles.single().body as Body.Photo
        assertEquals(com.natvlabs.messagelink.protocol.ScheduledFiles.idOf(kept.id, 0), tile.picture!!.key)
        assertEquals(640f / 480f, tile.aspect, 0.001f)
        // Another device (a second connection: the server spaces out joins) has none of its bytes: it draws the photo from the server and takes it back
        // whole, read before the edit is asked.
        val other = LiveInbox(scope, saved, "0.1-test")
        other.start()
        val drawn = other.until("the row on the other device") { list ->
            list.firstOrNull { it.id == dad.id }?.messages?.any { it.id == kept.id && it.scheduledFiles.size == 1 } == true
        }.single { it.id == dad.id }.messages.single { it.id == kept.id }
        assertArrayEquals(photo.bytes, other.picture((drawn.scheduledFiles.single().body as Body.Photo).picture!!, inline = true))
        val taken = other.editScheduled(kept.id, dad.id)!!
        assertEquals("From the garden", taken.text)
        val file = taken.files.single()
        assertEquals("garden.png", file.name)
        assertEquals("image/png", file.mimeType)
        assertEquals(640, file.width)
        assertArrayEquals(photo.bytes, file.bytes)
        inbox.until("taken back for every device") { list -> list.single { it.id == dad.id }.messages.none { it.scheduledFor != null } }
        other.close()
        // A file with no words, due a moment from now: the server sends it at its time.
        inbox.open(dad.id)
        inbox.schedule(dad.id, "", java.time.Instant.now().plusSeconds(2), dad.members.first(), null, listOf(notes))
        inbox.until("sent with its file at its time") { list ->
            list.single { it.id == dad.id }.messages.let { messages ->
                messages.none { it.scheduledFor != null } && messages.any { it.scheduledFor == null && it.outgoing && (it.body as? Body.File)?.name == "notes.txt" }
            }
        }
        inbox.close()
    }

    /**
     * Send later against the server's own schedule: the seeded birthday message is drawn as kept, one due a moment from now is sent by the server with this
     * client doing nothing, and one taken back with Edit returns its words and leaves no row.
     */
    @Test
    fun keepsAndSendsLater() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        withTimeout(10_000) { inbox.canSchedule.first { it } }
        val first = inbox.until("the seeded message") { list -> list.any { it.id == "google-direct:dad" } && list.firstOrNull { it.id == "messenger:tommy" }?.messages?.any { it.scheduledFor != null } == true }
        val seed = first.single { it.id == "messenger:tommy" }.messages.single { it.scheduledFor != null }
        assertEquals(Scheduled.Waiting, seed.scheduled)
        assertEquals("Happy birthday Tommy! 🎂", (seed.body as Body.Text).text)
        val dad = first.single { it.id == "google-direct:dad" }
        inbox.schedule(dad.id, "Leaving now", java.time.Instant.now().plusSeconds(2), dad.members.first(), null)
        inbox.until("kept for Dad") { list -> list.single { it.id == dad.id }.messages.any { it.scheduledFor != null && (it.body as Body.Text).text == "Leaving now" } }
        inbox.open(dad.id)
        inbox.until("sent by the server at its time") { list ->
            list.single { it.id == dad.id }.messages.let { messages ->
                messages.none { it.scheduledFor != null } && messages.any { it.scheduledFor == null && it.outgoing && (it.body as? Body.Text)?.text == "Leaving now" }
            }
        }
        // Taken back: the words return and the row goes, here and for every device.
        assertEquals("Happy birthday Tommy! 🎂", inbox.editScheduled(seed.id, "messenger:tommy")?.text)
        inbox.until("the seed taken back") { list -> list.single { it.id == "messenger:tommy" }.messages.none { it.scheduledFor != null } }
        // A time the server will not take: refused, and the words go back to the draft rather than with the stand-in.
        val back = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { withTimeout(10_000) { inbox.wordsBack.first() } }
        inbox.schedule(dad.id, "Too late", java.time.Instant.now().minusSeconds(60), dad.members.first(), null)
        assertEquals(dad.id to "Too late", back.await().let { it.id to it.words })
        inbox.until("the refused stand-in gone, its words in the draft") { list ->
            list.single { it.id == dad.id }.let { chat -> chat.messages.none { it.scheduledFor != null } && chat.draft == "Too late" }
        }
        // One that answers a message comes back answering it, through the conversation it was to go through: words alone lost the reply.
        val tommy = first.single { it.id == "messenger:tommy" }
        inbox.open(tommy.id)
        val answered = inbox.until("Tommy opened") { list -> list.single { it.id == tommy.id }.loaded }
            .single { it.id == tommy.id }.messages.last { it.scheduledFor == null && it.body is Body.Text }
        inbox.schedule(tommy.id, "Sunday then", java.time.Instant.now().plusSeconds(3600), tommy.members.first(), answered.id)
        val reply = inbox.until("kept as a reply") { list -> list.single { it.id == tommy.id }.messages.any { it.scheduledFor != null && it.scheduled == Scheduled.Waiting } }
            .single { it.id == tommy.id }.messages.single { it.scheduledFor != null }
        val taken = inbox.editScheduled(reply.id, tommy.id)!!
        assertEquals("Sunday then", taken.text)
        assertEquals(tommy.id, taken.chatId)
        assertEquals(answered.id, taken.reply?.messageId)
        inbox.until("the reply taken back") { list -> list.single { it.id == tommy.id }.messages.none { it.scheduledFor != null } }
        // Taken back by a screen that left before the answer: the words go to the draft rather than with the cancelled caller, still answering the message.
        inbox.schedule(tommy.id, "See you Sunday", java.time.Instant.now().plusSeconds(3600), tommy.members.first(), answered.id)
        val kept = inbox.until("kept for Sunday") { list -> list.single { it.id == tommy.id }.messages.any { it.scheduledFor != null && it.scheduled == Scheduled.Waiting } }
            .single { it.id == tommy.id }.messages.single { it.scheduledFor != null }
        val given = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { withTimeout(10_000) { inbox.wordsBack.first() } }
        launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { inbox.editScheduled(kept.id, tommy.id) }.cancel()
        assertEquals(tommy.id to "See you Sunday", given.await().let { it.id to it.words })
        inbox.until("Sunday's taken back, its words in the draft") { list ->
            list.single { it.id == tommy.id }.let { chat -> chat.messages.none { it.scheduledFor != null } && chat.draft == "See you Sunday" }
        }
        assertEquals(answered.id, inbox.chats.value.single { it.id == tommy.id }.draftReply?.messageId)
        inbox.close()
    }

    /**
     * New chat against the sample's made-up people: the accounts and what each allows, finding somebody nobody has written to, opening a conversation with
     * them (listed while still empty), Instagram's first message, and a group.
     */
    @Test
    fun startsNewConversations() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }
        // accounts.list names Google's account alone, as the real server's does; the other three come from the identity's scopes.
        val accounts = withTimeout(10_000) { var all = inbox.directoryAccounts(); while (all.size < 4) { delay(50); all = inbox.directoryAccounts() }; all }
        assertEquals(4, accounts.size)
        val google = accounts.single { it.startsWith("google-direct:") }
        val instagram = accounts.single { it.startsWith("instagram:") }
        val messenger = accounts.single { it.startsWith("messenger:") }
        assertTrue(accounts.any { it.startsWith("gvoice:") })
        assertEquals(true, inbox.contactOptions(instagram)?.remoteSearch)
        assertEquals(true, inbox.groupOptions(messenger)?.allowed)
        val olivia = inbox.findContacts(google, "oliv").single()
        assertEquals("Olivia Hart", olivia.name)
        val opened = inbox.startDirect(olivia) as LiveInbox.Started.Opened
        inbox.until("Olivia's conversation, empty") { list -> list.any { it.id == opened.id && it.messages.isEmpty() } }
        // The same person again opens the same conversation.
        assertEquals(opened, inbox.startDirect(olivia))
        val jules = inbox.findContacts(instagram, "jules").single()
        assertTrue(inbox.startDirect(jules) is LiveInbox.Started.NeedsFirstMessage)
        val first = inbox.startWithMessage(jules, "Hi Jules") as LiveInbox.Started.Opened
        inbox.until("Jules's conversation with the first message") { list -> list.any { it.id == first.id && it.messages.any { m -> m.outgoing } } }
        val crew = listOf("danielle", "ben").map { inbox.findContacts(messenger, it).first() }
        val group = inbox.createGroup(messenger, crew, "Weekend") as LiveInbox.Started.Opened
        inbox.until("the group") { list -> list.any { it.id == group.id && it.title == "Weekend" && it.group } }
        inbox.close()
    }

    /** The other side types before it answers: the conversation shows who, and stops showing it when the answer comes. */
    @Test
    fun showsTyping() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        inbox.composing(dad.id, dad.members.first(), "On my")
        inbox.send(dad.id, "On my way", dad.members.first(), null)
        val typing = inbox.until("Dad typing") { list -> list.single { it.id == dad.id }.typing.isNotEmpty() }.single { it.id == dad.id }.typing.single()
        assertEquals("Dad", typing.name)
        inbox.until("Dad's answer, typing gone") { list -> list.single { it.id == dad.id }.let { it.typing.isEmpty() && !it.messages.last().outgoing } }
        inbox.close()
    }

    @Test
    fun catchesUpAfterTheServerRestarts() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        val first = inbox.until("the inbox") { list -> list.any { it.id.startsWith("merged:") } }
        val dad = first.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        // The server stops and comes back on the same port and folder (a new run: a new epoch). The phone keeps its token, reconnects by itself, reads
        // everything again, and a send goes through the new connection, not the dead one.
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        withTimeout(10_000) { inbox.link.first { it !is com.natvlabs.messagelink.protocol.Link.Connected } }
        launch(System.getenv("MESSAGES_SAMPLE_SERVER")!!, port)
        withTimeout(20_000) { inbox.link.first { it is com.natvlabs.messagelink.protocol.Link.Connected } }
        val local = inbox.send(dad.id, "Back again", dad.members.first(), null).ids.single()
        val sent = inbox.until("the send after the restart delivered") { list ->
            list.single { it.id == dad.id }.messages.any { it.id == local && it.status == Status.Delivered }
        }
        assertEquals("Back again", (sent.single { it.id == dad.id }.messages.single { it.id == local }.body as Body.Text).text)
        inbox.close()
    }

    private fun Chat.holdsWords(words: String) = messages.count { (it.body as? Body.Text)?.text == words }

    private object WireJsonForTest {
        // The id a send's receipt names, from the answer as it came.
        fun pendingId(answer: kotlinx.serialization.json.JsonElement) =
            com.natvlabs.messagelink.protocol.WireJson.decodeFromJsonElement(com.natvlabs.messagelink.protocol.SendReceipt.serializer(), answer).pendingMessageId
    }

    /**
     * A send still waiting for a connection when the app ends: by then its words are gone from the box and the draft on every device, so they are kept on
     * the phone before the draft goes. The server never having heard of them, the next run gives them back as the draft.
     */
    @Test
    fun aSendWaitingForAConnectionOutlivesTheAppEnding() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val first = LiveInbox(scope, saved, "0.1-test", memory)
        first.start()
        val dad = first.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        withTimeout(10_000) { first.link.first { it !is com.natvlabs.messagelink.protocol.Link.Connected } }
        first.send(dad.id, "Home by six", dad.members.first(), null)
        withTimeout(5_000) { while (memory.sends.none { it.text == "Home by six" }) delay(10) }
        first.close()
        launch(System.getenv("MESSAGES_SAMPLE_SERVER")!!, port)
        val second = LiveInbox(scope, saved, "0.1-test", memory)
        val said = async { withTimeout(20_000) { second.notices.first() } }
        delay(50)
        second.start()
        second.until("the words back in the draft, and no row left for them") { list -> list.singleOrNull { it.id == dad.id }?.let { it.draft == "Home by six" && it.holdsWords("Home by six") == 0 } == true }
        assertEquals(LiveInbox.NOT_SENT_BEFORE, said.await())
        withTimeout(5_000) { while (memory.sends.isNotEmpty()) delay(10) }
        second.close()
    }

    /** One the server did take, its answer lost as the app ended: asked of the journal and shown once. It never goes back to the draft to be sent twice. */
    @Test
    fun aSendTheServerTookIsNotGivenBackAfterTheAppEnded() = runBlocking {
        val saved = joined()
        val pc = saved.connect("0.1-test-pc")
        val operation = java.util.UUID.randomUUID().toString().replace("-", "")
        try {
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(
                com.natvlabs.messagelink.protocol.SendTextParams(operation, "messenger:tommy", "It went")))
        } finally { pc.close() }
        val memory = Kept().apply { sends = listOf(KeptSend(listOf(operation), "messenger:tommy", "messenger:tommy", "It went", java.time.Instant.now(), left = true)) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        inbox.until("its one copy") { list -> list.single { it.id == "messenger:tommy" }.let { it.loaded && it.holdsWords("It went") == 1 } }
        withTimeout(5_000) { while (memory.sends.isNotEmpty()) delay(10) }
        assertNull(inbox.chats.value.single { it.id == "messenger:tommy" }.draft)
        inbox.close()
    }

    /**
     * One that may have left and that the server's journal doesn't know is not proof it never went: a restored server, or a request still on its way, answer the same. It stays
     * "May not have sent", is kept across runs however old, is never offered as a draft to send again, and goes only when the person dismisses it.
     */
    @Test
    fun aSendThatMayHaveLeftStaysUnsureUntilDismissed() = runBlocking {
        val saved = joined()
        val old = java.time.Instant.now().minus(java.time.Duration.ofDays(3))
        val memory = Kept().apply { sends = listOf(KeptSend(listOf("unheard-of"), "messenger:tommy", "messenger:tommy", "Did it go", old, left = true)) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        val row = inbox.until("its row") { list -> list.single { it.id == "messenger:tommy" }.let { it.loaded && it.holdsWords("Did it go") == 1 } }
            .single { it.id == "messenger:tommy" }.messages.single { (it.body as? Body.Text)?.text == "Did it go" }
        assertEquals(Status.Unknown, row.status)
        delay(1000)
        assertNull("never a draft to send again", inbox.chats.value.single { it.id == "messenger:tommy" }.draft)
        assertEquals("still kept", 1, memory.sends.size)
        inbox.dismissSend(row.id)
        inbox.until("dismissed") { list -> list.single { it.id == "messenger:tommy" }.holdsWords("Did it go") == 0 }
        withTimeout(5_000) { while (memory.sends.isNotEmpty()) delay(10) }
        inbox.close()
    }

    /** A next message typed while the last one is being saved: the send cleared whatever the draft held by then, the new words with it. */
    @Test
    fun aSendLeavesTheNextMessagesDraftAlone() = runBlocking {
        val memory = Kept()
        val inbox = LiveInbox(scope, joined(), "0.1-test", memory)
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        val disk = java.util.concurrent.CountDownLatch(1)
        memory.slowSends = disk
        inbox.send(dad.id, "The first message", dad.members.first(), null)
        delay(200)
        inbox.setDraft(dad.id, "The next message")
        inbox.until("the next message's draft") { list -> list.single { it.id == dad.id }.draft == "The next message" }
        memory.slowSends = null
        disk.countDown()
        inbox.open(dad.id)
        inbox.until("the first one sent") { list -> list.single { it.id == dad.id }.let { it.loaded && it.holdsWords("The first message") == 1 } }
        delay(800)
        assertEquals("The next message", inbox.chats.value.single { it.id == dad.id }.draft)
        inbox.close()
    }

    /** Files that went and words that never left: what became of the files says nothing of the words, which go back to the draft. */
    @Test
    fun wordsThatNeverLeftComeBackThoughTheirFilesWent() = runBlocking {
        val saved = joined()
        val pc = saved.connect("0.1-test-pc")
        val part = java.util.UUID.randomUUID().toString().replace("-", "")
        try {
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(
                com.natvlabs.messagelink.protocol.SendTextParams(part, "messenger:tommy", "Stands for a photo")))
        } finally { pc.close() }
        val memory = Kept().apply { sends = listOf(KeptSend(listOf(part), "messenger:tommy", "messenger:tommy", "Words after it", java.time.Instant.now(), files = 1, parts = 1, wordsOperation = "never-asked", wordsApart = true)) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        val said = async { withTimeout(20_000) { inbox.notices.first() } }
        delay(50)
        inbox.start()
        inbox.until("the words back") { list -> list.singleOrNull { it.id == "messenger:tommy" }?.draft == "Words after it" }
        assertEquals(LiveInbox.NOT_SENT_BEFORE, said.await())
        withTimeout(5_000) { while (memory.sends.isNotEmpty()) delay(10) }
        inbox.close()
    }

    /** A merge that has ended by the time its words come back: they go to the conversation they were sent through, not to a row nothing shows. */
    @Test
    fun wordsGoBackToTheirConversationWhenTheirMergeHasEnded() = runBlocking {
        val memory = Kept().apply { sends = listOf(KeptSend(listOf("never-left"), "merged:long-gone", "messenger:tommy", "From a merge", java.time.Instant.now())) }
        val inbox = LiveInbox(scope, joined(), "0.1-test", memory)
        inbox.start()
        inbox.until("the words back") { list -> list.singleOrNull { it.id == "messenger:tommy" }?.draft == "From a merge" }
        withTimeout(5_000) { while (memory.sends.isNotEmpty()) delay(10) }
        inbox.close()
    }

    /** A conversation that has left a merge which still exists: its words go back to it, not under the merge, whose next send would use another conversation. */
    @Test
    fun wordsGoBackToTheirConversationWhenItLeftAMergeThatGoesOn() = runBlocking {
        val saved = joined()
        val first = LiveInbox(scope, saved, "0.1-test")
        first.start()
        val merge = first.until("the inbox") { list -> list.any { it.id.startsWith("merged:") } }.first { it.id.startsWith("merged:") }
        first.close()
        val memory = Kept().apply { sends = listOf(KeptSend(listOf("never-left"), merge.id, "messenger:tommy", "Not from that merge", java.time.Instant.now())) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the words back") { list -> list.singleOrNull { it.id == "messenger:tommy" }?.draft == "Not from that merge" }
        assertNull(inbox.chats.value.single { it.id == merge.id }.draft)
        inbox.close()
    }

    /** Marked as never left and asked anyway, a next start would have said a message that may have gone certainly did not. A mark that can't be written stops it. */
    @Test
    fun aSendThatCannotBeMarkedAsLeavingIsNotAsked() = runBlocking {
        val memory = Kept()
        val inbox = LiveInbox(scope, joined(), "0.1-test", memory)
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        withTimeout(10_000) { inbox.link.first { it !is com.natvlabs.messagelink.protocol.Link.Connected } }
        inbox.send(dad.id, "Never asked", dad.members.first(), null)
        withTimeout(5_000) { while (memory.sends.none { it.text == "Never asked" && !it.left }) delay(10) }
        memory.sendsFail = true
        launch(System.getenv("MESSAGES_SAMPLE_SERVER")!!, port)
        inbox.until("the words back") { list -> list.single { it.id == dad.id }.let { it.draft == "Never asked" && it.holdsWords("Never asked") == 0 } }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        delay(500)
        assertEquals("it never went", 0, inbox.chats.value.single { it.id == dad.id }.holdsWords("Never asked"))
        inbox.close()
    }

    /** A recalled send is not taken for an earlier row with its words, which it knew at the time was not its copy: that would lose its only record. */
    @Test
    fun aRecalledSendIsNotMistakenForARowItKnewOf() = runBlocking {
        val saved = joined()
        val first = LiveInbox(scope, saved, "0.1-test")
        first.start()
        first.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        val pc = saved.connect("0.1-test-pc")
        val receipt = try {
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(
                com.natvlabs.messagelink.protocol.SendTextParams(java.util.UUID.randomUUID().toString(), "messenger:tommy", "Same words")))
        } finally { pc.close() }
        first.close()
        val earlier = WireJsonForTest.pendingId(receipt)
        val memory = Kept().apply { sends = listOf(KeptSend(listOf("unheard-of"), "messenger:tommy", "messenger:tommy", "Same words", java.time.Instant.now(), left = true, known = listOf(earlier))) }
        val inbox = LiveInbox(scope, saved, "0.1-test", memory)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        inbox.until("both rows") { list -> list.single { it.id == "messenger:tommy" }.let { it.loaded && it.holdsWords("Same words") == 2 } }
        delay(500)
        assertEquals("its record kept", 1, memory.sends.size)
        inbox.close()
    }

    /** A connection that is open does not excuse a send already past its wait, as after Android has held the app frozen: it stays Not sent. */
    @Test
    fun aSendPastItsWaitDoesNotGoThoughConnected() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.sendWaitMillis = 0
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        val local = inbox.send(dad.id, "Long past it", dad.members.first(), null).ids.single()
        inbox.until("Not sent on its row") { list -> list.single { it.id == dad.id }.messages.singleOrNull { it.id == local }?.notSent?.reason == LiveInbox.NO_CONNECTION }
        delay(1000)
        assertEquals("it never went", 1, inbox.chats.value.single { it.id == dad.id }.holdsWords("Long past it"))
        assertEquals(Status.Failed, inbox.chats.value.single { it.id == dad.id }.messages.single { it.id == local }.status)
        inbox.close()
    }

    /**
     * A send that did not go never places its conversation in the list, as on the PC, whose list goes by the server's time: a reply after it puts the
     * conversation by the reply, above one whose message came between them.
     */
    @Test
    fun aReplyAfterASendThatDidNotGoPlacesItsConversation() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.sendWaitMillis = 0
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } && list.any { it.id == "messenger:danielle" } }
            .single { it.id == "google-direct:dad" }
        val local = inbox.send(dad.id, "Never went", dad.members.first(), null).ids.single()
        inbox.until("Not sent on its row") { list -> list.single { it.id == dad.id }.messages.singleOrNull { it.id == local }?.notSent != null }
        delay(20)
        say("messenger:danielle In between")
        inbox.until("Danielle's message") { list -> list.single { it.id == "messenger:danielle" }.messages.any { (it.body as? Body.Text)?.text == "In between" } }
        delay(20)
        say("Dad After it")
        val list = inbox.until("Dad's reply") { list -> list.single { it.id == dad.id }.messages.any { (it.body as? Body.Text)?.text == "After it" } }
        val order = InboxOrder.of(list, null).map { it.id }
        assertTrue("Dad's reply puts him above Danielle: $order", order.indexOf(dad.id) < order.indexOf("messenger:danielle"))
        inbox.close()
    }

    /**
     * Past its wait for a connection a send is Not sent on its row (not back in the message box), with why and Retry, and never goes by itself when the
     * app next connects, however much later. A refusal by the service is NotSentTest's.
     */
    @Test
    fun aSendStopsWaitingForAConnection() = runBlocking {
        val memory = Kept()
        val inbox = LiveInbox(scope, joined(), "0.1-test", memory)
        inbox.sendWaitMillis = 300
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        withTimeout(10_000) { inbox.link.first { it !is com.natvlabs.messagelink.protocol.Link.Connected } }
        val local = inbox.send(dad.id, "Too late now", dad.members.first(), null).ids.single()
        val row = inbox.until("Not sent on its row") { list -> list.single { it.id == dad.id }.messages.singleOrNull { it.id == local }?.notSent != null }
            .single { it.id == dad.id }.messages.single { it.id == local }
        assertEquals(LiveInbox.NO_CONNECTION, row.notSent!!.reason)
        assertTrue(row.notSent!!.canRetry)
        assertTrue(inbox.chats.value.single { it.id == dad.id }.draft.isNullOrBlank())
        withTimeout(5_000) { while (memory.sends.singleOrNull()?.refused != LiveInbox.NO_CONNECTION) delay(10) }
        launch(System.getenv("MESSAGES_SAMPLE_SERVER")!!, port)
        withTimeout(20_000) { inbox.link.first { it is com.natvlabs.messagelink.protocol.Link.Connected } }
        delay(500)
        assertEquals("it never went by itself", Status.Failed, inbox.chats.value.single { it.id == dad.id }.messages.single { it.id == local }.status)
        inbox.close()
    }

    /**
     * The same words as a message from a moment before. The older row is never taken for the new send's copy before the send is even asked: the new row
     * would be dropped as a repeat of the older one's id, and a message that went would be missing from the phone.
     */
    @Test
    fun aSendIsNotMistakenForAnEarlierMessageWithItsWords() = runBlocking {
        relaunch(0, "--send-wait", "1000")
        val saved = joined()
        val inbox = LiveInbox(scope, saved, "0.1-test")
        inbox.start()
        val dad = inbox.until("the inbox") { list -> list.any { it.id == "google-direct:dad" } }.single { it.id == "google-direct:dad" }
        inbox.open(dad.id)
        inbox.until("Dad opened") { list -> list.single { it.id == dad.id }.loaded }
        val pc = saved.connect("0.1-test-pc")
        try {
            pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(
                com.natvlabs.messagelink.protocol.SendTextParams(java.util.UUID.randomUUID().toString(), dad.id, "OK")))
            inbox.until("the PC's message") { list -> list.single { it.id == dad.id }.holdsWords("OK") == 1 }
            val local = inbox.send(dad.id, "OK", dad.members.first(), null).ids.single()
            inbox.until("both, the new one its own") { list -> list.single { it.id == dad.id }.let { chat ->
                chat.holdsWords("OK") == 2 && chat.messages.count { it.id == local } == 1 } }
            inbox.until("the new one taken") { list -> list.single { it.id == dad.id }.messages.single { it.id == local }.status == Status.Delivered }
            assertEquals(2, inbox.chats.value.single { it.id == dad.id }.holdsWords("OK"))
        } finally { pc.close() }
        inbox.close()
    }

    /** Edit message, as on the PC: the words change once the service has taken them, only what the server offers can be, and a message that isn't held is refused. */
    @Test
    fun aMessageIsEditedOnceTheServiceTakesIt() = runBlocking {
        val saved = joined()
        val phone = LiveInbox(scope, saved, "0.1-test")
        phone.start()
        val tommy = "messenger:tommy"
        val chat = phone.until("the list") { list -> list.any { it.id == tommy } }.single { it.id == tommy }
        phone.open(tommy)
        val local = phone.send(tommy, "Words with a tpyo", chat.members.first(), null).ids.single()
        // The row keeps the id it was drawn with, and the server is asked by the real one: it can be edited once the service has answered for it.
        val sent = withTimeout(10_000) {
            while (phone.actionOptions(tommy, local)?.canEdit != true) delay(50)
            phone.chats.value.single { it.id == tommy }.messages.single { it.id == local }
        }
        assertEquals(LiveInbox.Edited.Done, phone.editMessage(tommy, sent.id, "Words with a tpyo", "Words with a typo"))
        phone.until("the new words") { list -> list.single { it.id == tommy }.messages.any { (it.body as? com.natvlabs.messagelink.model.Body.Text)?.text == "Words with a typo" && it.edited } }
        assertEquals(LiveInbox.Edited.Refused, phone.editMessage(tommy, "no-such-message", null, "Anything"))
        phone.close()
    }

    /** A notification or car reply that certainly didn't go is not lost: its words wait for the app, then join the draft. */
    @Test
    fun theWordsOfAReplyThatDidNotGoComeBackAsADraft() = runBlocking {
        val saved = joined()
        val tommy = "messenger:tommy"
        val kept = Kept().apply { replies = listOf(KeptReply(tommy, "Said in the car")) }
        val phone = LiveInbox(scope, saved, "0.1-test", kept)
        phone.start()
        phone.until("the words in the draft") { list -> list.firstOrNull { it.id == tommy }?.draft == "Said in the car" }
        withTimeout(10_000) { while (kept.replies.isNotEmpty()) delay(20) }
        // One that comes while the app runs, beside what is there.
        kept.replies = listOf(KeptReply(tommy, "And this"))
        phone.takeBackReplies()
        phone.until("both") { list -> list.single { it.id == tommy }.draft == "Said in the car\nAnd this" }
        withTimeout(10_000) { while (kept.replies.isNotEmpty()) delay(20) }
        phone.setDraft(tommy, "")
        phone.keepDraft(tommy)
        phone.close()
    }

    /**
     * An arrival lifts Instagram's archive here for good, not only in the phone's own judgment: judged here alone, with the PC off, the person's own
     * reply puts the conversation back in Archived.
     */
    @Test
    fun aReplyDoesNotPutAnInstagramChatBackInArchived() = runBlocking {
        val saved = joined()
        val phone = LiveInbox(scope, saved, "0.1-test")
        phone.start()
        val instagram = phone.until("the list") { list -> list.any { !it.merged && it.members.singleOrNull()?.service == com.natvlabs.messagelink.model.Service.Instagram } }
            .first { !it.merged && it.members.singleOrNull()?.service == com.natvlabs.messagelink.model.Service.Instagram }.id
        assertTrue(phone.archive(instagram, true))
        phone.until("archived") { list -> list.single { it.id == instagram }.archived }
        delay(1100)
        say("$instagram Back again")
        phone.until("back in the inbox") { list -> !list.single { it.id == instagram }.archived }
        phone.open(instagram)
        phone.send(instagram, "A reply", phone.chats.value.single { it.id == instagram }.members.first(), null)
        phone.until("the reply in the list") { list -> list.single { it.id == instagram }.messages.any { (it.body as? com.natvlabs.messagelink.model.Body.Text)?.text == "A reply" } }
        delay(500)
        assertTrue("the reply archived it again", !phone.chats.value.single { it.id == instagram }.archived)
        phone.close()
    }

    /**
     * A draft follows another device once it is shared. Kept here whatever another device did, words sent on the PC would stay here to be sent again,
     * and the PC's longer draft would be overwritten by the next key pressed here.
     */
    @Test
    fun aDraftFollowsAnotherDeviceOnceItIsShared() = runBlocking {
        val saved = joined()
        val phone = LiveInbox(scope, saved, "0.1-test")
        val other = LiveInbox(scope, saved, "0.1-test-pc")
        phone.start()
        other.start()
        val tommy = "messenger:tommy"
        phone.until("the phone's inbox") { list -> list.any { it.id == tommy } }
        other.until("the other inbox") { list -> list.any { it.id == tommy } }
        phone.setDraft(tommy, "Typed on the phone")
        phone.keepDraft(tommy)
        other.until("the draft on the other") { list -> list.single { it.id == tommy }.draft == "Typed on the phone" }
        other.setDraft(tommy, "Typed on the phone and made longer")
        other.keepDraft(tommy)
        phone.until("the longer draft") { list -> list.single { it.id == tommy }.draft == "Typed on the phone and made longer" }
        // Sent elsewhere: the row goes, and so do the words here.
        other.setDraft(tommy, "")
        other.keepDraft(tommy)
        phone.until("the draft gone") { list -> list.single { it.id == tommy }.draft == null }
        // The conversation open here keeps its words until it is left: they are what is in its box.
        phone.open(tommy)
        phone.setDraft(tommy, "Mine, in the box")
        phone.keepDraft(tommy)
        other.until("the open one's draft") { list -> list.single { it.id == tommy }.draft == "Mine, in the box" }
        other.setDraft(tommy, "Theirs")
        other.keepDraft(tommy)
        delay(500)
        assertEquals("Mine, in the box", phone.chats.value.single { it.id == tommy }.draft)
        phone.close(tommy)
        phone.until("the other's once left") { list -> list.single { it.id == tommy }.draft == "Theirs" }
        // One typed and not yet shared is never let go of, whatever arrives.
        phone.setDraft(tommy, "Still being typed")
        other.setDraft("google-direct:dad", "Something else entirely")
        other.keepDraft("google-direct:dad")
        phone.until("the other row") { list -> list.single { it.id == "google-direct:dad" }.draft == "Something else entirely" }
        assertEquals("Still being typed", phone.chats.value.single { it.id == tommy }.draft)
        phone.close()
        other.close()
    }

    /** Mark all read reaches a conversation opened before the last connection, which goes stale: it is never skipped without a word. */
    @Test
    fun markAllReadReachesAConversationGoneStale() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        inbox.until("Tommy opened") { list -> list.single { it.id == "messenger:tommy" }.loaded }
        inbox.close("messenger:tommy").join()
        relaunch(port)
        withTimeout(20_000) { inbox.link.first { it is com.natvlabs.messagelink.protocol.Link.Connected } }
        delay(500)
        say("Tommy Are you there?")
        inbox.until("Tommy unread") { list -> list.single { it.id == "messenger:tommy" }.unread > 0 }
        inbox.markRead("messenger:tommy", explicit = true)
        inbox.until("Tommy read") { list -> list.single { it.id == "messenger:tommy" }.unread == 0 }
        inbox.close()
    }

    /**
     * A conversation with nothing kept on the phone, opened while the server is away, waits with an empty thread (never the list's newest alone); when the
     * server is back, the reconnect reads its page, and it draws whole.
     */
    @Test
    fun aConversationOpenedAwayFromTheServerLoadsWhenItIsBack() = runBlocking {
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val reads = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, joined(), "0.1-test", log = logs::add, readOnPhone = { id, _ -> reads += id })
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        withTimeout(20_000) { inbox.link.first { it !is com.natvlabs.messagelink.protocol.Link.Connected } }
        inbox.open("messenger:tommy")
        val waiting = inbox.until("Tommy open") { list -> list.single { it.id == "messenger:tommy" }.let { !it.loaded && it.messages.isNotEmpty() } }
            .single { it.id == "messenger:tommy" }
        assertTrue("an empty thread", ThreadCopy.thread(waiting).messages.none { it.scheduledFor == null })
        // Back in front while it waits: not read up to a line it does not show.
        inbox.setForeground(false).join()
        inbox.setForeground(true).join()
        said(logs, "the read held back") { it == "live read held back reason=stale members=1" }
        assertTrue("read while its thread waited", "messenger:tommy" !in reads)
        relaunch(port)
        val loaded = inbox.until("Tommy's page, read at the reconnect") { list -> list.single { it.id == "messenger:tommy" }.loaded }.single { it.id == "messenger:tommy" }
        assertTrue(ThreadCopy.thread(loaded).messages.count { it.scheduledFor == null } > 1)
        withTimeout(10_000) { while ("messenger:tommy" !in reads) delay(20) }
        inbox.close()
    }

    // The inbox through [relay], joined as [saved].
    private fun through(relay: Relay, saved: SavedServer, typingClock: () -> Long = { android.os.SystemClock.elapsedRealtime() },
        log: (String) -> Unit = {}, readOnPhone: (String, com.natvlabs.messagelink.push.Merges) -> Unit = { _, _ -> }) =
        LiveInbox(scope, SavedServer(ServerAddress("127.0.0.1", relay.port), saved.deviceId, saved.pin, saved.token), "0.1-test", log = log,
            readOnPhone = readOnPhone, typingClock = typingClock)

    // ---- When an automatic read fires ----
    // Whether a read fired is said twice over: each read the phone made (readOnPhone, which its notifications hear of) and the server's own unread count.
    // One that must not fire is given a moment and a half to show it would have.

    // Someone writes in [id], and the phone's list shows it unread.
    private suspend fun LiveInbox.writesIn(id: String, words: String) {
        say("$id $words")
        until("$words in $id, unread") { list -> list.single { it.id == id }.let { chat -> chat.unread > 0 && chat.holdsWords(words) == 1 } }
    }

    // The server's own unread count for [id], over a connection of its own.
    private suspend fun unreadOnServer(saved: SavedServer, id: String): Int {
        val connection = saved.connect("0.1-test")
        try {
            return connection.call(com.natvlabs.messagelink.protocol.Methods.ChatsGet,
                com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ChatIdParams(id)),
                com.natvlabs.messagelink.protocol.ChatSummary.serializer()).unreadCount
        } finally { connection.close() }
    }

    // [id] read: by the phone ([reads] gains it past [since]) and at the server.
    private suspend fun readAt(saved: SavedServer, reads: List<String>, since: Int, id: String, what: String) = try {
        withTimeout(10_000) {
            while (reads.toList().drop(since).none { it == id }) delay(20)
            while (unreadOnServer(saved, id) != 0) delay(50)
        }
    } catch (e: Exception) {
        throw AssertionError("$what: never read", e)
    }

    // [id] not read since [since]: neither by the phone nor at the server, a moment and a half on.
    private suspend fun notRead(saved: SavedServer, reads: List<String>, since: Int, id: String, what: String) {
        delay(1_500)
        assertTrue("$what: read on the phone", reads.toList().drop(since).none { it == id })
        assertTrue("$what: read at the server", unreadOnServer(saved, id) > 0)
    }

    /**
     * Opened with the app behind, a conversation is not read, nor is what arrives in it while the app stays behind; back in front, it is read. In front,
     * what arrives is read at once.
     */
    @Test
    fun aConversationOpenBehindIsReadWhenTheAppComesToTheFront() = runBlocking {
        val saved = joined()
        val reads = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, saved, "0.1-test", readOnPhone = { id, _ -> reads += id })
        val dad = "google-direct:dad"
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == dad } }
        inbox.writesIn(dad, "Opened behind")
        inbox.setForeground(false).join()
        inbox.open(dad)
        inbox.until("Dad opened") { list -> list.single { it.id == dad }.loaded }
        notRead(saved, reads, 0, dad, "opened behind")
        assertTrue("shown read early while behind", inbox.chats.value.single { it.id == dad }.unread > 0)
        inbox.setForeground(true).join()
        readAt(saved, reads, 0, dad, "back in front")
        inbox.setForeground(false).join()
        var since = reads.size
        inbox.writesIn(dad, "Arrived behind")
        notRead(saved, reads, since, dad, "arrived behind")
        inbox.setForeground(true).join()
        readAt(saved, reads, since, dad, "back in front after an arrival")
        since = reads.size
        say("$dad Arrived in front")
        inbox.until("its arrival") { list -> list.single { it.id == dad }.holdsWords("Arrived in front") == 1 }
        readAt(saved, reads, since, dad, "arrived in front")
        inbox.close()
    }

    /** Left before its page came, a conversation is not read when the page comes, and its early mark goes; opened again, that visit reads it. */
    @Test
    fun aConversationLeftBeforeItsPageCameIsNotRead() = runBlocking {
        Relay(port).use { relay ->
            val saved = joined()
            val reads = Collections.synchronizedList(mutableListOf<String>())
            val inbox = through(relay, saved, readOnPhone = { id, _ -> reads += id })
            val dad = "google-direct:dad"
            inbox.start()
            inbox.until("the inbox") { list -> list.any { it.id == dad } }
            inbox.writesIn(dad, "Left before the page")
            relay.holding = true
            inbox.open(dad)
            inbox.until("shown read as it opens") { list -> list.single { it.id == dad }.unread == 0 }
            inbox.close(dad).join()
            inbox.until("unread again as it is left") { list -> list.single { it.id == dad }.unread > 0 }
            relay.holding = false
            notRead(saved, reads, 0, dad, "left before its page")
            inbox.open(dad)
            readAt(saved, reads, 0, dad, "opened again")
            inbox.close()
        }
    }

    /**
     * Opened at another app's asking (an sms: link), a conversation is not read by being on screen, shown read early, read back in front or read on an
     * arrival, until the person touches it; a touch in another conversation ends nothing.
     */
    @Test
    fun aConversationAnotherAppOpenedIsReadOnlyOnceTouched() = runBlocking {
        val saved = joined()
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val reads = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, saved, "0.1-test", log = logs::add, readOnPhone = { id, _ -> reads += id })
        val dad = "google-direct:dad"
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == dad } && list.any { it.id == "messenger:tommy" } }
        inbox.writesIn(dad, "From a link")
        inbox.holdRead(dad)
        inbox.open(dad)
        inbox.until("Dad opened") { list -> list.single { it.id == dad }.loaded }
        said(logs, "the read held back") { it == "live read held back reason=outside" }
        notRead(saved, reads, 0, dad, "opened from a link")
        assertTrue("shown read early", inbox.chats.value.single { it.id == dad }.unread > 0)
        inbox.setForeground(false).join()
        inbox.setForeground(true).join()
        inbox.writesIn(dad, "Still held")
        notRead(saved, reads, 0, dad, "back in front and an arrival")
        inbox.touched("messenger:tommy")
        notRead(saved, reads, 0, dad, "a touch elsewhere")
        inbox.touched(dad)
        said(logs, "the hold ended") { it == "live read hold ended reason=touched" }
        readAt(saved, reads, 0, dad, "touched")
        inbox.close()
    }

    /** A hold lasts for the visit it opened: opened again by the person, the conversation is read, and opening another one first ends it too. */
    @Test
    fun aHoldLastsForTheVisitItOpened() = runBlocking {
        val saved = joined()
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val reads = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, saved, "0.1-test", log = logs::add, readOnPhone = { id, _ -> reads += id })
        val dad = "google-direct:dad"
        val tommy = "messenger:tommy"
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == dad } && list.any { it.id == tommy } }
        inbox.writesIn(dad, "From a link")
        inbox.holdRead(dad)
        inbox.open(dad)
        inbox.until("Dad opened") { list -> list.single { it.id == dad }.loaded }
        said(logs, "the read held back") { it == "live read held back reason=outside" }
        inbox.close(dad).join()
        notRead(saved, reads, 0, dad, "left while held")
        inbox.open(dad)
        readAt(saved, reads, 0, dad, "opened again")
        inbox.close(dad).join()
        inbox.writesIn(dad, "Another link")
        inbox.writesIn(tommy, "Meanwhile")
        val since = reads.size
        inbox.holdRead(dad)
        inbox.open(tommy)
        readAt(saved, reads, since, tommy, "another conversation opened")
        inbox.close(tommy).join()
        inbox.open(dad)
        readAt(saved, reads, since, dad, "opened after another")
        inbox.close()
    }

    // Typing in [id] until the server says a note came, as the host's typing.canSend and the shared rows arrive a moment after connecting.
    private suspend fun typedUntilHeard(inbox: LiveInbox, id: String, ms: Long = 10_000) {
        val chat = inbox.chats.value.single { it.id == id }
        try {
            withTimeout(ms) {
                while (lines.toList().none { it.contains(">> Typing $id on") }) {
                    inbox.composing(id, chat.members.first(), "Hello")
                    delay(100)
                }
            }
        } catch (e: Exception) {
            throw AssertionError("no typing note for $id reached the server", e)
        }
    }

    private suspend fun LiveInbox.reconnected() {
        withTimeout(10_000) { link.first { it !is com.natvlabs.messagelink.protocol.Link.Connected } }
        withTimeout(10_000) { link.first { it is com.natvlabs.messagelink.protocol.Link.Connected } }
    }

    /**
     * Typing goes on after a lost connection: the feed resumes on the next one with no State frame, so the flag the host's state set must outlive the
     * connection, or the contact never sees typing again for the life of the process.
     */
    @Test
    fun typingGoesOnAfterALostConnection() = runBlocking {
        Relay(port).use { relay ->
            val inbox = through(relay, joined())
            inbox.start()
            inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } && list.any { it.id == "google-direct:dad" } }
            typedUntilHeard(inbox, "messenger:tommy")
            relay.drop()
            inbox.reconnected()
            // Another conversation, as one note a conversation goes every five seconds at most.
            typedUntilHeard(inbox, "google-direct:dad", ms = 3_000)
            inbox.close()
        }
    }

    /**
     * A typing note goes once, on the connection open when it was decided: one whose connection ended before its answer is not asked again on the next,
     * where it would tell the contact of typing that has long stopped.
     */
    @Test
    fun aTypingNoteNeverCrossesAReconnect() = runBlocking {
        Relay(port).use { relay ->
            val inbox = through(relay, joined())
            inbox.start()
            inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } && list.any { it.id == "google-direct:dad" } }
            typedUntilHeard(inbox, "messenger:tommy")
            // Decided and handed to the connection, which ends before the server hears it.
            relay.holding = true
            val dad = inbox.chats.value.single { it.id == "google-direct:dad" }
            inbox.composing(dad.id, dad.members.first(), "Hello")
            delay(300)
            relay.drop()
            relay.holding = false
            inbox.reconnected()
            delay(1_500)
            assertTrue("the note was asked again on the next connection", lines.toList().none { it.contains(">> Typing google-direct:dad on") })
            inbox.close()
        }
    }

    /**
     * A typing note waiting on the activity's answer sends nothing once Send has emptied the composer: words the app puts in (the empty box after a send)
     * never reach composing, so the note would otherwise go out after the message.
     */
    @Test
    fun aClearedComposerSendsNoTypingNote() = runBlocking {
        Relay(port).use { relay ->
            // A clock that moves, so the activity is told and spaced as on the phone.
            val inbox = through(relay, joined(), typingClock = { System.nanoTime() / 1_000_000 })
            inbox.start()
            inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } && list.any { it.id == "google-direct:dad" } }
            typedUntilHeard(inbox, "messenger:tommy")
            // Past the activity's spacing, so the next keystroke tells the activity first and its typing note waits for that answer.
            delay(Typing.ACTIVITY_SPACING_MS + 300)
            relay.holding = true
            val dad = inbox.chats.value.single { it.id == "google-direct:dad" }
            inbox.composing(dad.id, dad.members.first(), "Hello")
            delay(300)
            inbox.composerCleared(dad.id)
            relay.holding = false
            delay(1_500)
            assertTrue("a typing note went after the composer was emptied", lines.toList().none { it.contains(">> Typing google-direct:dad on") })
            inbox.close()
        }
    }

    /**
     * The Reactions sheet's remove only ever takes away: a second tap on the row, answered with options read after the first removal went (the message
     * no longer lists the emoji to take away, only to add), sends nothing, never remove=false, which puts the reaction back.
     * What the server holds is read back from the server itself.
     */
    @Test
    fun theSheetsRemoveNeverAddsAReaction() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        // Not the seeded Send later, which is no message of the conversation's yet.
        val message = inbox.until("Tommy opened") { list -> list.single { it.id == "messenger:tommy" }.loaded }.single { it.id == "messenger:tommy" }
            .messages.last { it.scheduledFor == null && it.body is Body.Text }
        suspend fun mine(): List<String> = inbox.actionOptions("messenger:tommy", message.id)!!.removeReactions
        suspend fun until(what: String, condition: (List<String>) -> Boolean) = try {
            withTimeout(10_000) { while (!condition(mine())) delay(50) }
        } catch (e: Exception) {
            throw AssertionError("$what never held on the server; it holds ${mine()}", e)
        }
        inbox.react("messenger:tommy", message.id, "😮")
        until("this account's 😮") { "😮" in it }
        inbox.react("messenger:tommy", message.id, "😮", removeOnly = true)
        until("the 😮 taken away") { "😮" !in it }
        // The second tap: the options just read (kept for it, as the menu's are) offer 😮 to add, not to take away.
        assertTrue("😮 is offered to add", "😮" in inbox.actionOptions("messenger:tommy", message.id)!!.addReactions)
        inbox.react("messenger:tommy", message.id, "😮", removeOnly = true)
        delay(1_000)
        assertEquals("nothing of this account's on the message", emptyList<String>(), mine())
        inbox.close()
    }

    /** Who reacted, for the sheet: the people the conversation lists, by name. */
    @Test
    fun aMessagesReactionsSayWhoMadeThem() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:crew" } }
        inbox.open("messenger:crew")
        val crew = inbox.until("the crew's reactions") { list -> list.single { it.id == "messenger:crew" }.let { it.loaded && it.messages.any { m -> m.reactions.size == 2 } } }
            .single { it.id == "messenger:crew" }
        val message = crew.messages.first { it.reactions.size == 2 }
        assertEquals(message.reactions.toSet(), message.reactedBy.map { it.emoji }.toSet())
        assertTrue("every reaction names someone: ${message.reactedBy}", message.reactedBy.all { it.person == null || it.person!!.name.isNotBlank() })
        inbox.close()
    }

    /**
     * A draft, a message arriving and a change to the shared rows each redraw what they change and hand the screens every other row, and every unchanged
     * message, as the same object as before (a new object for every row on each publish redraws the whole list).
     */
    @Test
    fun rowsThatDidNotChangeStayTheSame() = runBlocking {
        val inbox = LiveInbox(scope, joined(), "0.1-test")
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id.startsWith("merged:") } && list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        val opened = inbox.until("Tommy opened") { list -> list.single { it.id == "messenger:tommy" }.loaded }
        fun others(before: List<Chat>, after: List<Chat>, except: Set<String>) =
            before.filter { it.id !in except }.all { was -> after.single { it.id == was.id } === was }
        // A draft: only its row, its messages untouched.
        inbox.setDraft("messenger:tommy", "Typing a draft")
        val drafted = inbox.until("the draft") { list -> list.single { it.id == "messenger:tommy" }.draft == "Typing a draft" }
        assertTrue("the other rows are the same objects", others(opened, drafted, setOf("messenger:tommy")))
        assertTrue(drafted.single { it.id == "messenger:tommy" }.messages === opened.single { it.id == "messenger:tommy" }.messages)
        inbox.setDraft("messenger:tommy", "")
        val cleared = inbox.until("the draft cleared") { list -> list.single { it.id == "messenger:tommy" }.draft == null }
        // A message arriving in Dad's conversation: his row is new, every other row and every message Tommy's had are the same objects.
        say("Dad Are you there?")
        val arrived = inbox.until("Dad's message") { list -> (list.single { it.id == "google-direct:dad" }.messages.last().body as? Body.Text)?.text == "Are you there?" }
        assertTrue("the other rows are the same objects", others(cleared, arrived, setOf("google-direct:dad")))
        // A shared row (a pin) draws the whole list again; the rows it did not change are still the same objects, messages and all.
        inbox.setPinned("google-direct:dad", true)
        val pinned = inbox.until("Dad pinned") { list -> list.single { it.id == "google-direct:dad" }.pinned }
        assertTrue("the other rows are the same objects", others(arrived, pinned, setOf("google-direct:dad")))
        val dadBefore = arrived.single { it.id == "google-direct:dad" }.messages
        assertTrue("Dad's messages are the same objects", pinned.single { it.id == "google-direct:dad" }.messages.withIndex().all { (i, m) -> m === dadBefore[i] })
        inbox.setPinned("google-direct:dad", false)
        inbox.until("Dad unpinned") { list -> !list.single { it.id == "google-direct:dad" }.pinned }
        inbox.close()
    }

    /**
     * Closed conversations past the few opened most recently go from memory to the phone's copy, and open again from it, history and all. The diary says
     * the rows let go no longer draw from a conversation held, in kinds and counts only.
     */
    @Test
    fun closedConversationsGoToThePhonesCopy() = runBlocking {
        // Made-up conversations beside the sample's, so more are opened than are held.
        relaunch(0, "--scale", "40")
        val memory = Kept()
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, joined(), "0.1-test", memory, logs::add)
        inbox.start()
        val first = inbox.until("the inbox") { list -> list.count { !it.merged } >= ThreadCopy.HELD_CLOSED + 2 }
        val ids = first.filter { !it.merged && it.id != "messenger:tommy" }.map { it.id }.take(ThreadCopy.HELD_CLOSED + 1)
        // Tommy's history paged back first, then one more conversation opened than are held, each closed in turn.
        inbox.open("messenger:tommy")
        inbox.until("Tommy opened") { list -> list.single { it.id == "messenger:tommy" }.loaded }
        inbox.loadOlder("messenger:tommy")
        // Counted without the message kept to send later, which is no part of the history.
        fun Chat.history() = messages.count { it.scheduledFor == null }
        val older = inbox.until("Tommy's older page") { list -> list.single { it.id == "messenger:tommy" }.history() > 50 }.single { it.id == "messenger:tommy" }.history()
        inbox.close("messenger:tommy")
        for (id in ids) {
            inbox.open(id)
            inbox.until("$id opened") { list -> list.single { it.id == id }.loaded }
            inbox.close(id)
        }
        // Tommy first, then the first of the others once the last is closed.
        val after = inbox.until("Tommy and one more let go") { list ->
            !list.single { it.id == "messenger:tommy" }.loaded && list.count { it.loaded && !it.merged } == ThreadCopy.HELD_CLOSED
        }
        assertTrue("the first opened let go", !after.single { it.id == ids.first() }.loaded && after.single { it.id == ids.last() }.loaded)
        val letGo = said(logs, "the rows let go") { it.startsWith("live row source changed why=let_go ") && it.contains(" held>") }
        assertTrue(letGo, (ids + listOf("messenger", "google-direct", "gvoice", "instagram", "tommy")).none { letGo.contains(it) })
        withTimeout(10_000) { while ((memory.conversations["messenger:tommy"]?.messages?.size ?: 0) < older) delay(20) }
        // Opened again: drawn at once from the copy, the older page with it.
        inbox.open("messenger:tommy")
        val back = inbox.until("Tommy again") { list -> list.single { it.id == "messenger:tommy" }.let { it.loaded && it.history() >= older } }
        assertEquals(older, back.single { it.id == "messenger:tommy" }.history())
        inbox.close()
    }

    /**
     * The server keeps every conversation whole (protocol 24): a conversation opened takes its newest from it, follows its history changes with no read of its
     * own, is kept on the phone with the revision it reached, and opened again by the next run draws the copy and asks only for what changed meanwhile. A push's
     * catch-up does the same, so the copy stays whole rather than being cut to a newest page.
     */
    @Test
    fun aConversationFollowsTheServersWholeHistory() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val logs = Collections.synchronizedList(mutableListOf<String>())
        val inbox = LiveInbox(scope, saved, "0.1-test", memory, logs::add)
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        inbox.open("messenger:tommy")
        inbox.until("Tommy opened") { list -> list.single { it.id == "messenger:tommy" }.loaded }
        said(logs, "the first open took the newest") { it.contains("via=open") && it.contains("whole=true") && it.contains("reset=1") }
        val pc = saved.connect("0.1-test-pc")
        suspend fun send(words: String) = pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(
            com.natvlabs.messagelink.protocol.SendTextParams(java.util.UUID.randomUUID().toString(), "messenger:tommy", words)), com.natvlabs.messagelink.protocol.SendReceipt.serializer())
        try {
            send("Sent at the PC while Tommy was open")
            inbox.until("the send in Tommy") { list -> list.single { it.id == "messenger:tommy" }.messages.any { (it.body as? Body.Text)?.text == "Sent at the PC while Tommy was open" } }
            // Kept with the revision the history change took it to, and the send in it.
            withTimeout(10_000) {
                while (memory.conversations["messenger:tommy"]?.let { kept -> kept.revision != null && kept.messages.any { it.text == "Sent at the PC while Tommy was open" } } != true) delay(20)
            }
            inbox.close("messenger:tommy")
            inbox.setForeground(false).join()
            inbox.stop()
            inbox.close()
            val keptRevision = memory.conversations["messenger:tommy"]!!.revision
            send("Sent at the PC while the phone was closed")
            // The next run draws the copy at once and asks only for what changed since it.
            val logsAgain = Collections.synchronizedList(mutableListOf<String>())
            val again = LiveInbox(scope, saved, "0.1-test", memory, logsAgain::add)
            again.start()
            again.until("the inbox again") { list -> list.any { it.id == "messenger:tommy" } }
            again.open("messenger:tommy")
            again.until("the send while closed") { list ->
                list.single { it.id == "messenger:tommy" }.messages.any { (it.body as? Body.Text)?.text == "Sent at the PC while the phone was closed" }
            }
            said(logsAgain, "the second open synced only what changed") { it.contains("via=open") && it.contains("whole=true") && it.contains("reset=0") }
            again.close()
            // A catch-up reads the one feed from the kept list's revision: only what changed comes, and it goes into the cached copy from its revision.
            send("Sent at the PC before a push")
            delay(500)
            val phone = com.natvlabs.messagelink.push.openAway({ saved.connect("0.1-test") }, null)
            try {
                val changes = mutableListOf<com.natvlabs.messagelink.protocol.HistoryChange>()
                com.natvlabs.messagelink.push.PushRefresh.read(phone, memory.readHead(), memory.kept!!.listRevision,
                    take = { result, _, done -> changes += result.changes.filter { it.chatId == "messenger:tommy" }; memory.keepFed(result, done) })
                assertTrue("the change since the kept revision ($keptRevision): $changes", changes.isNotEmpty() && changes.none { it.reset })
                assertTrue(memory.conversations["messenger:tommy"]!!.messages.any { it.text == "Sent at the PC before a push" })
            } finally { phone.close() }
        } finally { pc.close() }
        Unit
    }

    /**
     * A conversation whose cached copy is behind opens with that copy, and while connected without the list's newest line, which the page brings at the
     * bottom with the messages before it (ThreadCopyTest). With no page coming (the server gone), the line is drawn after the copy once
     * the phone is no longer connected. Its rows are built for the very row published.
     */
    @Test
    fun aCopyBehindDrawsTheListsLineWhenNoPageIsComing() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val first = LiveInbox(scope, saved, "0.1-test", memory) {}
        first.start()
        first.until("the inbox") { list -> list.any { it.id == "messenger:tommy" } }
        first.open("messenger:tommy")
        first.until("Tommy opened") { list -> list.single { it.id == "messenger:tommy" }.loaded }
        withTimeout(10_000) { while (memory.conversations["messenger:tommy"]?.revision == null) delay(20) }
        first.close("messenger:tommy")
        first.setForeground(false).join()
        first.stop()
        first.close()
        val pc = saved.connect("0.1-test-pc")
        try {
            for (words in listOf("The first while the phone was closed", "The second while the phone was closed")) {
                pc.call(com.natvlabs.messagelink.protocol.Methods.MessagesSend, com.natvlabs.messagelink.protocol.paramsOf(
                    com.natvlabs.messagelink.protocol.SendTextParams(java.util.UUID.randomUUID().toString(), "messenger:tommy", words)),
                    com.natvlabs.messagelink.protocol.SendReceipt.serializer())
            }
        } finally { pc.close() }
        // A copy the feed's changes don't follow from (patchKept), as one whose changes were missed: opening it is what catches it up.
        memory.conversations.computeIfPresent("messenger:tommy") { _, copy -> copy.copy(revision = null) }
        fun Chat.texts() = messages.filter { it.scheduledFor == null }.mapNotNull { (it.body as? Body.Text)?.text }
        fun Chat.thread() = ThreadCopy.thread(this).messages.filter { it.scheduledFor == null }.mapNotNull { (it.body as? Body.Text)?.text }
        val again = LiveInbox(scope, saved, "0.1-test", memory) {}
        again.start()
        again.until("the list's newest line") { list -> list.firstOrNull { it.id == "messenger:tommy" }?.texts()?.lastOrNull() == "The second while the phone was closed" }
        // No page can come now: the cached copy draws, and the list's line after it.
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        again.open("messenger:tommy")
        val drawn = again.until("the copy and the line") { list ->
            list.single { it.id == "messenger:tommy" }.let { it.loaded && "The second while the phone was closed" in it.thread() }
        }.single { it.id == "messenger:tommy" }
        assertFalse(again.connected)
        assertTrue("the row keeps its line: ${drawn.texts().takeLast(2)}", drawn.texts().last() == "The second while the phone was closed")
        assertTrue("after the copy: ${drawn.thread().takeLast(2)}", drawn.thread().last() == "The second while the phone was closed")
        // Its rows are built here for the very row published, so the screen draws them without building them on the main thread.
        again.until("its rows, built for it") { list -> again.openRows?.let { it.row === list.single { c -> c.id == "messenger:tommy" } && it.rows.isNotEmpty() } == true }
        again.close()
    }
}
