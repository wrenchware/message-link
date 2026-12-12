package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.live.ComposerRoute
import com.natvlabs.messagelink.live.WordsBack
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.MessageEdit
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.RouteWait
import com.natvlabs.messagelink.model.Service
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDateTime

/** The composer's transitions (ComposerSession) with a fake inbox and box, with no screen. Run by android/Test-Protocol.ps1. */
class ComposerSessionTest {
    private val clock = LocalDateTime.of(2026, 11, 26, 12, 0)
    private val messenger = Member(Service.Messenger, chatId = "messenger:sam")
    private val google = Member(Service.GoogleMessages, chatId = "google-direct:sam")
    private val merged = Chat("merged:sam", "Synthetic Sam", emptyList(), listOf(messenger, google), messages = listOf(message("m1", "google-direct:sam")), draft = "draft words")

    private fun message(id: String, chatId: String) =
        Message(id, false, null, Service.GoogleMessages, null, Body.Text("Words $id"), clock.minusMinutes(5).atZone(java.time.ZoneId.systemDefault()).toInstant(), chatId = chatId)

    private class Box(override var text: String) : ComposerBox {
        override fun put(text: String) { this.text = text }
        override var editMark: String? = null
    }

    private class Port(var chat: Chat) : ComposerPort {
        val drafts = ArrayList<Pair<String, DraftReply?>>()
        val typing = ArrayList<String>()
        val cleared = ArrayList<String>()
        val kept = ArrayList<String>()
        val scheduled = ArrayList<Pair<String, LocalDateTime>>()
        val scheduledFiles = ArrayList<List<OutgoingFile>>()
        override var schedulesFiles = false
        val sent = ArrayList<Pair<String, Member>>()
        val asked = ArrayList<Member>()
        val saved = ArrayList<String>()
        val refusing = HashMap<Service, String>()
        val refusesClips = HashSet<Service>()
        /** The largest file each service takes; none for no limit. */
        val largest = HashMap<Service, Long>()
        override fun chat(id: String) = chat
        val draftRoutes = ArrayList<ComposerRoute?>()
        val routeChanges = ArrayList<ComposerRoute>()
        val left = ArrayList<String>()
        override fun setDraft(id: String, text: String, reply: DraftReply?, route: ComposerRoute?) { drafts += text to reply; draftRoutes += route }
        override fun composerRoute(id: String, route: ComposerRoute) { routeChanges += route }
        override fun keepDraft(id: String) { kept += id }
        override fun composerLeft(id: String) { left += id }
        override fun composing(chatId: String, via: Member, text: String) { typing += text }
        override fun composerCleared(chatId: String) { cleared += chatId }
        override fun send(chatId: String, text: String, via: Member, replyTo: String?): String { sent += text to via; return "local:1" }
        override fun sendFiles(chatId: String, files: List<OutgoingFile>, caption: String, via: Member): List<String> { sent += caption to via; return listOf("local:2") }
        override fun schedule(chatId: String, text: String, due: LocalDateTime, via: Member, replyTo: String?, files: List<OutgoingFile>) {
            scheduled += text to due; scheduledFiles += files
        }
        override fun saveEdit(chatId: String, edit: MessageEdit, words: String) { saved += words }
        override suspend fun fileRefusal(chatId: String, via: Member, file: OutgoingFile): String? {
            asked += via
            return refusing[via.service] ?: "Photos only.".takeIf { file.isVideo && via.service in refusesClips }
        }
        override suspend fun fileRefusal(chatId: String, via: Member, file: com.natvlabs.messagelink.protocol.AttachmentMeta): String? {
            asked += via
            return refusing[via.service] ?: "Photos only.".takeIf { file.mimeType.startsWith("video/") && via.service in refusesClips }
                ?: "Too large.".takeIf { file.length > (largest[via.service] ?: Long.MAX_VALUE) }
        }
        override fun prepareFiles(chatId: String, via: Member, files: List<OutgoingFile>) {}
    }

    private class World(chat: Chat, words: String, now: LocalDateTime) {
        val port = Port(chat)
        val box = Box(words)
        // What waits for the frame to be done, run by [frameDone].
        val afterFrame = ArrayList<() -> Unit>()
        fun frameDone() { val due = afterFrame.toList(); afterFrame.clear(); due.forEach { it() } }
        val session = ComposerSession(chat.id, port, { now }, afterFrame = { afterFrame += it }).also { it.visit(chat, box); it.opened(); it.drawn(chat) }
    }

