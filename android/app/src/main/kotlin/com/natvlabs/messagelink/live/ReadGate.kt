package com.natvlabs.messagelink.live

/**
 * When an automatic read may fire, one the person did not ask for by name: the conversation is open on screen with the app in front, on the visit that
 * decided it, not held by another app's link, and its copy has reached the server's newest. It owns what is open on screen, whether the app is in front,
 * each opening's visit and the hold; LiveInbox asks it before each read it makes by itself and keeps no copy of the rule. Its public markRead is a read
 * asked for by name (Mark all read) and asks only [heldBack] and [waiting]. A mistake here marks a real conversation read, so each answer is pinned by
 * ReadGateTest and LiveInboxTest.
 *
 * Changed on LiveInbox's own thread, except [hold], which the screen sets before it opens a conversation, and the visit a [stillLooking] check compares,
 * which a connection's thread asks right before a mark leaves.
 */
internal class ReadGate(
    /** The provider conversations behind what the list shows as an id: a merge's members, or the one conversation. */
    private val membersOf: (String) -> List<String>,
) {
    /** What the list shows as open on screen, in front or not; null when nothing is. */
    var visible: String? = null
        private set

    /** Whether the app is in front. */
    var foreground = true
        private set

    // Counts openings: an automatic read belongs to the visit that decided it. Left and opened again while its mark waited for a connection, the new visit
    // marks for itself once its own page is in (Google Voice marks the whole thread, so the old mark could take in what arrived since).
    @Volatile private var visit = 0L

    // A conversation another app opened (an sms: link, the dialer's Message): not read by being on screen until the person touches or types in it, as any
    // app or web page can open one. [visit] is the visit it opened, once [open] has begun it.
    private data class Hold(val id: String, val visit: Long?)
    @Volatile private var hold: Hold? = null

    /** [id] opens on screen: a new visit. A hold from another app's link lasts for the visit it opened, not for another conversation or a later visit. */
    fun open(id: String) {
        visible = id
        visit++
        hold?.let { held -> hold = if (held.id == id && held.visit == null) held.copy(visit = visit) else null }
    }

    /** [id] left the screen; true when it was the one open. */
    fun close(id: String): Boolean {
        if (visible != id) return false
        visible = null
        return true
    }

    /** The app came to the front, or went behind. */
    fun setForeground(value: Boolean) { foreground = value }

    /** [id] is about to open at another app's asking: it is not read automatically until [touched]. Set before the screen opens it. */
    fun hold(id: String) { hold = Hold(id, null) }

    /** Whether [id] is held by another app's link. */
    fun holds(id: String) = hold?.id == id

    /** The person touched or typed in [id]; true when that ended its hold. */
    fun touched(id: String): Boolean {
        if (hold?.id != id) return false
        hold = null
        return true
    }

    /** Whether [id] is the one open on screen with the app in front. */
    fun inFront(id: String) = foreground && visible == id

    /** Whether the provider conversation [chatId] is behind what is open on screen with the app in front. */
    fun onScreen(chatId: String) = foreground && visible?.let { chatId in membersOf(it) } == true

    /** What is open on screen with the app in front, as long as [wanted] still holds; null otherwise. */
    fun inFrontWhile(wanted: () -> Boolean): String? = visible?.takeIf { foreground && wanted() }

    /** Whether the person is still on the visit to [open] that is on screen now: asked again right before an automatic read leaves. */
    fun stillLooking(open: String): () -> Boolean {
        val decided = visit
        return { foreground && visible == open && visit == decided }
    }

    /** Whether opening [id] shows it read on the phone at once, before its page has come and the service is told. */
    fun readsEarly(id: String) = inFront(id) && !holds(id)

    /** Whether a read of [id] is held back by another app's link: an automatic one is; one asked for by name ([explicit]) never is. */
    fun heldBack(id: String, explicit: Boolean) = !explicit && holds(id)

    /**
     * How many of [id]'s members an automatic read waits for, as their copies have not reached the server's newest: those older than the server's
     * ([stale]), and, open on screen, those with no copy yet whose thread shows none of their messages ([unheld]). Read sooner, the service would take
     * it as read up to the list's newest line, unseen. One asked for by name ([explicit]) waits for none.
     */
    fun waiting(id: String, explicit: Boolean, stale: (String) -> Boolean, unheld: () -> List<String>): Int =
        if (explicit) 0 else (membersOf(id).filter(stale) + if (id == visible) unheld() else emptyList()).distinct().size
}
