package com.natvlabs.messagelink.contacts

import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

// Save contacts from your PC on the phone (protocol 29), against a fake phone book: never a second contact for one request, whatever is offered again.
class PhoneContactsTest {
    private val account = "owner.synthetic@example.com"
    private val number = "+1 312 555 0199"

    private class Book : PhoneBook {
        data class Contact(val raw: Long, var name: String, val numbers: MutableList<String>, var photo: ByteArray? = null, val account: String)
        val contacts = mutableListOf<Contact>()
        var creates = 0
        var adds = 0
        var crashAfterWrite = false

        private fun digits(number: String) = number.filter(Char::isDigit).takeLast(10)

        override fun byNumber(account: String, number: String) =
            contacts.filter { contact -> contact.numbers.any { digits(it) == digits(number) } }.map { Found(it.name, if (it.account == account) setOf(it.raw) else emptySet()) }

        override fun create(account: String, given: String?, family: String?, number: String, type: NumberType, company: String?): String {
            creates++
            val name = listOfNotNull(given, family).joinToString(" ").ifEmpty { company.orEmpty() }
            contacts += Contact(100L + contacts.size, name, mutableListOf(number), account = account)
            if (crashAfterWrite) throw IllegalStateException("the process ended")
            return name
        }

        override fun nameOf(account: String, raw: Long) = contacts.firstOrNull { it.raw == raw && it.account == account }?.name

        override fun addNumber(account: String, raw: Long, number: String, type: NumberType) {
            adds++
            contacts.first { it.raw == raw }.numbers += number
            if (crashAfterWrite) throw IllegalStateException("the process ended")
        }

        override fun setPhoto(account: String, number: String, bytes: ByteArray?): String {
            val found = contacts.filter { contact -> contact.account == account && contact.numbers.any { digits(it) == digits(number) } }
            if (found.isEmpty()) return PhoneContacts.NOT_FOUND
            if (found.size > 1) return PhoneContacts.SEVERAL
            found[0].photo = bytes
            return PhoneContacts.SAVED
        }

        override fun search(account: String, query: String, limit: Int) =
            contacts.filter { it.account == account && it.name.contains(query, ignoreCase = true) }.take(limit).map { PhoneContacts.Match(it.raw.toString(), it.name, it.numbers.size) }
    }

    private class Memory : Ledger {
        val kept = HashMap<String, Any>()
        override fun started(id: String) = id in kept
        override fun start(id: String): Boolean { kept[id] = "started"; return true }
        override fun answered(id: String) = kept[id] as? PhoneContacts.Done
        override fun answer(done: PhoneContacts.Done) { kept[done.id] = done.copy(name = null) }
    }

    private fun new(id: String = "r1") = PhoneContacts.Request(id, PhoneContacts.NEW, "Ann", "Lee", number, "mobile", "Acme")

    @Test fun makesAContactOnceAndAnswersTheSameWhenOfferedAgain() {
        val book = Book()
        val ledger = Memory()
        val work = PhoneContacts.Work(book, ledger, account)
        assertEquals(PhoneContacts.Done("r1", PhoneContacts.SAVED, "Ann Lee"), work.answer(new()))
        // The answer was lost on the way: offered again, answered from the record (which keeps no names), nothing written.
        assertEquals(PhoneContacts.Done("r1", PhoneContacts.SAVED), work.answer(new()))
        assertEquals(1, book.creates)
    }

    @Test fun aCrashBetweenTheWriteAndTheAnswerNeverMakesASecondContact() {
        val book = Book().apply { crashAfterWrite = true }
        val ledger = Memory()
        assertEquals(PhoneContacts.FAILED, PhoneContacts.Work(book, ledger, account).answer(new()).outcome)
        book.crashAfterWrite = false
        // The next run finds the number it wrote under a request it had started: saved, not a second contact and not "already".
        assertEquals(PhoneContacts.Done("r1", PhoneContacts.SAVED, "Ann Lee"), PhoneContacts.Work(book, ledger, account).answer(new()))
        assertEquals(1, book.creates)
        assertEquals(1, book.contacts.size)
    }

    @Test fun aNumberSomeoneHasIsAlreadyAContact() {
        val book = Book().apply { contacts += Book.Contact(7, "Annie L", mutableListOf("3125550199"), account = "other@example.com") }
        assertEquals(PhoneContacts.Done("r1", PhoneContacts.ALREADY, "Annie L"), PhoneContacts.Work(book, Memory(), account).answer(new()))
        assertEquals(0, book.creates)
    }