    private fun world(chat: Chat = merged, words: String = chat.draft.orEmpty()) = World(chat, words, clock)
    private val photo = OutgoingFile("photo.jpg", "image/jpeg", ByteArray(4))

    /** What the box held, words and reply, is set aside for an edit and comes back however it ends, and neither change is a draft or typing. */
    @Test
    fun anEditSetsTheBoxAsideAndGivesItBack() {
        val w = world()
        w.session.answer(merged.messages.single())
        val reply = w.session.reply.value
        w.session.beginEdit(message("mine", "messenger:sam"), "old words")
        assertEquals("old words", w.box.text)
        assertEquals("mine", w.box.editMark)
        assertNull(w.session.reply.value)
        w.session.changed("old words", null)
        w.session.endEdit()
        assertEquals("draft words", w.box.text)
        assertEquals(reply, w.session.reply.value)
        w.session.changed("draft words", reply)
        assertEquals("nothing of the edit is the draft", emptyList<Pair<String, DraftReply?>>(), w.port.drafts)
        assertEquals(emptyList<String>(), w.port.typing)
    }

    /** Words given back mid-edit (a refused Send later or message) are what the edit sets aside: in the box, Save would have made them the message. */
    @Test
    fun wordsBackMidEditGoToWhatItSetAside() {
        val w = world()
        w.session.beginEdit(message("mine", "messenger:sam"), "old words")
        w.session.wordsBack(WordsBack(merged.id, "refused words"))
        assertEquals("old words", w.box.text)
        w.session.endEdit()
        assertEquals("refused words", w.box.text)
        // Outside an edit, a refused reply comes back as a reply through its conversation.
        w.session.wordsBack(WordsBack(merged.id, "again", DraftReply("m1", "Words m1", "google-direct:sam")))
        assertEquals("again", w.box.text)
        assertEquals(google, w.session.via)
        // Another conversation's words are not this one's.
        w.session.wordsBack(WordsBack("messenger:other", "not here"))
        assertEquals("again", w.box.text)
    }

    /** A share arriving mid-edit joins what the edit set aside, its files join the chips, and the edit's words stay as they are. */
    @Test
    fun aShareMidEditJoinsWhatItSetAside() {
        val w = world()
        w.session.beginEdit(message("mine", "messenger:sam"), "old words")
        assertNull(w.session.share("shared words", listOf(photo), null))
        assertEquals("old words", w.box.text)
        assertEquals("draft words\nshared words", w.session.edit.value!!.setAside)
        assertEquals(listOf(photo), w.session.attached.value)
    }

    /** Send later takes words only: a file drops the time at once, a reply refuses files, and a time passed is refused. */
    @Test
    fun sendLaterAndFilesCannotStandTogether() {
        val w = world()
        w.session.schedule.value = clock.plusHours(1)
        w.session.attached.value = listOf(photo)
        assertEquals(ComposerSession.SEND_LATER_WORDS_ONLY, w.session.filesChanged())
        assertNull(w.session.schedule.value)
        w.session.answer(merged.messages.single())
        assertEquals(ComposerSession.NO_REPLY_FILES, w.session.noFiles())
        assertEquals(ComposerSession.NO_REPLY_SEND, (w.session.decide() as ComposerSession.Send.Refused).words)
        w.session.cancelReply()
        w.session.attached.value = emptyList()
        w.session.schedule.value = clock.minusMinutes(1)
        assertEquals(ComposerSession.PAST_TIME, (w.session.decide() as ComposerSession.Send.Refused).words)
        val due = clock.plusHours(2)
        w.session.schedule.value = due
        val later = w.session.decide() as ComposerSession.Send.Later
        w.session.sendLater(later.due)
        assertEquals(listOf("draft words" to due), w.port.scheduled)
        assertEquals("", w.box.text)
        assertNull(w.session.schedule.value)
    }

