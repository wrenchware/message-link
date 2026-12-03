package com.wrenchware.messages.live

import com.wrenchware.messages.model.DraftReply
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.RowJson
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.coroutines.async
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * A conversation's draft on the phone (Drafts), through its interface alone: the shared rows a map, the inbox a fake, and the time the test's own.
 * No sample server and no whole inbox. Run by android/Test-Protocol.ps1.
 */
class DraftsTest {
    private val me = "profile"
    private val sam = "google-direct:sam"
    private val samOnVoice = "google-voice:sam"
    private val dad = "google-direct:dad"
    private val merge = "merged:00000000000000000000000000000001"

    // A wall clock, as the phone's is: the first write of a conversation waits for nothing.
    private val EPOCH = 1_800_000_000_000L

    private fun key(chatId: String) = DraftRows.key(me, chatId, null)!!

    /** The shared rows as the phone holds them: every write lands at once, and each is recorded. */
    private class Rows : DraftWriter {
        val rows = HashMap<String, JsonElement>()
        val writes = ArrayList<Pair<String, JsonElement?>>()
        var pendingKeys = emptySet<String>()
        override fun row(key: String) = rows[key]
        override fun set(key: String, value: JsonElement?) {
            writes += key to value
            if (value == null) rows.remove(key) else rows[key] = value
        }
        override fun pending(key: String) = key in pendingKeys
        override fun refused(key: String) = false
        override suspend fun flush() {}
    }

    private inner class Inbox(private val rows: Rows) : DraftHost {
        var merges = mapOf<String, List<String>>()
        var route: String? = null
        val held = HashMap<String, List<ChatMessage>>()
        val redrawn = ArrayList<String>()
        override var profile: String? = me
        override val messengerScope: String? = null
        override fun view() = SharedView(rows.rows.toMap(), me)
        override fun membersOf(id: String) = merges[id] ?: listOf(id)
        override fun filingRoute(mergeId: String) = route
        override fun held(chatId: String) = held[chatId].orEmpty()
        override fun shownId(real: String) = real
        override fun realOf(shown: String) = shown
        override fun redraw(id: String) { redrawn += id }
        override fun redrawAll() {}
        override suspend fun ready() {}
        var keeps = true
        override suspend fun keepWrites() = keeps
    }

    private inner class World(scope: TestScope) {
        val rows = Rows()
        val inbox = Inbox(rows)
        val drafts = Drafts(rows, inbox, scope, clock = { EPOCH + scope.testScheduler.currentTime })
        fun shown(id: String) = drafts.shown(id, inbox.view())
        fun written(chatId: String) = inbox.view().draftRow(chatId)
    }

    /** Words show at once and are shared 400 ms after typing pauses, and a conversation is written at most once every 2 s. */
    @Test
    fun typingPausesBeforeTheDraftIsShared() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Hel")
        assertEquals("Hel", w.shown(sam).text)
        advanceTimeBy(300)
        w.drafts.set(sam, "Hello")
        advanceTimeBy(399)
        assertTrue("nothing while typing", w.rows.writes.isEmpty())
        advanceTimeBy(2)
        assertEquals(listOf(key(sam) to DraftRows.value("Hello")), w.rows.writes)

