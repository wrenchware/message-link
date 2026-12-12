package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Face
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.MessageAttachment
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDateTime

/** What the diary says of the open thread and the list's rows changing: kinds and counts, never words, names or ids. */
class ThreadLinesTest {
    private val nine = LocalDateTime.of(2026, 10, 27, 9, 0)
    private val google = "google-direct:c1"
    private val sample = Person("person-1", "Sample Person", 0)

    private fun m(id: String, minutes: Long, chatId: String = google, sender: Person? = sample, outgoing: Boolean = false, status: Status? = null) =
        Message(id, outgoing, sender, Service.GoogleMessages, Route.Rcs, Body.Text("Sample words"), nine.plusMinutes(minutes).atZone(java.time.ZoneId.systemDefault()).toInstant(), status = status, chatId = chatId,
            sourceId = id)

    private fun chat(messages: List<Message>, fresh: Boolean = true) =
        Chat(google, "Sample Person", listOf(sample), listOf(Member(Service.GoogleMessages, Route.Rcs, chatId = google)), messages = messages, fresh = fresh)

    private fun saysNothingPrivate(line: String) =
        listOf("Sample", "person-1", "c1", "m1", "m2", "preview", "google-direct").none { line.contains(it) }

    // The group snippet (no sender) giving way to the message it stood for: a swap, said whatever brought it.
    @Test fun aStandInGivingWayToItsMessageIsASwap() {
        val held = m("m1", 0)
        val before = chat(listOf(held, m("google-direct:preview:c1", 30, sender = null)), fresh = false)
        val after = chat(listOf(held, m("m2", 29)))
        val change = ThreadLines.compare(before, after)!!
        assertTrue(ThreadLines.worthWriting(change, "event"))
        val line = ThreadLines.line(change, "event", ThreadLines.serviceWord(after), 120)
        assertEquals("thread changed why=event service=GoogleMessages rows=2>2 newest=stand_in>real landed=0 gone=1 sender=none>person side=same route=same " +
            "status_moved=0 readers_moved=0 reactions_changed=0 changed_other=0 lead=same fresh=no>yes since_open_ms=120", line)
        assertTrue(line, saysNothingPrivate(line))
        assertEquals(line, ThreadLines.describe(before, after, "event", 120))
    }

    // A message arriving is counted, and written only while the conversation opens or catches up, not for every arrival of the day.
    @Test fun anArrivalIsNoSwap() {
        val held = m("m1", 0)
        val change = ThreadLines.compare(chat(listOf(held)), chat(listOf(held, m("m2", 5))))!!
        val line = ThreadLines.line(change, "event", "GoogleMessages", 0)
        assertTrue(line, line.contains(" rows=1>2 newest=landed landed=1 gone=0 status_moved=0 "))
        assertFalse(line, line.contains("sender=") || line.contains("side=") || line.contains("route="))
        assertFalse(ThreadLines.worthWriting(change, "event"))
        assertFalse(ThreadLines.worthWriting(change, "read"))
        assertTrue(ThreadLines.worthWriting(change, "open_page"))
        assertTrue(ThreadLines.worthWriting(change, "catch_up"))
        assertTrue(ThreadLines.worthWriting(change, "let_go"))
        // What a push brings is written whole, as a connection's catching up is.
        assertTrue(ThreadLines.worthWriting(change, "push"))
    }

