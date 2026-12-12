package com.natvlabs.messagelink.live

/**
 * The service's own summary line, which a row (and a conversation not read yet) shows under an id of its own until the conversation's messages are held: the
 * server names Google's and Messenger's "…preview:<chat>" and Instagram's "<chat>:preview", or "<chat>:preview:<message>" for the message it was drawn with. The diary asks, to tell a stand-in from a real message, and a
 * conversation behind the server never draws one as a message (LiveInbox.behindRow).
 */
object StandIns {
    fun isStandIn(id: String?) = id != null && (id.contains("preview:") || id.endsWith(":preview"))
}