        // Typed again at once: past the pause, it waits out the 2 s since the last write.
        w.drafts.set(sam, "Hello there")
        advanceTimeBy(1_900)
        assertEquals(1, w.rows.writes.size)
        advanceTimeBy(200)
        assertEquals("Hello there", w.written(sam)?.text)
        assertEquals(2, w.rows.writes.size)
    }

    /** Left before the pause is over, the conversation's draft is shared at once. */
    @Test
    fun leavingSharesTheDraftNow() = runTest {
        val w = World(this)
        w.drafts.set(sam, "On my way")
        w.drafts.left(sam)
        assertEquals("On my way", w.written(sam)?.text)
        advanceTimeBy(5_000)
        assertEquals("the timed write was called off", 1, w.rows.writes.size)
    }

    /** A merge's draft follows its route: filed under the member it sends with, and that member's row goes when the route moves to another. */
    @Test
    fun aMergesDraftMovesToAnotherMember() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "See you")
        advanceTimeBy(500)
        assertEquals("See you", w.written(sam)?.text)

        w.inbox.route = samOnVoice
        w.drafts.set(merge, "See you soon")
        advanceTimeBy(3_000)
        assertEquals("See you soon", w.written(samOnVoice)?.text)
        assertNull("the row it moved from goes", w.written(sam))
        assertEquals("See you soon", w.shown(merge).text)
    }

    /**
     * While a merge's route waits on its look-back with none picked, its composer sends with no member, as the PC's has none then: words typed there are
     * filed under no member, not the previews' guess, until the composer has a route, then under that one.
     */
    @Test
    fun aMergesDraftWaitsForItsComposersRoute() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "See you", route = ComposerRoute.Waiting)
        advanceTimeBy(3_000)
        assertTrue("nothing filed under the guess", w.rows.writes.isEmpty())
        assertEquals("the words still show", "See you", w.shown(merge).text)

        w.drafts.route(merge, ComposerRoute.Waiting)
        assertTrue("still none: nothing yet", w.rows.writes.isEmpty())
        w.drafts.route(merge, ComposerRoute.Via(samOnVoice))
        runCurrent()
        assertEquals("See you", w.written(samOnVoice)?.text)
        assertNull(w.written(sam))
        assertEquals(1, w.rows.writes.size)

        // With a route, typing files under it.
        w.drafts.set(merge, "See you soon", route = ComposerRoute.Via(samOnVoice))
        advanceTimeBy(3_000)
        assertEquals("See you soon", w.written(samOnVoice)?.text)
    }

    /** The composer's route is where its draft goes, as on the PC: one it holds (a Send later taken back, one picked) though the list's route is another. */
    @Test
    fun aMergesDraftFilesUnderTheComposersRoute() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "Taken back", route = ComposerRoute.Via(samOnVoice))
        advanceTimeBy(500)
        assertEquals("Taken back", w.written(samOnVoice)?.text)
        assertNull(w.written(sam))
        // Picked while a write is still to come: it goes under the new one.
        w.drafts.set(merge, "Taken back, changed", route = ComposerRoute.Via(samOnVoice))
        w.drafts.route(merge, ComposerRoute.Via(sam))
        advanceTimeBy(3_000)
        assertEquals("Taken back, changed", w.written(sam)?.text)
        assertNull("the row it moved from goes", w.written(samOnVoice))
    }

    /** Taking the words out is no filing: while the route waits the draft still goes from every device once typing pauses, not when a route comes. */
    @Test
    fun erasingAMergesDraftWhileItsRouteWaitsTakesItAway() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.rows.rows[key(samOnVoice)] = DraftRows.value("Saved earlier")!!
        w.drafts.set(merge, "", route = ComposerRoute.Waiting)
        advanceTimeBy(500)
        assertNull(w.written(samOnVoice))
        assertNull(w.shown(merge).text)
    }

    /**
     * Left (or unmerged) while the route still waits, the words are not kept in memory alone: they are filed where a merge's draft with no composer goes
     * (its route as the list knows it), as words given back are.
     */
    @Test
    fun leavingAMergeWhoseRouteWaitsFilesItsDraft() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "On my way", route = ComposerRoute.Waiting)
        advanceTimeBy(3_000)
        assertTrue(w.rows.writes.isEmpty())
        w.drafts.left(merge)
        assertEquals("On my way", w.written(sam)?.text)
    }

    /**
     * Kept while its composer stays open (a Send later taken back mid-edit), a merge's draft still goes by the composer's route: words given back after
     * file under it, not the list's. Only the composer leaving ends its word on the route.
     */
    @Test
    fun keepingAMergesDraftWithItsComposerOpenKeepsTheComposersRoute() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.rows.rows[SharedKeys.keyOf(me, SharedKeys.Merges, SharedKeys.MergesRow)] = RowJson.encodeToJsonElement(
            ListSerializer(MergeRow.serializer()), listOf(MergeRow(merge, "Sam", listOf(ChatSummary(sam), ChatSummary(samOnVoice)))),
        )
        w.drafts.set(merge, "Taken back", route = ComposerRoute.Via(samOnVoice))
        w.drafts.keep(merge)
        assertEquals("Taken back", w.written(samOnVoice)?.text)
        assertEquals(DraftBack.Kept, w.drafts.giveBack(merge, samOnVoice, "Not sent"))
        assertEquals("Taken back\nNot sent", w.written(samOnVoice)?.text)
        assertNull(w.written(sam))

        // Left, a draft with no composer goes by the merge's route as the list knows it.
        w.drafts.left(merge)
        w.drafts.giveBack(merge, samOnVoice, "Later")
        assertEquals("Taken back\nNot sent\nLater", w.written(sam)?.text)
    }

    /** The app going behind may be the last it runs: words held for a merge's route, and a draft still to be shared, are filed then too. */
    @Test
    fun goingBehindFilesWhatWaits() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "Running late", route = ComposerRoute.Waiting)
        advanceTimeBy(3_000)
        w.drafts.set(dad, "Typed just now")
        w.drafts.keepAll()
        assertEquals("Running late", w.written(sam)?.text)
        assertEquals("Typed just now", w.written(dad)?.text)
        advanceTimeBy(5_000)
        assertEquals("nothing written twice", 2, w.rows.writes.size)
    }

    /** A reply chosen while the route waits is a route: the composer sends through the conversation its message came in on, so the draft files there. */
    @Test
    fun aReplyFilesAMergesDraftWhileItsRouteWaits() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "Yes", DraftReply("m1", "Coming?", samOnVoice), ComposerRoute.Waiting)
        advanceTimeBy(500)
        assertEquals("Yes", w.written(samOnVoice)?.text)
    }

    /** Once the shared row holds the words, it is the draft again: another device's words show, but not in the conversation on screen. */
    @Test
    fun anotherDevicesDraftTakesOverOnceTheRowHasTheWords() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Typed here")
        // Not yet written: what is typed here stays.
        w.drafts.letGo(visible = null)
        assertEquals("Typed here", w.shown(sam).text)
        advanceTimeBy(500)

        w.rows.rows[key(sam)] = DraftRows.value("Typed on the PC")!!
        w.drafts.letGo(visible = sam)
        assertEquals("the open conversation's box is the device being typed on", "Typed here", w.shown(sam).text)
        w.rows.pendingKeys = setOf(key(sam))
        w.drafts.letGo(visible = null)
        assertEquals("a write still on its way", "Typed here", w.shown(sam).text)
        w.rows.pendingKeys = emptySet()
        w.drafts.letGo(visible = null)
        assertEquals("Typed on the PC", w.shown(sam).text)
        assertTrue(sam in w.inbox.redrawn)
    }

    /** Words that did not go come back after what the draft holds, with the message they answered, and an open composer is told. */
    @Test
    fun aRepliesWordsAreGivenBack() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Also")
        val back = async { w.drafts.wordsBack.first() }
        runCurrent()
        // The message is held: the reply is worded as the PC words it, and names the conversation it is in.
        val message = ChatMessage(id = "m1", chatId = sam, text = "Dinner at the usual place?", type = "text")
        w.inbox.held[sam] = listOf(message)
        val reply = DraftReply("m1", DraftRows.replyPreview(message), sam)
        assertEquals(DraftBack.Kept, w.drafts.giveBack(sam, sam, "Yes, at seven", DraftReply("m1", "Dinner?"), via = sam))
        assertEquals(WordsBack(sam, "Also\nYes, at seven", reply, sam), back.await())
        assertEquals(ShownDraft("Also\nYes, at seven", reply), w.shown(sam))
        assertEquals(DraftRows.value("Also\nYes, at seven", "m1", reply.preview), w.rows.rows[key(sam)])

        // The same words again (a send the app ended before clearing them for) are not added twice.
        w.drafts.giveBack(sam, sam, "Also\nYes, at seven")
        assertEquals("Also\nYes, at seven", w.shown(sam).text)
    }

    /** A reply whose message is not held and whose words weren't kept saves none: the stand-in is only shown, so the PC's draft keeps its own. */
    @Test
    fun aReplyWithNoKeptWordsSavesNone() = runTest {
        val w = World(this)
        assertEquals(DraftBack.Kept, w.drafts.giveBack(sam, sam, "Yes", DraftReply("gone", null), via = sam))
        assertEquals(DraftRows.value("Yes", "gone", null), w.rows.rows[key(sam)])
    }

    /**
     * Words come back only to a draft that can be filed, and are kept only once the phone has kept it: one whose profile isn't known yet takes nothing,
     * and one the phone can't keep holds them in memory alone, which its caller is told so it keeps them too.
     */
    @Test
    fun wordsBackSayWhetherTheyAreKept() = runTest {
        val w = World(this)
        w.inbox.profile = null
        assertEquals(DraftBack.NotFiled, w.drafts.giveBack(sam, sam, "Home by six"))
        assertNull(w.shown(sam).text)
        assertTrue(w.rows.writes.isEmpty())
        w.inbox.profile = me
        w.inbox.keeps = false
        assertEquals(DraftBack.NotKept, w.drafts.giveBack(sam, sam, "Home by six"))
        assertEquals("Home by six", w.shown(sam).text)
        w.inbox.keeps = true
        assertEquals(DraftBack.Kept, w.drafts.giveBack(sam, sam, "Home by six"))
        assertEquals("the same words not added twice", "Home by six", w.shown(sam).text)
    }

    /** Words sent from a merge their conversation has since left go back to that conversation's own draft, not to the merge's. */
    @Test
    fun wordsBackGoToTheirConversationOnceItLeftItsMerge() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(samOnVoice))
        assertEquals(DraftBack.Kept, w.drafts.giveBack(merge, sam, "From a merge"))
        assertEquals("From a merge", w.shown(sam).text)
        assertNull(w.shown(merge).text)
    }

    /** A send clears its draft only as it stood when Send was pressed: words typed since stay. */
    @Test
    fun aSentDraftClearsOnlyTheEditItTook() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Sent words")
        advanceTimeBy(500)
        val pressed = w.drafts.edit(sam)
        w.drafts.set(sam, "Typed since")
        w.drafts.clearSent(sam, pressed)
        assertEquals("Typed since", w.shown(sam).text)

        val again = w.drafts.edit(sam)
        w.drafts.clearSent(sam, again)
        assertNull(w.shown(sam).text)
        assertNull("gone on every device", w.written(sam))
        advanceTimeBy(5_000)
        assertNull("the timed write was called off", w.written(sam))
    }
}
