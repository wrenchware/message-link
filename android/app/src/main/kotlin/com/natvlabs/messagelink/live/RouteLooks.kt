package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.RouteWait

/**
 * Whether a merged conversation's route waits on its look-back (the PC's ConversationViewModel.FindEarlierIncomingRouteAsync): a route that is only a
 * guess (MergedRoute.guessed) is not one to send by until the older pages the server holds have been looked through. Each visit of a merge looks once; until
 * it ends the route waits ([RouteWait.Looking]), and when it ends unsettled (the server's copy ran out, a read failed, no connection, a server too old)
 * the person picks in Send using ([RouteWait.Unchecked]). One cut short by the person leaving looks again when they come back ([resume]). Confined to
 * LiveInbox's thread.
 */
class RouteLooks {
    /** How a visit's look-back ended. */
    enum class Outcome { Settled, Unsettled, Interrupted }

    private class Look(val visit: Long, var outcome: Outcome? = null)

    private val looks = HashMap<String, Look>()
    private var visits = 0L

    /** A visit of [mergeId] begins looking (an opening, or a tap that brought the pages it waited for): what an earlier one ended with no longer stands. */
    fun began(mergeId: String): Long = (++visits).also { looks[mergeId] = Look(it) }

    /** The look-back of [visit] ended as [outcome]; one of an earlier visit, ending late, changes nothing. */
    fun ended(mergeId: String, visit: Long, outcome: Outcome) {
        looks[mergeId]?.takeIf { it.visit == visit }?.outcome = outcome
    }

    /** Back in front on [mergeId]: a look the person cut short by leaving begins again (its visit, for [ended]); null when there is none to resume. */
    fun resume(mergeId: String): Long? = if (looks[mergeId]?.outcome == Outcome.Interrupted) began(mergeId) else null

    /** The merge was left: its next visit's first frame waits from the start rather than show what this one ended with. */
    fun left(mergeId: String) { looks.remove(mergeId) }

    /**
     * What [route] waits on for [mergeId]: nothing unless it is only a guess older pages can change ([MergedRoute.guessed] over [wholeFrom], how far back
     * every member is read); else looking until this visit's look-back ends, and unchecked when it ended without settling or cannot run yet ([canLook]
     * false: the server not reachable). A merge no visit has looked at waits as looking: its screen's opening is what looks.
     */
    fun wait(mergeId: String, route: MergedRoute?, wholeFrom: java.time.Instant?, canLook: Boolean): RouteWait? {
        if (route == null || !route.guessed(wholeFrom)) return null
        return when (looks[mergeId]?.outcome) {
            null -> if (canLook) RouteWait.Looking else RouteWait.Unchecked
            Outcome.Settled -> null
            Outcome.Unsettled, Outcome.Interrupted -> RouteWait.Unchecked
        }
    }
}
