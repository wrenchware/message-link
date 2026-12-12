package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** The merged route on fixed rows, as the PC's MergedRouteChecks pin it: one rule for the phone and the window. Run by android/Test-Protocol.ps1. */
class MergedRouteTest {
    private val at = Instant.parse("2026-11-30T12:00:00Z")
    private fun minute(n: Int) = at.plusSeconds(60L * n)
    private fun chat(id: String, network: String, minute: Int) = ChatSummary(id = id, accountId = "account", title = "Pat", network = network, lastActivity = minute(minute))
    private val google = chat("google:pat", "Google Messages", 1)
    private val messenger = chat("messenger:pat", "Messenger", 2)
    private val voice = chat("gvoice:pat", "Google Voice", 3)
    private val instagram = chat("instagram:pat", "Instagram", 0)
    private val routes = listOf(google, messenger, voice)

    private fun said(route: ChatSummary, id: String, minute: Int) =
        ChatMessage(id, route.id, "person", "Pat", minute(minute), "%06d".format(minute) + id, "hi", "text")
    private fun sent(route: ChatSummary, id: String, minute: Int) = said(route, id, minute).copy(senderId = "self", isOutgoing = true)

    private val plain = MergeRow(id = "merged:pat", title = "Pat", members = routes)
    private val pinned = plain.copy(pinnedRoute = PinnedRoute(voice.id, at))
    private val chosen = plain.copy(sendingRoute = RouteChoice(messenger.id, minute(10)))
    private val voiceWaits: (ChatSummary) -> Boolean = { it.id == voice.id }

    private fun of(merge: MergeRow? = plain, routes: List<ChatSummary> = this.routes, signIn: (ChatSummary) -> Boolean = { false },
        loaded: List<ChatMessage> = emptyList(), sending: List<MergedSending> = emptyList()) = MergedRoute.of(merge, routes, signIn, loaded, sending)

