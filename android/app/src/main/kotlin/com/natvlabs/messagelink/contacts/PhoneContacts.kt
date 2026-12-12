package com.natvlabs.messagelink.contacts

import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.WireJson
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/**
 * Save contacts from your PC (protocol 29): a PC hands the server a new contact, a number for an existing one or a contact's photo, and this
 * phone writes it into the Google account chosen in Settings, which Google syncs everywhere. The PC never talks to Google. The phone answers what waits whenever
 * it reaches the server: on each connection while open, on the `phoneContacts` signal, and on the server's `contacts` push while closed.
 *
 * Never twice: the phone records each request it starts ([Ledger]) before it writes, and looks the number up first, so a request offered again (a crash between
 * the write and the answer, an answer lost on the way) is answered from that record or found already there, never written a second time.
 */
object PhoneContacts {
    const val OFFER = "phonebook.offer"
    const val TAKE = "phonebook.take"
    const val DONE = "phonebook.done"
    /** The account signal: a phone turned it on or off, a request was submitted or answered. */
    const val SIGNAL = "phoneContacts"

    const val NEW = "new"
    const val ADD_NUMBER = "addNumber"
    const val PHOTO = "photo"
    const val SEARCH = "search"

    const val SAVED = "saved"
    const val ALREADY = "already"
    const val NOT_FOUND = "notFound"
    const val SEVERAL = "several"
    const val REFUSED = "refused"
    const val FAILED = "failed"
    /** Started and never answered, for a write that cannot be looked up afterwards (a photo): it may have been made, so it is not made again. */
    const val UNKNOWN = "unknown"
    /** Names in an answer, cut here: a first and a last name of the PC's longest stay inside what the server takes. */
    const val NAME = 200

    /** Whether an `account` event's payload is the contacts signal. */
    fun signalled(payload: JsonElement?): Boolean = runCatching {
        ((payload as? JsonObject)?.get("name") as? JsonPrimitive)?.takeIf { it.isString }?.content == SIGNAL
    }.getOrDefault(false)

    private val running = Mutex()

    /** What a run reads afresh before it tells the server and before each write: the setting, and whether the permission (and the account) are still there. */
    data class Now(val setting: Setting?, val allowed: Boolean) {
        val on get() = setting != null && allowed
    }

    /**
     * Tells the server whether this phone saves contacts (from [now], read at the start and again before each request), then answers everything waiting for it
     * through [call], a batch at a time until none is left. Runs wait their turn in the process rather than being dropped, so a run asked for during another
     * (the switch turned off, another account chosen) still tells the server what it says. Returns a fixed word for the diary.
     */
    suspend fun serve(now: () -> Now, book: () -> PhoneBook, ledger: Ledger, call: suspend (String, JsonObject?) -> JsonElement, budgetMs: Long = BUDGET_MS): String =
        // Bounded, waiting included: a live run whose connection stalled must not hold the lock past the push job's own catch-up.
        kotlinx.coroutines.withTimeoutOrNull(budgetMs) { running.withLock { once(now, book, ledger, call) } } ?: "timeout"

    /** How long one run may take, waiting for its turn included: well inside the push job's 165 s, which reads the conversations after it. */
    const val BUDGET_MS = 45_000L

    private suspend fun once(now: () -> Now, book: () -> PhoneBook, ledger: Ledger, call: suspend (String, JsonObject?) -> JsonElement): String {
        val first = now()
        try {
            call(OFFER, paramsOf(OfferParams(first.on, first.setting?.account?.takeIf { first.on })))
        } catch (e: ServerRefused) {
            // A server before 29 answers not supported: nothing to do there.
            return "unsupported"
        }
        if (!first.on) return "off"
        val account = first.setting!!.account
        val work = Work(book(), ledger, account)
        var answered = 0
        // A closed phone woken once answers everything (the server hands 20 at a time); a bound on the rounds keeps a broken server from looping it.
        repeat(ROUNDS) {
            val take = WireJson.decodeFromJsonElement(Take.serializer(), call(TAKE, null))
            if (take.requests.isEmpty()) return "served count=$answered"
            for (request in take.requests) {
                // Turned off, or moved to another account, while this ran: nothing more is written, and the next run tells the server.
                val still = now()
                if (!still.on || still.setting?.account != account) return "served count=$answered stopped=yes"
                call(DONE, paramsOf(work.answer(request)))
                answered++
            }
        }
        return "served count=$answered rounds=max"
    }

    private const val ROUNDS = 10

    /** Answers one request against [book] in [account], recording it in [ledger] first so a second offer of it never writes twice. */
    class Work(private val book: PhoneBook, private val ledger: Ledger, private val account: String) {
        fun answer(request: Request): Done {
            if (request.kind == SEARCH) return search(request)
            ledger.answered(request.id)?.let { return it }
            val resumed = ledger.started(request.id)
            // Nothing is written unless the record that it was started is kept: without it, a crash after the write would write it again.
            if (!resumed && !ledger.start(request.id)) return Done(request.id, FAILED)
            val done = try {
                when (request.kind) {
                    NEW -> create(request, resumed)
                    ADD_NUMBER -> addNumber(request, resumed)
                    // A photo set or removed leaves nothing to look up: one started before a crash is not written again (an uncertain change is never resent).
                    PHOTO -> if (resumed) Done(request.id, UNKNOWN) else photo(request)
                    else -> Done(request.id, FAILED)
                }
            } catch (e: SecurityException) {
                Done(request.id, REFUSED)
            } catch (e: Exception) {
                Done(request.id, FAILED)
            }
            // A failure is not kept as the answer: the record says it was started, so a second offer looks again rather than writes blind.
            if (done.outcome != FAILED) ledger.answer(done)
            // The name only on the way out: the record keeps ids and outcomes.
            return done.copy(name = done.name?.take(NAME))
        }

