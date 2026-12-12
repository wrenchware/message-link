package com.natvlabs.messagelink

/**
 * Whether one of the app's screens is in front, from MainActivity's start to its stop. The connection, marking read, a push's catch-up and Tailscale's
 * holds (TailnetHolds) go by it.
 */
object AppFront {
    @Volatile var inFront = false
}
