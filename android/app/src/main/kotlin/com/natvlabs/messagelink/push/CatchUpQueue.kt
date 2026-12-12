package com.natvlabs.messagelink.push

/**
 * What the one pending catch-up job owes, kept beside it until the newest job finishes. Each push replaces the waiting job (PushCatchUp.schedule), so a
 * read or sync hint right after a message would otherwise drop that message's read-ahead and its linger: the job takes them from here, not from
 * its own push. [chatOf] opens a sealed push to its conversation; only sealed pushes are kept, never a chat id.
 */
internal class CatchUpQueue(private val state: State, private val enqueue: (Job) -> Unit, private val chatOf: (String) -> String?) {
    interface State {
        var sequence: Long
        /** A push since the last finished job asked to run now: a later ordinary one must not replace it with deferred work. */
        var urgent: Boolean
        /** An urgent message since then: the job stays a while for what follows (PushCatchUp.LINGER_MS). */
        var linger: Boolean
        /** The message pushes since then, sealed, newest first, one per conversation. */
        var owed: List<String>
    }

    data class Job(val sealedPush: String, val sequence: Long, val urgent: Boolean, val expedite: Boolean)

    /** What the job reads ahead (newest first) and whether it lingers. */
    data class Owed(val ahead: List<String>, val linger: Boolean)

    fun schedule(sealedPush: String, urgent: Boolean, message: Boolean): Job {
        val sequence = state.sequence + 1
        val expedite = urgent || state.urgent
        state.sequence = sequence
        state.urgent = expedite
        if (message) {
            if (urgent) state.linger = true
            // One a job cannot read ahead (chatOf says none) is owed only its linger.
            val chat = chatOf(sealedPush)
            if (chat != null) state.owed = (listOf(sealedPush) + state.owed.filter { chatOf(it) != chat }).take(AHEAD)
        }
        return Job(sealedPush, sequence, urgent, expedite).also(enqueue)
    }

    fun owed(): Owed = Owed(state.owed.mapNotNull(chatOf).distinct().take(AHEAD), state.linger)

    fun latest(sequence: Long) = state.sequence == sequence

    /** A job is done: the newest one settles what was owed; one a newer push replaced leaves it for that push's job. True when it was the newest. */
    fun finished(sequence: Long): Boolean {
        if (!latest(sequence)) return false
        state.urgent = false
        state.linger = false
        state.owed = emptyList()
        return true
    }

    companion object {
        /** Conversations read ahead by one job at most. */
        const val AHEAD = 3
    }
}
