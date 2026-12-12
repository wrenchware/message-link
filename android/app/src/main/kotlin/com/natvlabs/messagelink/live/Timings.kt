package com.natvlabs.messagelink.live

/**
 * How long one kind of work takes, said as one fixed-format line for every [every] times it runs (counts and milliseconds only, never names or words):
 * `perf <name> count= rows= p50_ms= p95_ms= max_ms=`, [rows] being how many conversations the last one handled. Runs
 * added with a reason ([add]'s why) end it with ` why=<why>:<count>/<max_ms>,...`, the most frequent first: one line says
 * what the runs were for, where a line each would be thousands a day. Safe from any thread.
 */
class Timings(private val name: String, private val say: (String) -> Unit, private val every: Int = 40) {
    private val samples = LongArray(every)
    private var taken = 0
    // Each reason's runs since the last line: how many, and the longest (nanoseconds).
    private val whys = HashMap<String, LongArray>()

    /** One run that took [nanos] over [rows] conversations. */
    fun add(nanos: Long, rows: Int) = add(nanos, rows, null)

    /** One run that took [nanos] over [rows] conversations, done for [why] (a short fixed word). */
    fun add(nanos: Long, rows: Int, why: String?) {
        val line = synchronized(samples) {
            samples[taken++] = nanos
            if (why != null) whys.getOrPut(why) { LongArray(2) }.let { it[0]++; if (nanos > it[1]) it[1] = nanos }
            if (taken < every) return
            take(rows)
        }
        say(line)
    }

    /** Says what has been gathered since the last line, if anything: the app is leaving the screen, and may not run again soon. */
    fun flush(rows: Int) {
        val line = synchronized(samples) { if (taken == 0) return else take(rows) }
        say(line)
    }

    /** Runs [work] and adds its time. */
    inline fun <T> time(rows: () -> Int, work: () -> T): T {
        val began = System.nanoTime()
        val result = work()
        add(System.nanoTime() - began, rows())
        return result
    }

    private fun take(rows: Int): String {
        val count = taken
        val sorted = samples.copyOf(count).also { it.sort() }
        taken = 0
        val reasons = if (whys.isEmpty()) "" else " why=" + whys.entries.sortedWith(compareByDescending<Map.Entry<String, LongArray>> { it.value[0] }.thenBy { it.key })
            .joinToString(",") { "${it.key}:${it.value[0]}/${ms(it.value[1])}" }
        whys.clear()
        return "perf $name count=$count rows=$rows p50_ms=${ms(sorted[count / 2])} p95_ms=${ms(sorted[(count * 95 + 99) / 100 - 1])} max_ms=${ms(sorted[count - 1])}$reasons"
    }

    private fun ms(nanos: Long): String {
        val tenths = nanos / 100_000
        return "${tenths / 10}.${tenths % 10}"
    }
}
