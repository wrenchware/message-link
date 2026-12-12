package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.ServerRefused

/**
 * What a send's answer says became of it, read as the PC reads it (SendAnswer): a receipt that names its copy; accepted with none to look it up by (one
 * that can't be read, or for another conversation, or a send that went and only what followed failed); refused; or unknown. The cases both read alike are
 * in the harness's Fixtures/send-answers.json (SendReadingTest). An answer that leaves the outcome in doubt is never read as refused, since a refused send
 * can be sent again.
 */
internal data class SendReading(val kind: Kind, val receipt: SendReceipt? = null) {
    enum class Kind { Receipt, Accepted, Refused, Unknown }

    companion object {
        private const val CANCELLED = "cancelled"

        /** A receipt for a send to [chatId]: it names the copy when it is that conversation's and gives an id, and any part ids it lists are given, distinct
         * and include that id. [single]: the send is one message, so a list of more than one is not its receipt. */
        fun of(chatId: String, receipt: SendReceipt, single: Boolean = false): SendReading {
            val ids = receipt.pendingMessageIds
            val readable = receipt.chatId == chatId && receipt.pendingMessageId.isNotBlank() && when {
                ids.isNullOrEmpty() -> true
                ids.size > 1 && single -> false
                else -> ids.none { it.isBlank() } && ids.toSet().size == ids.size && receipt.pendingMessageId in ids
            }
            return if (readable) SendReading(Kind.Receipt, receipt) else SendReading(Kind.Accepted)
        }

        /** The server's refusal: done went, an uncertain one may have gone, any other did not. A cancelled call is read as the PC reads it, unknown,
         * and the server's journal is asked what became of it. */
        fun of(error: ProtocolError): SendReading = SendReading(when {
            error.done -> Kind.Accepted
            error.uncertain || error.code == CANCELLED -> Kind.Unknown
            else -> Kind.Refused
        })

        /** A send that threw, or null for a failure that is not the server's answer (the caller's own: no connection in time, a send not kept). */
        fun of(failure: Throwable): SendReading? = when (failure) {
            is ServerRefused -> of(failure.error)
            is OutcomeUnknown -> SendReading(Kind.Unknown)
            // It went (the server answered), and only its receipt could not be read.
            is kotlinx.serialization.SerializationException -> SendReading(Kind.Accepted)
            else -> null
        }
    }
}