    /**
     * A server of protocol 37 keeps files for later: a file keeps the time, Send later takes the files with the words and empties the composer, and files
     * that come back (refused, or an Edit) join those attached.
     */
    @Test
    fun sendLaterTakesFilesWhereTheServerKeepsThem() {
        val w = world()
        w.port.schedulesFiles = true
        val due = clock.plusHours(1)
        w.session.schedule.value = due
        w.session.attached.value = listOf(photo)
        assertNull(w.session.filesChanged())
        assertEquals(due, w.session.schedule.value)
        val later = w.session.decide() as ComposerSession.Send.Later
        w.session.sendLater(later.due)
        assertEquals(listOf("draft words" to due), w.port.scheduled)
        assertEquals(listOf(listOf(photo)), w.port.scheduledFiles)
        assertEquals(emptyList<OutgoingFile>(), w.session.attached.value)
        assertNull(w.session.schedule.value)
        val other = OutgoingFile("other.jpg", "image/jpeg", ByteArray(2))
        w.session.attachKept(listOf(photo))
        assertNull(w.session.takeBack("later words", null, null, due, listOf(other, photo)))
        assertEquals("the files back join those attached, each once", listOf(photo, other), w.session.attached.value)
        assertEquals(due, w.session.schedule.value)
    }

    /** A time chosen with files on a server that came back older (36): Send says why and keeps everything, never sending now. */
    @Test
    fun aTimeWithFilesOnAnOlderServerIsNeverSentNow() {
        val w = world()
        w.port.schedulesFiles = true
        val due = clock.plusHours(1)
        w.session.schedule.value = due
        w.session.attached.value = listOf(photo)
        w.port.schedulesFiles = false
        assertEquals(ComposerSession.FILES_LATER_UNSUPPORTED, (w.session.decide() as ComposerSession.Send.Refused).words)
        assertEquals(listOf(photo), w.session.attached.value)
        assertEquals(due, w.session.schedule.value)
    }

    /** Changing the route with files attached asks the new route about them, never the old one again, and a file it takes no further leaves with its words. */
    @Test
    fun aRouteChangeWithFilesAsksTheNewRoute() = runBlocking {
        val w = world()
        w.session.via = messenger
        w.session.attached.value = listOf(photo)
        assertNull(w.session.checkFiles())
        w.port.refusing[Service.GoogleMessages] = "Google Messages takes no such file."
        w.session.via = google
        assertEquals("Google Messages takes no such file.", w.session.checkFiles())
        assertEquals(emptyList<OutgoingFile>(), w.session.attached.value)
        assertEquals(listOf(messenger, google), w.port.asked)
        // Back on the first route, the same file asks nothing again.
        w.session.attached.value = listOf(photo)
        w.session.via = messenger
        assertNull(w.session.checkFiles())
        assertEquals(listOf(messenger, google), w.port.asked)
    }

    /** A Send later taken back while a message is edited joins what the edit set aside, is kept as the draft at once, and brings its time. */
    @Test
    fun aSendLaterTakenBackWhileEditingJoinsWhatItSetAside() {
        val w = world()
        w.session.beginEdit(message("mine", "messenger:sam"), "old words")
        val due = clock.plusHours(1)
        assertNull(w.session.takeBack("later words", DraftReply("m1", "Words m1", "google-direct:sam"), "google-direct:sam", due))
        assertEquals(due, w.session.schedule.value)
        assertEquals("old words", w.box.text)
        val edit = w.session.edit.value!!
        assertEquals("draft words\nlater words", edit.setAside)
        assertEquals(listOf("draft words\nlater words" to edit.setAsideReply), w.port.drafts)
        assertEquals(listOf(merged.id), w.port.kept)
        w.session.endEdit()
        assertEquals("draft words\nlater words", w.box.text)
        assertEquals(google, w.session.via)
    }

    /** Words the app put in are the draft but never typing; what the person types is both. Emptied by the app, no typing note waits. */
    @Test
    fun onlyTypedWordsAreTyping() {
        val w = world(words = "")
        w.session.putText("given back")
        w.session.changed("given back", null)
        w.box.text = "given back!"
        w.session.changed("given back!", null)
        assertEquals(listOf("given back", "given back!"), w.port.drafts.map { it.first })
        assertEquals(listOf("given back!"), w.port.typing)
        w.session.sendNow()
        assertEquals(listOf("given back!" to w.session.via), w.port.sent.map { it.first to it.second })
        assertTrue(merged.id in w.port.cleared)
    }

