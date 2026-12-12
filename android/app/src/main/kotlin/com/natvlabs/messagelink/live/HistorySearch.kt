package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.*
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withTimeout

data class HistoryResults(
    val hits: List<SearchHit> = emptyList(), val cursor: String? = null, val warning: String? = null,
    val seenCursors: Set<String> = emptySet(),
    val sourceWarning: String? = null,
)

/** The existing server sources are separate: Google's paged archive and Messenger's whole kept-history answer. */
class HistorySearch(private val sourceTimeoutMs: Long = 20_000, private val read: suspend (SearchQueryParams) -> Page<SearchHit>) {
    private data class Answer(val page: Page<SearchHit> = Page(), val failed: Boolean = false, val missing: Boolean = false)
    private suspend fun fetch(params: SearchQueryParams): Answer = try { Answer(withTimeout(sourceTimeoutMs) { read(params) }) }
    catch (_: TimeoutCancellationException) { currentCoroutineContext().ensureActive(); Answer(failed = true) }
    catch (e: CancellationException) { throw e }
    // A source this server does not have (the Linux server keeps no searchable Messenger history: ProtocolServer's KeptHistory is null there) is nothing
    // to search, not a failure: counted as one, every search would say some history couldn't be searched.
    catch (e: ServerRefused) { if (e.error.code == ErrorCodes.NotSupported) Answer(missing = true) else Answer(failed = true) }
    catch (_: Exception) { Answer(failed = true) }

    suspend fun first(query: String, service: Service?): HistoryResults = coroutineScope {
        val request = SearchRequest(query, filters = service?.let { SearchFilters(it.title) })
        val google = async { if (service == null || service == Service.GoogleMessages) fetch(SearchQueryParams(request)) else Answer() }
        val kept = async { if (service == null || service == Service.Messenger) fetch(SearchQueryParams(request, source = "kept")) else Answer() }
        val a = google.await()
        val b = kept.await()
        val next = next(a.page, null)
        // Each source asked that the server lacks is passed over; with none it has, nothing on the server was searched, and the words say so.
        val asked = listOf((service == null || service == Service.GoogleMessages) to a, (service == null || service == Service.Messenger) to b).filter { it.first }.map { it.second }
        val none = asked.isNotEmpty() && asked.all { it.missing }
        val warning = listOfNotNull(if (a.failed || b.failed) "Some server history couldn't be searched. Try again." else null, NoHistory.takeIf { none }, a.page.warning, b.page.warning,
            "The server stopped returning more results. Search again to refresh them.".takeIf { a.page.hasMore && next == null }).distinct().joinToString(" ").ifBlank { null }
        HistoryResults(combine(b.page.items, a.page.items), next, warning, setOfNotNull(next), warning)
    }

    suspend fun more(query: String, service: Service?, previous: HistoryResults): HistoryResults {
        val cursor = previous.cursor ?: return previous
        val answer = fetch(SearchQueryParams(SearchRequest(query, filters = service?.let { SearchFilters(it.title) }), cursor))
        if (answer.failed) return previous.copy(warning = "Couldn't load more results. Try again.")
        val page = answer.page
        val next = next(page, cursor)?.takeIf { it !in previous.seenCursors }
        return HistoryResults(combine(previous.hits, page.items), next,
            page.warning ?: if (page.hasMore && next == null) "The server stopped returning more results. Search again to refresh them." else previous.sourceWarning,
            previous.seenCursors + setOfNotNull(next), previous.sourceWarning)
    }

    private fun next(page: Page<SearchHit>, previous: String?) = page.oldestCursor?.takeIf { page.hasMore && it != previous }
    companion object {
        /** The server keeps no searchable history at all: worth saying only when nothing else was found (SearchResultsList). */
        const val NoHistory = "Your server has no saved history to search."

        fun combine(first: List<SearchHit>, second: List<SearchHit>) = (first + second)
            .filter { it.message != null && !it.message.isDeleted && !it.message.isHidden }
            .distinctBy { it.chat.id to it.message!!.id }
            .sortedWith(compareByDescending<SearchHit> { it.message!!.timestamp }.thenBy { it.chat.id }.thenBy { it.message!!.id })
    }
}