    /**
     * A message drawn again in place for anything but its receipt, readers or reactions is counted, and is a swap: the photo that
     * sharpens, the words that become a link card, an older message's sender. A face read again under a new address alone is not.
     */
    @Test fun aMessageChangedInPlaceIsASwap() {
        val older = m("m1", 0)
        val newest = m("m2", 5)
        val blurry = Body.Photo(0, picture = Picture("pic-1", MessageAttachment(type = "img", availability = "thumbnail")))
        val sharp = blurry.copy(picture = Picture("pic-1", MessageAttachment(type = "img", availability = "ready")))
        val change = ThreadLines.compare(chat(listOf(older, newest.copy(body = blurry))), chat(listOf(older, newest.copy(body = sharp))))!!
        assertEquals(1, change.changedOther)
        assertTrue(change.swapped)
        assertTrue(ThreadLines.worthWriting(change, "event"))
        val line = ThreadLines.line(change, "event", "GoogleMessages", 0)
        assertTrue(line, line.contains(" newest=same landed=0 gone=0 sender=same side=same route=same status_moved=0 readers_moved=0 reactions_changed=0 " +
            "changed_other=1 lead=same "))
        assertTrue(line, line.endsWith(" since_open_ms=0 changed_kinds=body:1"))
        assertTrue(line, saysNothingPrivate(line) && !line.contains("pic-1"))
        // Words that become a link card, and an older message whose sender changed.
        val words = chat(listOf(older, newest))
        assertEquals(1, ThreadLines.compare(words, chat(listOf(older, newest.copy(body = Body.Link("Sample words", "Sample title", "example.com", 0)))))!!.changedOther)
        val other = Person("person-2", "Other Person", 0)
        val resent = ThreadLines.compare(words, chat(listOf(older.copy(sender = other), newest)))!!
        assertEquals(1, resent.changedOther)
        assertEquals("sender:1", resent.otherKinds)
        assertEquals("same", resent.sender)
        // A receipt is counted as one, and as nothing else.
        val sent = m("m3", 6, sender = null, outgoing = true, status = Status.Sent)
        val receipt = ThreadLines.compare(chat(listOf(older, sent)), chat(listOf(older, sent.copy(status = Status.Delivered))))!!
        assertEquals(1, receipt.statusMoved)
        assertEquals(0, receipt.changedOther)
        // The sender's face read again under a new address: the same person, drawn the same.
        val face = Face("face-1", "https://example.com/a", Picture("face-1", MessageAttachment(type = "img")))
        val before = chat(listOf(older.copy(sender = sample.copy(face = face)), newest))
        assertNull(ThreadLines.compare(before, chat(listOf(older.copy(sender = sample.copy(face = face.copy(source = "https://example.com/b"))), newest))))
        // Equal messages that are other objects: nothing changed.
        assertNull(ThreadLines.compare(words, chat(listOf(m("m1", 0), m("m2", 5)))))
    }

    // A send on its way is drawn after a stand-in still there: neither replaced it. Only a stand-in gone from the list gave way.
    @Test fun aStandInStillThereGaveWayToNothing() {
        val held = m("m1", 0)
        val standIn = m("google-direct:preview:c1", 30, sender = null)
        val waiting = chat(listOf(held, standIn), fresh = false)
        val sending = ThreadLines.compare(waiting, chat(listOf(held, standIn, m("local:abc", 31, sender = null, outgoing = true, status = Status.Sending)),
            fresh = false))!!
        assertEquals("same", sending.newest)
        assertFalse(sending.swapped)
        // A message that came after it, the stand-in still drawn: an arrival.
        val arrived = ThreadLines.compare(waiting, chat(listOf(held, standIn, m("m2", 32)), fresh = false))!!
        assertEquals("landed", arrived.newest)
        assertFalse(arrived.swapped)
        // Gone from the list, it gave way.
        assertEquals("stand_in>real", ThreadLines.compare(waiting, chat(listOf(held, m("m2", 32)), fresh = false))!!.newest)
    }

    // Readers by who they are: their faces built again from new addresses are no reader moving, and nothing to say.
    @Test fun readersAreComparedByWhoTheyAre() {
        val face = Face("face-1", "https://example.com/a", Picture("face-1", MessageAttachment(type = "img")))
        val reader = Person("person-2", "Other Person", 0, face)
        val read = m("m1", 0, sender = null, outgoing = true, status = Status.Read)
        val before = chat(listOf(read.copy(readBy = listOf(reader))))
        assertNull(ThreadLines.compare(before, chat(listOf(read.copy(readBy = listOf(reader.copy(face = face.copy(source = "https://example.com/b"))))))))
        // Another reader: moved, and no swap.
        val moved = ThreadLines.compare(before, chat(listOf(read.copy(readBy = listOf(sample)))))!!
        assertEquals(1, moved.readersMoved)
        assertEquals(0, moved.changedOther)
        assertFalse(moved.swapped)
        // One more reader: moved too.
        assertEquals(1, ThreadLines.compare(before, chat(listOf(read.copy(readBy = listOf(reader, sample)))))!!.readersMoved)
    }

    @Test fun aReceiptIsCountedAndNothingIsNull() {
        val sent = m("m1", 0, sender = null, outgoing = true, status = Status.Sent)
        val change = ThreadLines.compare(chat(listOf(sent)), chat(listOf(sent.copy(status = Status.Read))))!!
        assertEquals(1, change.statusMoved)
        assertFalse(change.swapped)
        assertTrue(ThreadLines.line(change, "event", "GoogleMessages", 0).contains(" newest=same landed=0 gone=0 sender=same side=same route=same status_moved=1 "))
        // The same list, or the same messages again in another list: nothing to say.
        val same = chat(listOf(sent))
        assertNull(ThreadLines.compare(same, same))
        assertNull(ThreadLines.compare(same, chat(same.messages.toList())))
    }

    // Rows that go are a swap: a merge showing older rows for a moment, then only as far back as every member is read.
    @Test fun rowsThatGoAreASwap() {
        val change = ThreadLines.compare(chat(listOf(m("m0", -60), m("m1", 0))), chat(listOf(m("m1", 0))))!!
        assertEquals(1, change.gone)
        assertTrue(ThreadLines.worthWriting(change, "typing"))
    }

