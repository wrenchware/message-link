package com.wrenchware.messages.push

import android.content.Context
import com.wrenchware.messages.live.SavedServer
import com.wrenchware.messages.protocol.Connection
import com.wrenchware.messages.tailnet.PhoneTailnet

/**
 * One short connection to the joined server with the app closed (a notification's Reply or Mark as read, a push's catch-up): through the phone's Tailscale
 * for a server on the tailnet, for [call], closed again. The node is held for the call ([holdingTunnel]).
 */
internal suspend fun <T> withServer(context: Context, saved: SavedServer, call: suspend (Connection) -> T): T = holdingTunnel(context, saved) {
    val connection = openServer(context, saved)
    // Reached: a sign of the server for its deadline (ServerWatch), as a push is.
    ServerWatch.heard(context)
    try { call(connection) } finally { connection.close() }
}

/** Opens a connection to the joined server, starting the phone's node first for one on the tailnet. The caller holds the node ([holdingTunnel]) and closes it. */
internal suspend fun openServer(context: Context, saved: SavedServer): Connection {
    if (saved.address.tailnet) { PhoneTailnet.init(context); PhoneTailnet.start() }
    val version = runCatching { context.packageManager.getPackageInfo(context.packageName, 0).versionName }.getOrNull() ?: "0.1"
    return saved.connect("$version-android")
}

/**
 * Runs [work] holding the phone's node for a server on the tailnet (TailnetHolds): the node stops once nothing holds it and the screens are away, so
 * work done with the app closed never leaves a tunnel up behind it.
 */
internal suspend fun <T> holdingTunnel(context: Context, saved: SavedServer, work: suspend () -> T): T {
    if (!saved.address.tailnet) return work()
    PhoneTailnet.init(context)
    return PhoneTailnet.holds.holding(work)
}
