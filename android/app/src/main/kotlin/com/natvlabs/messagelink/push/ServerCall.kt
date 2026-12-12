package com.natvlabs.messagelink.push

import android.content.Context
import com.natvlabs.messagelink.live.InboxCache
import com.natvlabs.messagelink.live.OfflineInbox
import com.natvlabs.messagelink.live.Remembered
import com.natvlabs.messagelink.live.SavedServer
import com.natvlabs.messagelink.protocol.ClientStateParams
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.SharedKeys
import com.natvlabs.messagelink.protocol.paramsOf
import com.natvlabs.messagelink.tailnet.PhoneTailnet

/**
 * One short connection to the joined server with the app closed (a notification's Reply or Mark as read, a push's catch-up): through the phone's Tailscale
 * for a server on the tailnet, for [call], closed again. The node is held for the call ([holdingTunnel]). [kept]: the copy whose private-reading choice
 * the connection states ([openAway]), for a caller that has read one already; the kept head otherwise.
 */
internal suspend fun <T> withServer(context: Context, saved: SavedServer, kept: () -> Remembered? = { keptHead(context, saved) },
    call: suspend (Connection) -> T): T = holdingTunnel(context, saved) {
    val connection = openServer(context, saved, kept)
    // Reached: a sign of the server for its deadline (ServerWatch), as a push is.
    ServerWatch.heard(context)
    try { call(connection) } finally { connection.close() }
}

/**
 * Opens a connection to the joined server with the app closed, starting the phone's node first for one on the tailnet, already stated away ([openAway]).
 * The caller holds the node ([holdingTunnel]) and closes it.
 */
internal suspend fun openServer(context: Context, saved: SavedServer, kept: () -> Remembered? = { keptHead(context, saved) }): Connection {
    if (saved.address.tailnet) { PhoneTailnet.init(context); PhoneTailnet.start() }
    val version = runCatching { context.packageManager.getPackageInfo(context.packageName, 0).versionName }.getOrNull() ?: "0.1"
    return openAway({ saved.connect("$version-android") }, kept())
}

private fun keptHead(context: Context, saved: SavedServer): Remembered? = runCatching { InboxCache(context, saved).readHead() }.getOrNull()

/**
 * A connection made with the app closed, which tells the server this phone is away (client.state) before any other call. One that has said nothing counts
 * as in front (the server's DevicePresence), so while it is open no push would reach the phone, and a message announced again after it closes would stay
 * quiet too. It also states the private-reading choice of [kept], every service where none is known, so it never loosens the server's choice. Closed
 * again when the server does not take the statement.
 */
internal suspend fun openAway(connect: suspend () -> Connection, kept: Remembered?): Connection {
    val connection = connect()
    val inbox = kept?.let(::OfflineInbox)
    val privateReading = SharedKeys.PrivateReadingWords.filter { inbox?.readsPrivately(it) ?: true }
    try {
        connection.call(Methods.ClientState, paramsOf(ClientStateParams(presence = false, busy = false, privateReading = privateReading, linkPreviews = true)))
    } catch (e: Throwable) {
        connection.close()
        throw e
    }
    return connection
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