    /** A reply in a merge goes through the conversation its message came in on; one whose conversation takes no message now says why. */
    @Test
    fun aReplyGoesThroughItsConversation() {
        val w = world()
        w.session.via = messenger
        assertNull(w.session.answer(merged.messages.single()))
        assertEquals(google, w.session.via)
        val blocked = merged.copy(members = listOf(messenger, google.copy(blocked = "Can't send here now.")))
        w.session.drawn(blocked)
        w.session.cancelReply()
        assertEquals("Can't send here now.", w.session.answer(blocked.messages.single()))
        assertNull(w.session.reply.value)
    }

    /** Back after Android ended the app mid-edit: the box still holds the edit's words and nothing knows it, so the draft takes their place. */
    @Test
    fun anEditLeftInTheBoxAfterTheAppEndedGoes() {
        val w = world(words = "old words")
        w.box.editMark = "mine"
        w.session.settleEdit(merged)
        assertEquals("draft words", w.box.text)
        assertNull(w.box.editMark)
        // And an edit the store still holds for a box that is the draft again (left and come back) goes.
        w.session.beginEdit(message("mine", "messenger:sam"), "old words")
        w.box.editMark = null
        w.session.settleEdit(merged)
        assertNull(w.session.edit.value)
    }

    /**
     * The camera offers Video only where the route takes a clip, and stops one at the most the route takes, by the server's word: a clip
     * checkFiles took off would have no other copy.
     */
    @Test
    fun videoIsOfferedOnlyWhereTheRouteTakesAClipAndStopsAtItsMost() = runBlocking {
        val w = world()
        w.port.refusesClips += Service.GoogleMessages
        w.session.via = google
        assertNull("a route that refuses a clip", w.session.clipLimit())
        w.session.via = messenger
        assertEquals("no limit of its own: the camera's most", MAX_CLIP_BYTES, w.session.clipLimit())
        w.port.largest[Service.Messenger] = 25L shl 20
        val limit = w.session.clipLimit()!!
        assertTrue("within what it takes: $limit", limit <= 25L shl 20 && limit > 12L shl 20)
        w.port.largest[Service.Messenger] = 1L shl 20
        assertNull("too little to be worth a clip", w.session.clipLimit())
        w.port.refusing[Service.Messenger] = "Message Link Server couldn't say whether this file can be sent."
        assertNull("no answer is no", w.session.clipLimit())
    }

    /**
     * A camera capture has no other copy: a route that refuses it says why and leaves it by the field until it is sent or taken off, as a Send
     * later's files given back are. A picked file still leaves, as it can be picked again.
     */
    @Test
    fun aCaptureTheRouteRefusesStaysByTheField() = runBlocking {
        val w = world()
        val clip = OutgoingFile("VID_1.mp4", "video/mp4", ByteArray(4))
        w.session.via = messenger
        w.session.attachKept(listOf(clip))
        w.session.attached.value = w.session.attached.value + photo
        w.port.refusing[Service.GoogleMessages] = "Photos only."
        w.session.via = google
        assertEquals("its reason is said", "Photos only.", w.session.checkFiles())
        assertEquals("the capture stays; the picked photo leaves", listOf(clip), w.session.attached.value)
        // Taken off and attached again by hand, it is an ordinary file.
        w.session.attached.value = emptyList()
        w.session.checkFiles()
        w.session.attached.value = listOf(clip)
        w.session.checkFiles()
        assertEquals(emptyList<OutgoingFile>(), w.session.attached.value)
    }

    /**
     * A merge whose route waits on its look-back (as the PC waits): no route, words or not, and Send refused with the PC's words, nothing sent; the
     * sentence in the field when the look-back could not tell; a route picked meanwhile stays and sends.
     */
    @Test
    fun aMergeWaitingOnItsLookBackSendsByNoRouteUntilOneIsPicked() {
        val looking = merged.copy(routeWait = RouteWait.Looking)
        val w = world(looking)
        assertNull(w.session.via)
        w.session.follow(w.session.automatic(looking), writing = true)
        assertNull(w.session.via)
        assertEquals(ComposerSession.CHOOSE_ROUTE, (w.session.decide() as ComposerSession.Send.Refused).words)
        assertEquals(emptySet<String>(), w.session.sendNow())
        assertTrue(w.port.sent.isEmpty())
        assertEquals("Message", placeholderOf(w.session.via, looking.routeWait))
        val unchecked = merged.copy(routeWait = RouteWait.Unchecked)
        w.session.drawn(unchecked)
        assertEquals("Choose a service in Send using", placeholderOf(w.session.via, unchecked.routeWait))
        w.session.via = google
        w.session.follow(w.session.automatic(unchecked), writing = false)
        assertEquals(google, w.session.via)
        assertTrue(w.session.decide() is ComposerSession.Send.Now)
        w.session.sendNow()
        assertEquals(listOf(google), w.port.sent.map { it.second })
    }

