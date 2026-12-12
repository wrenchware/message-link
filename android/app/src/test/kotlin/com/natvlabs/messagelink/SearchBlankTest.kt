package com.natvlabs.messagelink

import com.natvlabs.messagelink.live.Timings
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class SearchBlankTest {
    private val said = mutableListOf<String>()
    private val times = Timings("search_blank", { said += it }, every = 20)
    private val blank = SearchBlank(times)

    private fun ms(value: Long) = value * 1_000_000

    // Nothing showing, nothing to end: no run is counted.
    @Test fun anEndWithNoBlankCountsNothing() {
        blank.end(ms(5), 400, seen = true)
        times.flush(400)
        assertTrue(said.isEmpty())
    }

    // A blank cut short by a newer filter goes on into the same one; it is counted once, from its first start, however it ends.
    @Test fun aBlankCutShortGoesOnAndCountsOnce() {
        blank.begin(ms(0), seen = false)
        blank.begin(ms(3), seen = false)
        blank.end(ms(10), 400, seen = false)
        times.flush(400)
        val line = said.single()
        assertTrue(line, line.startsWith("perf search_blank count=1 rows=400 "))
        assertTrue(line, line.contains("max_ms=10.0"))
        assertTrue(line, line.endsWith(" why=hidden:1/10.0"))
    }

    // Shown when the list could be seen at its start or at its end (or at a newer filter on the way); hidden otherwise, and that never carries over.
    @Test fun saysWhetherEachBlankCouldBeSeen() {
        blank.begin(ms(0), seen = true)
        blank.end(ms(4), 400, seen = false)
        blank.begin(ms(10), seen = false)
        blank.end(ms(12), 350, seen = true)
        blank.begin(ms(20), seen = false)
        blank.begin(ms(21), seen = true)
        blank.end(ms(26), 350, seen = false)
        blank.begin(ms(30), seen = false)
        blank.end(ms(40), 350, seen = false)
        times.flush(350)
        val line = said.single()
        assertTrue(line, line.startsWith("perf search_blank count=4 rows=350 "))
        assertTrue(line, line.contains("shown:3/6.0"))
        assertTrue(line, line.contains("hidden:1/10.0"))
    }

    // The query cleared, taken back to one already named, or the list down to 300 rows: each ends the blank, and it is counted.
    @Test fun aBlankEndedWithoutNewMatchesIsCounted() {
        blank.begin(ms(0), seen = true)
        blank.end(ms(7), 400, seen = true)
        blank.end(ms(9), 400, seen = true)
        times.flush(400)
        assertEquals(1, said.size)
        assertTrue(said.single(), said.single().contains("count=1 "))
        assertTrue(said.single(), said.single().endsWith(" why=shown:1/7.0"))
    }
}