    @Test fun aPinHoldsIsPassedOverWhileItsServiceWaitsAndStaysWithNowhereElse() {
        assertEquals(MergedRoute("gvoice:pat", MergedRouteBasis.Pinned, heard = said(google, "in", 30)), of(pinned, loaded = listOf(said(google, "in", 30))))
        of(pinned, signIn = voiceWaits, loaded = listOf(said(google, "in", 30)))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId); assertEquals("gvoice:pat", it.waitingPin)
        }
        of(pinned, routes = listOf(voice), signIn = voiceWaits)!!.let { assertEquals(MergedRouteBasis.PinnedOnly, it.basis); assertEquals("gvoice:pat", it.chatId) }
        of(pinned.copy(pinnedRoute = PinnedRoute("gone", at)), loaded = listOf(said(google, "in", 30)))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertNull(it.waitingPin)
        }
    }

    @Test fun sendUsingHoldsUntilANewerIncomingTextLoadedOrPreviewed() {
        of(chosen, loaded = listOf(said(google, "old", 5)))!!.let {
            assertEquals(MergedRouteBasis.Chosen, it.basis); assertEquals("messenger:pat", it.chatId); assertEquals("messenger:pat", it.choice?.chatId)
        }
        of(chosen, loaded = listOf(said(google, "new", 11)))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId); assertNull(it.choice)
        }
        of(chosen, routes = listOf(google.copy(preview = said(google, "p", 12)), messenger, voice))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId)
        }
        // The newer incoming text that ended the choice is where the person last wrote, a preview too, over an older one read elsewhere.
        of(chosen, routes = listOf(google.copy(preview = said(google, "p", 12)), messenger, voice), loaded = listOf(said(voice, "older", 5)))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId)
        }
        // An edit, a call, the user's own message, or one on no route doesn't end it.
        assertEquals(MergedRouteBasis.Chosen, of(chosen, loaded = listOf(said(google, "edit", 11).copy(editedAt = minute(11)), said(google, "call", 12).copy(callKind = "missed"),
            sent(google, "out", 13), said(instagram, "elsewhere", 14)))?.basis)
        assertTrue(MergedRoute.endsChoice(said(google, "new", 11), chosen.sendingRoute!!))
        assertFalse(MergedRoute.endsChoice(said(google, "same", 10), chosen.sendingRoute!!))
        // A choice of a route whose service waits, with a pin waiting too, goes to the next rule.
        of(chosen.copy(sendingRoute = RouteChoice(google.id, minute(10)), pinnedRoute = PinnedRoute(voice.id, at)), signIn = { it.id != messenger.id })!!.let {
            assertEquals(MergedRouteBasis.Only, it.basis); assertEquals("messenger:pat", it.chatId)
        }
    }

    // A service whose clock runs ahead of the phone's: its text already on screen is stamped later than a Send using choice
    // made after it, which would end the choice at once. A choice, a pin taken off and an added conversation each count from
    // past what was shown (MergedRoute.choiceTime).
    @Test fun aChoiceCountsFromPastWhatWasShownWhenAServiceClockRunsAhead() {
        val now = minute(10)
        val shown = listOf(said(google, "ahead", 15), said(messenger, "older", 3))
        fun merge(row: kotlinx.serialization.json.JsonElement) =
            com.natvlabs.messagelink.protocol.RowJson.decodeFromJsonElement(kotlinx.serialization.builtins.ListSerializer(MergeRow.serializer()), row).single()
        val made = MergeEdits.create(null, "merged:pat", "Pat", routes.map(MergeEdits::snapshot))
        val chose = merge(MergeEdits.chooseRoute(made, "merged:pat", messenger.id, now, shown))
        assertEquals(MergedRouteBasis.Chosen, of(chose, loaded = shown)?.basis)
        val unpinned = merge(MergeEdits.unpinRoute(MergeEdits.pinRoute(made, "merged:pat", messenger.id, now), "merged:pat", now, shown))
        assertEquals(MergedRouteBasis.Chosen, of(unpinned, loaded = shown)?.basis)
        val two = MergeEdits.create(null, "merged:pat", "Pat", listOf(google, messenger).map(MergeEdits::snapshot))
        val chosenOfTwo = MergeEdits.chooseRoute(two, "merged:pat", messenger.id, now, shown)
        val addedAhead = listOf(said(voice, "added-ahead", 25))
        val added = merge(MergeEdits.add(chosenOfTwo, "merged:pat", listOf(MergeEdits.snapshot(voice)), now, shown, addedAhead))
        assertEquals(MergedRouteBasis.Chosen, of(added, loaded = shown + addedAhead)?.basis)
        // A choice a text on the merge's routes has ended stays ended when a conversation is added: the phone leaves it in the merge,
        // and counted from past that text it takes the route back from where the person last wrote.
        val wrote = shown + said(google, "wrote", 16)
        val addedAfterEnd = merge(MergeEdits.add(chosenOfTwo, "merged:pat", listOf(MergeEdits.snapshot(voice)), minute(12), wrote, addedAhead))
        assertEquals(MergedRouteBasis.Answered, of(addedAfterEnd, loaded = wrote + addedAhead)?.basis)
        assertEquals(minute(15), addedAfterEnd.sendingRoute?.chosenAt)
        // A text the person writes after the choice still ends it.
        of(chose, loaded = shown + said(google, "after", 16))!!.let { assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("google:pat", it.chatId) }
        assertEquals(minute(15), MergedRoute.choiceTime(now, shown + sent(voice, "own", 20) + said(voice, "call", 30).copy(callKind = "missed")))
        assertEquals(now, MergedRoute.choiceTime(now, listOf(said(messenger, "older", 3))))
    }

    // The window's rule, not simply the member of the newest message either way: where the person last wrote, then the only
    // route, the previews, the most recently active.
    @Test fun whereTheyLastWroteThenTheOnlyRouteThenThePreviewsThenTheMostRecent() {
        of(routes = listOf(google.copy(preview = said(google, "p", 40)), messenger, voice), loaded = listOf(said(messenger, "in", 20), sent(voice, "out", 30)))!!.let {
            assertEquals(MergedRouteBasis.Answered, it.basis); assertEquals("messenger:pat", it.chatId)
        }
        assertEquals(MergedRoute("messenger:pat", MergedRouteBasis.Only), of(routes = listOf(messenger)))
        of(routes = listOf(google.copy(preview = said(google, "p", 40)), messenger.copy(preview = sent(messenger, "o", 30)), voice))!!.let {
            assertEquals(MergedRouteBasis.Previewed, it.basis); assertEquals("google:pat", it.chatId)
        }
        of(routes = listOf(google.copy(preview = said(google, "p", 20)), messenger.copy(preview = sent(messenger, "o", 30)), voice))!!.let {
            assertEquals(MergedRouteBasis.NewestPreview, it.basis); assertEquals("google:pat", it.chatId)
        }
        of()!!.let { assertEquals(MergedRouteBasis.MostRecent, it.basis); assertEquals("gvoice:pat", it.chatId) }
        assertNull(of(routes = emptyList()))
    }

    @Test fun whereThePersonLastWroteAndTheLastMessageSent() {
        // Every route's, a service waiting on sign-in included: loaded, else their newest preview.
        assertEquals("in", of(pinned, signIn = { it.id == google.id }, loaded = listOf(said(google, "in", 20), said(messenger, "older", 10)))?.heard?.id)
        assertEquals("q", of(routes = listOf(google.copy(preview = said(google, "p", 20)), messenger.copy(preview = said(messenger, "q", 25)), voice))?.heard?.id)
        assertEquals("in", of(routes = listOf(google.copy(preview = said(google, "p", 50)), messenger, voice), loaded = listOf(said(messenger, "in", 20)))?.heard?.id)
        assertNull(of(loaded = listOf(sent(google, "out", 20)))?.heard)
        // The newest that went, a send on its way counted at the moment it was made; not one refused, failed or deleted.
        of(loaded = listOf(sent(google, "a", 1), sent(messenger, "b", 2), said(voice, "in", 3)))!!.lastSent!!.let {
            assertEquals("messenger:pat", it.chatId); assertEquals("b", it.message?.id)
        }
        assertEquals(MergedSent("gvoice:pat", minute(2), null),
            of(loaded = listOf(sent(google, "a", 1)), sending = listOf(MergedSending(voice.id, minute(2), refused = false)))?.lastSent)
        assertEquals("google:pat", of(loaded = listOf(sent(google, "a", 1)),
            sending = listOf(MergedSending(voice.id, minute(2), refused = true), MergedSending(instagram.id, minute(3), refused = false)))?.lastSent?.chatId)
        assertEquals("google:pat", of(loaded = listOf(sent(google, "a", 1), sent(messenger, "f", 2).copy(delivery = MessageDelivery("FAIL_PERMANENT")),
            sent(voice, "d", 3).copy(isDeleted = true), sent(voice, "s", 4).copy(type = "system")))?.lastSent?.chatId)
        assertNull(of(loaded = listOf(said(google, "in", 1)))?.lastSent)
    }

    /** When older pages can change the answer (the PC's MergedRoute.LooksBack). */
    @Test fun aRouteFromThePreviewsOrAChoiceOlderThanWhatIsLoadedLooksBack() {
        val ownOnly = listOf(sent(google, "a", 20), sent(messenger, "b", 21))
        fun looks(merge: MergeRow, loaded: List<ChatMessage>, wholeFrom: Int? = null, signIn: (ChatSummary) -> Boolean = { false }) =
            of(merge, signIn = signIn, loaded = loaded)!!.looksBack(loaded, wholeFrom?.let(::minute))
        assertTrue("only the user's own loaded: from the previews", of(loaded = ownOnly)!!.fromPreviews && looks(plain, ownOnly))
        val answered = ownOnly + said(voice, "in", 5)
        assertFalse("where they last wrote is loaded, every member read past it", looks(plain, answered, wholeFrom = 4))
        assertTrue("found below where every member is read: another may hold a newer one", looks(plain, answered, wholeFrom = 15))
        assertFalse("not while a pin waits", looks(pinned, ownOnly, signIn = voiceWaits))
        assertFalse("a pin settles it", looks(pinned, ownOnly))
        // A choice made at minute 10: everything read across the members newer, so a text between could have ended it; read from before it, nothing can.
        assertTrue(looks(chosen, ownOnly))
        assertFalse(looks(chosen, ownOnly + sent(voice, "c", 9)))
        assertTrue("before it, but only on a member read further back than the others", looks(chosen, ownOnly + sent(voice, "c", 9), wholeFrom = 15))
    }
}