    /**
     * The drafts hear what the composer sends with: none while a merge's route waits with none picked, so words typed then wait for one, and each
     * route it takes after, so they are filed under it, as the PC files a draft under its composer's route.
     */
    @Test
    fun theDraftHearsTheComposersRoute() {
        val looking = merged.copy(routeWait = RouteWait.Looking)
        val w = world(looking)
        w.session.changed("typed while it waits", null)
        assertEquals(ComposerRoute.Waiting, w.port.draftRoutes.last())
        w.session.via = google
        assertEquals(ComposerRoute.Via(google.chatId!!), w.port.routeChanges.last())
        w.session.changed("typed after a pick", null)
        assertEquals(ComposerRoute.Via(google.chatId!!), w.port.draftRoutes.last())
        val routes = w.port.routeChanges.size
        w.session.via = google
        assertEquals("the same route again is no news", routes, w.port.routeChanges.size)
    }

    /**
     * The composer's word on its route stands while it is open. Its draft kept mid-edit is no leaving; a screen replacing another in the same
     * frame (a turn of the phone) is no leaving either; a screen opened after the last one left says the route again, though it is no change; and with two
     * screens at once (one pane to two), only the last one going ends it. Closed, it says no route.
     */
    @Test
    fun theComposersRouteStandsWhileItIsOpen() {
        val w = world()
        val route = ComposerRoute.Via(messenger.chatId!!)
        assertEquals("said as it opened", listOf<ComposerRoute>(route), w.port.routeChanges)
        w.session.beginEdit(message("mine", "messenger:sam"), "old words")
        w.session.takeBack("later words", null, null, null)
        assertEquals(listOf(merged.id), w.port.kept)
        assertTrue("kept mid-edit, it is still open", w.port.left.isEmpty())
        w.session.endEdit()

        w.session.visit(merged, w.box)
        w.session.left()
        w.session.opened()
        w.frameDone()
        assertTrue("replaced in the same frame, it never left", w.port.left.isEmpty())

        w.session.left()
        assertTrue("left once the frame is done", w.port.left.isEmpty())
        w.frameDone()
        assertEquals(listOf(merged.id), w.port.left)
        val said = w.port.routeChanges.size
        w.session.visit(merged, w.box)
        w.session.opened()
        assertEquals(said + 1, w.port.routeChanges.size)
        assertEquals(route, w.port.routeChanges.last())

        w.session.visit(merged, w.box)
        w.session.opened()
        w.session.left()
        w.frameDone()
        assertEquals("another screen still shows it", 1, w.port.left.size)
        w.session.left()
        w.frameDone()
        assertEquals(2, w.port.left.size)
        w.session.via = google
        w.session.changed("typed after it left", null)
        assertEquals("closed, it says no route", said + 1, w.port.routeChanges.size)
        assertNull(w.port.draftRoutes.last())
    }

    /** A guess the first frame held (before the wait was drawn) goes when the wait begins, a draft written or not; the route the look-back finds comes. */
    @Test
    fun aGuessFromTheFirstFrameGoesWhileTheLookBackRuns() {
        val w = world()
        assertEquals(messenger, w.session.via)
        val looking = merged.copy(routeWait = RouteWait.Looking)
        w.session.drawn(looking)
        w.session.follow(w.session.automatic(looking), writing = true)
        assertNull(w.session.via)
        // A reply goes through its own conversation, but only while it is held: cancelled, there is no route again, words written or not.
        w.session.answer(merged.messages.single())
        assertEquals(google, w.session.via)
        w.session.cancelReply()
        w.session.follow(w.session.automatic(looking), writing = true)
        assertNull(w.session.via)
        val found = merged.copy(route = com.natvlabs.messagelink.live.MergedRoute(google.chatId!!, com.natvlabs.messagelink.live.MergedRouteBasis.Answered))
        w.session.drawn(found)
        w.session.follow(w.session.automatic(found), writing = true)
        assertEquals(google, w.session.via)
    }
}