    @Test fun aMergeSendingThroughAnotherServiceSaysSo() {
        val members = listOf(Member(Service.GoogleMessages, Route.Rcs, chatId = google), Member(Service.Instagram, chatId = "instagram:sample:chat:c2"))
        val messages = listOf(m("m1", 0))
        val before = Chat("merged:x", "Sample Person", listOf(sample), members, messages = messages, sourceChatIds = members.map { it.chatId!! })
        val after = before.copy(route = MergedRoute("instagram:sample:chat:c2", MergedRouteBasis.Answered))
        val change = ThreadLines.compare(before, after)!!
        assertEquals("GoogleMessages>Instagram", change.lead)
        assertTrue(ThreadLines.worthWriting(change, "event"))
        assertTrue(ThreadLines.describe(before, after, "list", 40)!!.startsWith("thread changed why=list service=merged rows=1>1 newest=same "))
        assertEquals("merge route changed from=GoogleMessages to=Instagram why=list stale_members=1", ThreadLines.routeLine(before, after, "list", 1))
        assertNull(ThreadLines.routeLine(before, before.copy(), "list", 0))
        assertNull(ThreadLines.routeLine(chat(messages), chat(messages), "list", 0))
    }

    // The summary drawn after held messages of its conversation: the stretch between is missing until the page comes.
    @Test fun aGapIsTheMinutesBetweenTheHeldAndTheSummary() {
        val held = listOf(m("m1", 0), m("m2", 10))
        val gap = ThreadLines.gapOf(chat(held + m("google-direct:preview:c1", 165, sender = null)))
        assertNotNull(gap)
        assertEquals("thread gap why=reconnect behind_min=155", ThreadLines.gapLine(gap!!, "reconnect"))
        // Printed whole it says its minutes alone; the same minutes after another held message are another gap.
        assertEquals("Gap(behind_min=155)", gap.toString())
        assertNotEquals(gap, ThreadLines.gapOf(chat(listOf(m("m1", 0), m("m3", 10), m("google-direct:preview:c1", 165, sender = null)))))
        // A send on its way is drawn after it, and changes nothing; the same gap again is the same gap.
        val sending = m("local:abc", 170, sender = null, outgoing = true, status = Status.Sending)
        assertEquals(gap, ThreadLines.gapOf(chat(held + m("google-direct:preview:c1", 165, sender = null) + sending)))
        // Instagram's stand-in ends its id with ":preview".
        val instagram = "instagram:sample:chat:c2"
        assertEquals(30L, ThreadLines.gapOf(chat(listOf(m("i1", 0, chatId = instagram), m("$instagram:preview", 30, chatId = instagram))))?.behindMin)
        // No held message of its own conversation before it, or none older: no gap.
        assertNull(ThreadLines.gapOf(chat(listOf(m("google-direct:preview:c1", 165)))))
        assertNull(ThreadLines.gapOf(chat(listOf(m("i1", 0, chatId = instagram), m("google-direct:preview:c1", 165)))))
        assertNull(ThreadLines.gapOf(chat(listOf(m("m1", 0), m("google-direct:preview:c1", 0)))))
        assertNull(ThreadLines.gapOf(chat(held + m("m3", 165))))
    }

    @Test fun rowSourcesAreSaidMostFrequentFirst() {
        assertEquals("live row source changed why=let_go rows=4 held>snippet=3 snippet>held=1",
            ThreadLines.sourceLine("let_go", mapOf("snippet>held" to 1, "held>snippet" to 3)))
    }

    // What publishing was for, on the perf line it already writes: a line each would have been thousands a day.
    @Test fun timingsSayWhatTheRunsWereFor() {
        val said = mutableListOf<String>()
        val timings = Timings("publish", { said += it }, every = 3)
        timings.add(2_000_000, 10, "list")
        timings.add(5_500_000, 10, "event")
        assertTrue(said.isEmpty())
        timings.add(1_000_000, 12, "list")
        assertEquals(listOf("perf publish count=3 rows=12 p50_ms=2.0 p95_ms=5.5 max_ms=5.5 why=list:2/2.0,event:1/5.5"), said)
        // Each line counts its own runs; one without a reason says none.
        timings.add(1_000_000, 1, "timer")
        timings.flush(1)
        assertEquals("perf publish count=1 rows=1 p50_ms=1.0 p95_ms=1.0 max_ms=1.0 why=timer:1/1.0", said.last())
        val plain = Timings("open", { said += it }, every = 2)
        plain.add(1_000_000, 1)
        plain.add(3_000_000, 1)
        assertEquals("perf open count=2 rows=1 p50_ms=3.0 p95_ms=3.0 max_ms=3.0", said.last())
    }
}
