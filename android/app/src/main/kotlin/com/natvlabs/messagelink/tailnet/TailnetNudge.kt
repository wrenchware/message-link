package com.natvlabs.messagelink.tailnet

import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.tailnetReason

/**
 * When to nudge the phone's node (PhoneTailnet.nudge): after [FAILURES] connections in a row that did not get through its door (the server's device not
 * found, or its port not answering, the door's answer timing out included) with the app in front, at most once every [SPACING_MS]; the caller also checks
 * that the node says it is running. A weak signal with a VPN app on can leave the node running on a path that goes nowhere. [clock] is monotonic, ms.
 */
class TailnetNudge(private val clock: () -> Long) {
    private var failures = 0
    private var last: Long? = null

    /**
     * How a connection's opening went ([failure] null when it opened). True when the node should be nudged now, if it is running ([nudged] then). The count
     * starts over each time this says so, and after a connection that opened or failed for another reason.
     */
    @Synchronized
    fun due(failure: Throwable?, inFront: Boolean): Boolean {
        // Only failures in a row with the app in front count: one from the background (Android had cut its network) says nothing of the path.
        if (failure == null || !throughDoor(failure) || !inFront) { failures = 0; return false }
        if (++failures < FAILURES) return false
        failures = 0
        return last?.let { clock() - it < SPACING_MS } != true
    }

    /** The node was nudged now. */
    @Synchronized
    fun nudged() { last = clock() }

    companion object {
        const val FAILURES = 2
        const val SPACING_MS = 120_000L

        /** A failure at the node's door: the device not found, or its port not taking the connection (DoorSocket's timeout says the same). */
        fun throughDoor(failure: Throwable) = tailnetReason(failure).let { it == TailnetUnavailable.Reason.NoConnection || it == TailnetUnavailable.Reason.NoDevice }
    }
}