    @Test fun addsANumberToAnExistingContactOnce() {
        val book = Book().apply { contacts += Book.Contact(7, "Bea Moss", mutableListOf("+1 312 555 0100"), account = "owner.synthetic@example.com") }
        val ledger = Memory()
        val add = PhoneContacts.Request("a1", PhoneContacts.ADD_NUMBER, phone = number, phoneType = "work", contact = "7")
        book.crashAfterWrite = true
        assertEquals(PhoneContacts.FAILED, PhoneContacts.Work(book, ledger, account).answer(add).outcome)
        book.crashAfterWrite = false
        assertEquals(PhoneContacts.Done("a1", PhoneContacts.SAVED, "Bea Moss"), PhoneContacts.Work(book, ledger, account).answer(add))
        assertEquals(1, book.adds)
        assertEquals(2, book.contacts.single().numbers.size)
        // Another request for the same number, made fresh: it is already there.
        assertEquals(PhoneContacts.ALREADY, PhoneContacts.Work(book, ledger, account).answer(add.copy(id = "a2")).outcome)
        // A contact gone from the phone, or one in another account, is not found.
        assertEquals(PhoneContacts.NOT_FOUND, PhoneContacts.Work(book, ledger, account).answer(add.copy(id = "a3", contact = "99", phone = "+1 646 555 0100")).outcome)
        assertEquals(PhoneContacts.NOT_FOUND, PhoneContacts.Work(book, ledger, "other@example.com").answer(add.copy(id = "a4", phone = "+1 646 555 0100")).outcome)
    }

    @Test fun photosAndSearches() {
        val book = Book().apply {
            contacts += Book.Contact(7, "Bea Moss", mutableListOf(number), account = "owner.synthetic@example.com")
            contacts += Book.Contact(8, "Bea Twin", mutableListOf("+1 646 555 0100"), account = "owner.synthetic@example.com")
            contacts += Book.Contact(9, "Bea Other", mutableListOf("+1 646 555 0100"), account = "owner.synthetic@example.com")
        }
        val work = PhoneContacts.Work(book, Memory(), account)
        val png = byteArrayOf(1, 2, 3)
        assertEquals(PhoneContacts.SAVED, work.answer(PhoneContacts.Request("p1", PhoneContacts.PHOTO, phone = number, photo = java.util.Base64.getEncoder().encodeToString(png))).outcome)
        assertTrue(book.contacts[0].photo!!.contentEquals(png))
        assertEquals(PhoneContacts.SAVED, work.answer(PhoneContacts.Request("p2", PhoneContacts.PHOTO, phone = number)).outcome)
        assertNull(book.contacts[0].photo)
        assertEquals(PhoneContacts.SEVERAL, work.answer(PhoneContacts.Request("p3", PhoneContacts.PHOTO, phone = "+1 646 555 0100")).outcome)
        assertEquals(PhoneContacts.NOT_FOUND, work.answer(PhoneContacts.Request("p4", PhoneContacts.PHOTO, phone = "+1 718 555 0100")).outcome)
        val found = work.answer(PhoneContacts.Request("s1", PhoneContacts.SEARCH, query = "bea"))
        assertEquals(PhoneContacts.SAVED, found.outcome)
        assertEquals(listOf("7", "8", "9"), found.matches!!.map { it.contact })
        assertEquals(0, work.answer(PhoneContacts.Request("s2", PhoneContacts.SEARCH, query = "b")).matches!!.size)
    }

    @Test fun withoutThePermissionItIsRefused() {
        val book = object : PhoneBook by Book() {
            override fun byNumber(account: String, number: String): List<Found> = throw SecurityException("no permission")
        }
        assertEquals(PhoneContacts.REFUSED, PhoneContacts.Work(book, Memory(), account).answer(new()).outcome)
    }

