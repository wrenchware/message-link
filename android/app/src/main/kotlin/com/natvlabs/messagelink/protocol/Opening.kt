package com.natvlabs.messagelink.protocol

/**
 * Times the app opening, for the fixed-format `open step=` lines in logcat ("Opening"): milliseconds from the process
 * starting, or from the app coming back to the front, to each step that brings new messages onto the screen. Kinds and counts only, never names or words.
 */
object Opening {
    @Volatile private var origin = System.nanoTime()
    @Volatile private var fronts = 0

    /** What the times count from: the process starting, or the app coming back to the front. */
    @Volatile var from = "start"
        private set

    /** Counts openings, so a step said once an opening is said again at the next. */
    @Volatile var count = 0
        private set

    /** The process started [agoMs] milliseconds ago (Android says when). */
    fun processStarted(agoMs: Long) {
        origin = System.nanoTime() - agoMs * 1_000_000
        from = "start"
    }

    /**
     * The app came to the front. The first time soon after the process started is that start itself; a process a push started earlier counts from
     * here, as any return does.
     */
    fun front() {
        if (fronts++ == 0 && from == "start" && ms() < START_WINDOW_MS) return
        origin = System.nanoTime()
        from = "front"
        count++
    }

    fun ms() = (System.nanoTime() - origin) / 1_000_000

    /** One line: `open step=<step> ms=<since the opening> from=<start|front>`, then [extra]. */
    fun line(step: String, extra: String = "") = "open step=$step ms=${ms()} from=$from" + if (extra.isEmpty()) "" else " $extra"

    private const val START_WINDOW_MS = 10_000L
}
