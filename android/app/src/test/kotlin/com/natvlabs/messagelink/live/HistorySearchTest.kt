package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.*
import kotlinx.coroutines.*
import kotlinx.coroutines.test.runTest
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant

class HistorySearchTest {
    private fun hit(id: String, second: Long = 0) = SearchHit(ChatSummary(id = "messenger:a"),
        ChatMessage(id = id, chatId = "messenger:a", text = "sample", timestamp = Instant.ofEpochSecond(second)))

    @Test fun readsExistingWireAndPagesArchiveWithoutRepeatingKeptSource() = runBlocking {
        val calls = java.util.Collections.synchronizedList(mutableListOf<SearchQueryParams>())
        val search = HistorySearch { p ->
            calls += p
            when {
                p.source == "kept" -> Page(listOf(hit("kept", 2), hit("duplicate", 1)))
                p.cursor == null -> Page(listOf(hit("duplicate", 1), hit("archive", 3)), hasMore = true, oldestCursor = "next")
                else -> Page(listOf(hit("older", 0)))
            }
        }
        val first = search.first("sample", null)
        assertEquals(listOf("archive", "kept", "duplicate"), first.hits.map { it.message!!.id })
        val second = search.more("sample", null, first)
        assertEquals(4, second.hits.size)
        assertNull(second.cursor)
        assertEquals(1, calls.count { it.source == "kept" })
        val json = WireJson.encodeToString(SearchQueryParams.serializer(), calls.first { it.source == "kept" })
        assertTrue(json.contains("\"kind\":\"messages\""))
        assertTrue(json.contains("\"source\":\"kept\""))
    }

    @Test fun sourceFailureKeepsOtherResultsAndCanBeRetried() = runBlocking {
        val search = HistorySearch { if (it.source == "kept") throw java.io.IOException() else Page(listOf(hit("archive"))) }
        val found = search.first("sample", null)
        assertEquals(1, found.hits.size)
        assertNotNull(found.warning)
    }

    // The Linux server keeps no searchable Messenger history: its not_supported is a source it lacks, not one that failed.
    @Test fun sourceTheServerLacksIsNoWarning() = runBlocking {
        val search = HistorySearch { if (it.source == "kept") throw ServerRefused(ProtocolError(code = ErrorCodes.NotSupported)) else Page(listOf(hit("archive"))) }
        val found = search.first("sample", null)
        assertEquals(1, found.hits.size)
        assertNull(found.warning)
    }

    @Test fun slowSourceDoesNotDiscardOtherSourcesResults() = runTest {
        val search = HistorySearch(sourceTimeoutMs = 100) {
            if (it.source == "kept") delay(2000)
            Page(listOf(hit(if (it.source == "kept") "late" else "archive")))
        }
        val found = search.first("sample", null)
        assertEquals(listOf("archive"), found.hits.map { it.message!!.id })
        assertNotNull(found.warning)
    }

    @Test fun servicesUseOnlyTheirAvailableSources() = runBlocking {
        val calls = mutableListOf<SearchQueryParams>()
        val search = HistorySearch { calls += it; Page() }
        search.first("a", Service.Messenger)
        assertEquals("kept", calls.single().source)
        assertEquals("Messenger", calls.single().request.filters!!.service)
        calls.clear()
        search.first("a", Service.GoogleMessages)
        assertNull(calls.single().source)
        calls.clear()
        search.first("a", Service.Instagram)
        search.first("a", Service.GoogleVoice)
        assertTrue(calls.isEmpty())
    }

    @Test fun repeatedOrCyclingCursorStopsAndFailedPageRetainsRetryCursor() = runBlocking {
        var fail = true
        val search = HistorySearch { p -> when {
            p.source == "kept" -> Page()
            p.cursor == null -> Page(listOf(hit("first")), true, "a")
            fail -> { fail = false; throw java.io.IOException() }
            p.cursor == "a" -> Page(listOf(hit("second")), true, "b")
            else -> Page(listOf(hit("third")), true, "a")
        } }
        val first = search.first("a", null)
        val failed = search.more("a", null, first)
        assertEquals("a", failed.cursor)
        assertNotNull(failed.warning)
        val second = search.more("a", null, failed)
        assertNull(second.warning)
        val third = search.more("a", null, second)
        assertNull(third.cursor)
        assertNotNull(third.warning)
        assertEquals(3, third.hits.size)
    }

    @Test fun cancellationStopsBothSourcesAndOldQueryCannotFinish() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val stopped = java.util.concurrent.atomic.AtomicInteger()
        val search = HistorySearch {
            try { started.complete(Unit); awaitCancellation() } finally { stopped.incrementAndGet() }
        }
        val old = launch { search.first("old", null); fail("A canceled query returned results") }
        started.await()
        yield()
        old.cancelAndJoin()
        assertEquals(2, stopped.get())
    }
}