        private fun search(request: Request): Done = try {
            val query = request.query?.trim().orEmpty()
            Done(request.id, SAVED, matches = if (query.length < 2) emptyList() else book.search(account, query, MATCHES))
        } catch (e: SecurityException) {
            Done(request.id, REFUSED)
        } catch (e: Exception) {
            Done(request.id, FAILED)
        }

        // The number first: anyone who has it is already a contact, and one this request made before a crash is this request's, saved.
        private fun create(request: Request, resumed: Boolean): Done {
            val phone = request.phone?.trim().orEmpty()
            if (phone.isEmpty()) return Done(request.id, FAILED)
            book.byNumber(account, phone).firstOrNull()?.let { found -> return Done(request.id, if (resumed) SAVED else ALREADY, found.name) }
            val name = book.create(account, request.givenName?.trim(), request.familyName?.trim(), phone, type(request.phoneType), request.company?.trim())
            return Done(request.id, SAVED, name)
        }

        private fun addNumber(request: Request, resumed: Boolean): Done {
            val phone = request.phone?.trim().orEmpty()
            val raw = request.contact?.toLongOrNull() ?: return Done(request.id, NOT_FOUND)
            if (phone.isEmpty()) return Done(request.id, FAILED)
            val target = book.nameOf(account, raw) ?: return Done(request.id, NOT_FOUND)
            book.byNumber(account, phone).firstOrNull()?.let { found ->
                val there = raw in found.rawIds
                return Done(request.id, if (there && resumed) SAVED else ALREADY, found.name)
            }
            book.addNumber(account, raw, phone, type(request.phoneType))
            return Done(request.id, SAVED, target)
        }

        private fun photo(request: Request): Done {
            val phone = request.phone?.trim().orEmpty()
            if (phone.isEmpty()) return Done(request.id, FAILED)
            val bytes = request.photo?.let { java.util.Base64.getDecoder().decode(it) }
            val outcome = book.setPhoto(account, phone, bytes)
            return Done(request.id, outcome)
        }
    }

    /** The phone's own word for a number's type, from the PC's. */
    fun type(word: String?): NumberType = when (word) {
        "home" -> NumberType.Home
        "work" -> NumberType.Work
        "main" -> NumberType.Main
        "other" -> NumberType.Other
        else -> NumberType.Mobile
    }

    private const val MATCHES = 25

    @Serializable data class OfferParams(val on: Boolean, val account: String? = null)
    @Serializable data class Request(
        val id: String, val kind: String, val givenName: String? = null, val familyName: String? = null, val phone: String? = null, val phoneType: String? = null,
        val company: String? = null, val contact: String? = null, val photo: String? = null, val query: String? = null,
    )
    @Serializable data class Take(val requests: List<Request> = emptyList())
    @Serializable data class Match(val contact: String, val name: String, val numbers: Int)
    @Serializable data class Done(val id: String, val outcome: String, val name: String? = null, val matches: List<Match>? = null)

    /** Save contacts from your PC, as Settings left it: on, into [account]. */
    data class Setting(val account: String)
}

enum class NumberType { Mobile, Home, Work, Main, Other }

/** Someone the phone found by a number: the contact's name, and its raw contacts in the chosen account. */
data class Found(val name: String, val rawIds: Set<Long>)

/** The phone's contacts as the work needs them, all within one Google account. */
interface PhoneBook {
    /** The contacts that have [number], in any account, each with its raw contacts in [account]. */
    fun byNumber(account: String, number: String): List<Found>
    /** A new contact in [account]; its name as the phone shows it. */
    fun create(account: String, given: String?, family: String?, number: String, type: NumberType, company: String?): String
    /** The name of raw contact [raw] in [account], or null when it is gone or in another account. */
    fun nameOf(account: String, raw: Long): String?
    /** [number] added to raw contact [raw]. */
    fun addNumber(account: String, raw: Long, number: String, type: NumberType)
    /** The photo of the one contact in [account] with [number] set, or removed when [bytes] is null: saved, notFound or several. */
    fun setPhoto(account: String, number: String, bytes: ByteArray?): String
    /** The raw contacts in [account] whose name has [query], with how many numbers each has. */
    fun search(account: String, query: String, limit: Int): List<PhoneContacts.Match>
}

/** What this phone has done with each request: started (before its write) and answered (after). Kept across restarts. */
interface Ledger {
    fun started(id: String): Boolean
    /** Records that [id] is being written; false when the record could not be kept, and nothing may be written then. */
    fun start(id: String): Boolean
    fun answered(id: String): PhoneContacts.Done?
    fun answer(done: PhoneContacts.Done)
}