    // The run over the wire: off says so and takes nothing; on takes and answers each; a server before 29 is let be.
    @Test fun servesOverTheWire() = runTest {
        val calls = mutableListOf<String>()
        val answers = mutableListOf<JsonObject>()
        val book = Book()
        val batches = ArrayDeque<List<PhoneContacts.Request>>()
        suspend fun call(method: String, params: JsonObject?): JsonElement {
            calls += method
            return when (method) {
                PhoneContacts.OFFER -> { assertEquals(params!!["on"]!!.jsonPrimitive.content == "true", params["account"]?.jsonPrimitive?.content == account); buildJsonObject { } }
                PhoneContacts.TAKE -> WireJson.encodeToJsonElement(PhoneContacts.Take.serializer(), PhoneContacts.Take(batches.removeFirstOrNull() ?: emptyList()))
                PhoneContacts.DONE -> { answers += params!!; buildJsonObject { } }
                else -> error(method)
            }
        }
        assertEquals("off", PhoneContacts.serve({ PhoneContacts.Now(null, true) }, { book }, Memory(), ::call))
        assertEquals(listOf(PhoneContacts.OFFER), calls)
        calls.clear()
        assertEquals("off", PhoneContacts.serve({ PhoneContacts.Now(PhoneContacts.Setting(account), false) }, { book }, Memory(), ::call))
        calls.clear()
        batches += listOf(new())
        assertEquals("served count=1", PhoneContacts.serve({ PhoneContacts.Now(PhoneContacts.Setting(account), true) }, { book }, Memory(), ::call))
        assertEquals(listOf(PhoneContacts.OFFER, PhoneContacts.TAKE, PhoneContacts.DONE, PhoneContacts.TAKE), calls)
        assertEquals("saved", answers.single()["outcome"]!!.jsonPrimitive.content)
        val older: suspend (String, JsonObject?) -> JsonElement = { _, _ -> throw ServerRefused(ProtocolError(ErrorCodes.NotSupported)) }
        assertEquals("unsupported", PhoneContacts.serve({ PhoneContacts.Now(PhoneContacts.Setting(account), true) }, { book }, Memory(), older))
    }

    // Two batches drained in one run; the switch turned off during it stops the writes there.
    @Test fun drainsAndStopsWhenTurnedOff() = runTest {
        val book = Book()
        val batches = ArrayDeque(listOf(listOf(new("b1"), new("b2").copy(phone = "+1 646 555 0101")), listOf(new("b3").copy(phone = "+1 646 555 0102"))))
        var on = true
        val done = mutableListOf<String>()
        suspend fun call(method: String, params: JsonObject?): JsonElement = when (method) {
            PhoneContacts.TAKE -> WireJson.encodeToJsonElement(PhoneContacts.Take.serializer(), PhoneContacts.Take(batches.removeFirstOrNull() ?: emptyList()))
            PhoneContacts.DONE -> { done += params!!["id"]!!.jsonPrimitive.content; if (done.size == 1) on = false; buildJsonObject { } }
            else -> buildJsonObject { }
        }
        assertEquals("served count=1 stopped=yes", PhoneContacts.serve({ PhoneContacts.Now(PhoneContacts.Setting(account), on) }, { book }, Memory(), ::call))
        assertEquals(listOf("b1"), done)
        // The server offers what was taken and not answered again.
        batches.addFirst(listOf(new("b2").copy(phone = "+1 646 555 0101")))
        on = true
        assertEquals("served count=2", PhoneContacts.serve({ PhoneContacts.Now(PhoneContacts.Setting(account), on) }, { book }, Memory(), ::call))
        assertEquals(3, book.creates)
    }

    // A photo started before a crash is never written again: it may have been, and a newer one may have been set since.
    @Test fun aPhotoStartedBeforeACrashIsUnknown() {
        val book = Book().apply { contacts += Book.Contact(7, "Bea Moss", mutableListOf(number), account = "owner.synthetic@example.com") }
        val ledger = Memory().apply { start("p9") }
        assertEquals(PhoneContacts.UNKNOWN, PhoneContacts.Work(book, ledger, account).answer(PhoneContacts.Request("p9", PhoneContacts.PHOTO, phone = number)).outcome)
        assertEquals(PhoneContacts.UNKNOWN, PhoneContacts.Work(book, ledger, account).answer(PhoneContacts.Request("p9", PhoneContacts.PHOTO, phone = number)).outcome)
    }

    // A record that could not be kept writes nothing.
    @Test fun nothingIsWrittenWithoutTheRecord() {
        val book = Book()
        val ledger = object : Ledger by Memory() { override fun start(id: String) = false }
        assertEquals(PhoneContacts.FAILED, PhoneContacts.Work(book, ledger, account).answer(new()).outcome)
        assertEquals(0, book.creates)
    }

    @Test fun namesStayWithinWhatTheServerTakes() {
        val long = "x".repeat(128)
        val done = PhoneContacts.Work(Book(), Memory(), account).answer(PhoneContacts.Request("n1", PhoneContacts.NEW, long, long, number, "mobile"))
        assertEquals(PhoneContacts.NAME, done.name!!.length)
    }

    @Test fun readsOnlyItsOwnSignal() {
        assertTrue(PhoneContacts.signalled(buildJsonObject { put("name", "phoneContacts") }))
        assertEquals(false, PhoneContacts.signalled(buildJsonObject { put("name", "push") }))
        assertEquals(false, PhoneContacts.signalled(null))
    }
}
