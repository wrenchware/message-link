package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CancellationException
import kotlinx.serialization.KSerializer
import kotlinx.serialization.json.JsonElement

/**
 * What the server's journal says became of a change whose answer was lost, read one way for every caller: [Done], it happened, a failure the server marks
 * done included (as the PC's ProtocolClient.Outcome reads it); [Refused], it certainly did not; [Unknown], the journal can't say.
 */
internal sealed interface Journaled {
    /** It happened. [result]: the answer it kept, null when it kept none or answered with a failure marked done. */
    class Done(val result: JsonElement?) : Journaled {
        /** [result] as [serializer] reads it; null when there is none or it can't be read. */
        fun <T> answer(serializer: KSerializer<T>): T? = result?.let { runCatching { WireJson.decodeFromJsonElement(serializer, it) }.getOrNull() }
    }
    class Refused(val message: String) : Journaled
    data object Unknown : Journaled
}

/** The one reading of the journal's word: an error the server marks done went; one it leaves uncertain, or none at all, says nothing. */
internal fun OpStatus.journaled(): Journaled = when (state) {
    OpState.Done -> Journaled.Done(result)
    OpState.Failed -> when {
        error == null -> Journaled.Unknown
        error.done -> Journaled.Done(null)
        error.uncertain -> Journaled.Unknown
        else -> Journaled.Refused(error.message)
    }
    OpState.Running, OpState.Unknown -> Journaled.Unknown
}

/**
 * The server's journal (ops.status), asked about a change whose answer was lost. Never makes or sends anything. Each caller brings its own schedule of
 * waits; [status] is null, or throws, when the journal could not be reached.
 */
internal class Journal(private val status: suspend (String) -> OpStatus?, private val sleep: suspend (Long) -> Unit) {
    /**
     * [operation] asked after each of [waits] until it says done or refused: running or not known is asked again, a failure is final. [Journaled.Unknown]
     * after the last, and as soon as [still] says nothing waits for the answer any more.
     */
    suspend fun ask(operation: String, waits: List<Long>, still: () -> Boolean = { true }): Journaled {
        for (wait in waits) {
            if (wait > 0) sleep(wait)
            if (!still()) return Journaled.Unknown
            val status = read(operation) ?: continue
            if (!still()) return Journaled.Unknown
            val said = status.journaled()
            if (said != Journaled.Unknown || status.state == OpState.Failed) return said
        }
        return Journaled.Unknown
    }

    /** The first thing the journal says of [operation], asked after each of [waits] until it can be reached; null when it never could. */
    suspend fun first(operation: String, waits: List<Long>): Journaled? {
        for (wait in waits) {
            if (wait > 0) sleep(wait)
            read(operation)?.let { return it.journaled() }
        }
        return null
    }

    private suspend fun read(operation: String): OpStatus? = try {
        status(operation)
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        null
    }
}
