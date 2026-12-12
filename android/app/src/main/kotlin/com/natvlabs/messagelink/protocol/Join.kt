package com.natvlabs.messagelink.protocol

import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.withTimeout
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * What a phone that asked to join and was let in keeps: its id, its token, and the server's certificate as it saw it, which it pins from now on. [node] is the
 * stable node id of the tailnet device that answered (the server whose code its owner matched), which it connects to from now on; null for a server reached
 * directly.
 */
class JoinedDevice(val deviceId: String, val token: ByteArray, val pin: ByteArray, val node: String? = null)

/** Why a request to join ended without a device. */
sealed class JoinFailure(message: String) : Exception(message) {
    /** The server's owner turned it away. */
    class Declined : JoinFailure("The server's owner declined the request.")
    /** Nobody answered in time. */
    class Expired : JoinFailure("Nobody answered the request in time.")
    /** No finish code that gives the server's proof was typed in [NetworkJoin.FINISH_TRIES] tries: a mistyped code, or something that is not the server. */
    class FinishMismatch : JoinFailure("No finish code that matches the server's was typed.")
    /** The server's nonce was not the one it committed to: something between this phone and the server chose it. Nothing was kept. */
    class Untrusted : JoinFailure("The server's answer could not be trusted.")
    /**
     * The server takes no requests: [notHome] it takes them only from its home network (or its tailnet), [noApprover] nobody could approve one yet
     * (a first device pairs with the printed code), otherwise it is older than protocol 22.
     */
    class NotOffered(val notHome: Boolean = false, val noApprover: Boolean = false) : JoinFailure("The server does not take requests to join.")
    /** The server let the phone in but could not add it (its device list full, or its file not saved). */
    class Failed : JoinFailure("The server could not add this phone.")
    /** It holds as many requests as it takes, or this address asked too recently. */
    class Paced : JoinFailure("The server asked to wait before asking again.")
}

/**
 * The short code both ends work out and the server's owner matches (JoinMatch.cs), and the finish code's proof. The code covers the certificate the phone saw,
 * both nonces and the request's id: a party in between shows the phone its own certificate, which gives another code; the server's commitment to its
 * nonce, fixed before the phone's is known, keeps anyone from choosing nonces until two codes agree.
 */
object JoinMatch {
    const val ALPHABET = "23456789ABCDEFGHJKMNPQRSTUVWXYZ"
    const val NONCE_LENGTH = 16

    fun code(certificate: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray, requestId: String): String {
        val digest = sha256("messages-join-v1|${hex(certificate)}|${hex(clientNonce)}|${hex(serverNonce)}|$requestId".toByteArray())
        var value = java.nio.ByteBuffer.wrap(digest, 0, 8).long.toULong()
        val chars = CharArray(6)
        for (i in chars.indices) {
            chars[i] = ALPHABET[(value % ALPHABET.length.toULong()).toInt()]
            value /= ALPHABET.length.toULong()
        }
        return String(chars, 0, 3) + "-" + String(chars, 3, 3)
    }

    fun commit(nonce: ByteArray): String = hex(sha256(nonce))

    fun finishProof(finishCode: String, certificate: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray, requestId: String): String {
        val mac = Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(normal(finishCode).toByteArray(), "HmacSHA256")) }
        return hex(mac.doFinal("messages-join-finish-v1|${hex(certificate)}|${hex(clientNonce)}|${hex(serverNonce)}|$requestId".toByteArray()))
    }

    /** Whether the typed code gives the server's proof, compared in fixed time. Case, spaces and dashes in what was typed do not matter. */
    fun finishMatches(typed: String?, proof: String?, certificate: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray, requestId: String): Boolean {
        if (normal(typed).length != 6 || proof == null || proof.length != 64 || !proof.all { it.isHex() }) return false
        return MessageDigest.isEqual(finishProof(typed!!, certificate, clientNonce, serverNonce, requestId).toByteArray(), proof.lowercase().toByteArray())
    }

    fun parseNonce(text: String?): ByteArray? =
        text?.takeIf { it.length == NONCE_LENGTH * 2 && it.all { c -> c.isHex() } }?.chunked(2)?.map { it.toInt(16).toByte() }?.toByteArray()

    private fun normal(code: String?) = (code ?: "").filter { it.isLetterOrDigit() && it.code < 128 }.uppercase()
    private fun Char.isHex() = this in '0'..'9' || this in 'a'..'f' || this in 'A'..'F'
    private fun sha256(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes)
}

fun hex(bytes: ByteArray): String = Hex.lower(bytes)

fun unhex(text: String): ByteArray? = text.filter { it != ':' && it != ' ' }.takeIf { it.length % 2 == 0 }
    ?.chunked(2)?.map { it.toIntOrNull(16)?.toByte() ?: return null }?.toByteArray()

/** Why joining with a server's code ([CodePairing]) ended without a device. */
sealed class PairFailure(message: String) : Exception(message) {
    /** The server turned the pairing code away: used already, past its ten minutes, or replaced by a newer one. */
    class CodeRefused : PairFailure("The server did not accept the pairing code.")
    /** Codes were tried too recently; the code is not spent, and a try in a moment may work. */
    class Paced : PairFailure("The server asked to wait before trying the code again.")
    /** The server took the code but could not add the phone (its device list full, or its file not saved). */
    class Full : PairFailure("The server could not add this phone.")
}

/**
 * Joining with the code a server's "Add a phone" shows: its certificate's fingerprint is pinned before anything is sent, and its one-time pairing code
 * is traded for the device's token (NetworkEndpoint.ClaimAsync, the PC's pairing with a code): nobody types or matches anything, as the code was read off the
 * server's own page. A certificate other than the pinned one ends the TLS handshake before the code is written ([OpenFailure.WrongCertificate]).
 */
object CodePairing {
    /** Pairs with [address] as [deviceName]; [keep] keeps the device before this returns. Throws [PairFailure], [OpenFailure] or [ConnectionLost]. */
    suspend fun pair(address: ServerAddress, pin: ByteArray, code: String, deviceName: String, app: String, keep: suspend (JoinedDevice) -> Unit): JoinedDevice {
        val connection = try {
            Connection.open(address, pin, Admission.Pair(code), app)
        } catch (e: OpenFailure.Refused) {
            throw when (e.status) {
                401 -> PairFailure.CodeRefused()
                429 -> PairFailure.Paced()
                else -> e
            }
        }
        try {
            val claimed = try {
                withTimeout(Connection.OPEN_SECONDS * 1000) {
                    connection.call(Methods.PairClaim, paramsOf(PairClaimParams(code, deviceName)), PairClaimed.serializer())
                }
            } catch (e: TimeoutCancellationException) { throw ConnectionLost("The server did not answer in time.") }
            catch (e: ServerRefused) {
                // The door already checked the code: a refusal now is a full device list (PairingSession), or a code that no longer matched.
                throw if (e.error.code == ErrorCodes.Forbidden && e.error.message.contains("pairing code", ignoreCase = true)) PairFailure.CodeRefused() else PairFailure.Full()
            }
            val token = Tokens.decode(claimed.token)
            if (token == null || claimed.deviceId.isEmpty()) throw PairFailure.Full()
            val joined = JoinedDevice(claimed.deviceId, token, pin.copyOf(), connection.node)
            keep(joined)
            return joined
        } finally {
            connection.close()
        }
    }
}

/** Asking a server to join with nothing but its address (protocol 21, the finish code from 22): NetworkEndpoint.JoinAsync, on the phone. */
object NetworkJoin {
    /** A slip of the finger, not a way to guess. */
    const val FINISH_TRIES = 3

    /**
     * Asks to join [address] as [deviceName]: [showCode] is given the code to show once both nonces are known, and the call then waits for the server's
     * owner. Once approved, [finishCode] is asked for the code the server's page shows (its argument says whether the last one typed did not match; null gives up)
     * until one gives the server's proof. [keep] keeps the device before the server is told so; a phone that does not say so is removed again.
     * Throws [JoinFailure], [OpenFailure] or [ConnectionLost]. Cancelling withdraws the request.
     */
    suspend fun join(
        address: ServerAddress, deviceName: String, app: String, showCode: (String) -> Unit,
        finishCode: suspend (again: Boolean) -> String?, keep: suspend (JoinedDevice) -> Unit,
    ): JoinedDevice {
        val connection = try {
            Connection.open(address, null, Admission.Join, app, minProtocol = MIN_PROTOCOL)
        } catch (e: OpenFailure.Refused) {
            throw when (e.status) {
                403 -> JoinFailure.NotOffered(notHome = true)
                409 -> JoinFailure.NotOffered(noApprover = true)
                429 -> JoinFailure.Paced()
                // An older server reads a connection with no token and no code as one without a token.
                else -> JoinFailure.NotOffered()
            }
        } catch (e: OpenFailure.TooOld) {
            // Not one that cannot prove its owner's approval: something that is not the server would say it is older to skip the proof.
            throw JoinFailure.NotOffered()
        }
        try {
            val seen = connection.certificate
            val started = steps { connection.call(Methods.JoinStart, paramsOf(PairJoinParams(deviceName)), PairJoinStarted.serializer()) }
            val mine = ByteArray(JoinMatch.NONCE_LENGTH).also { SecureRandom().nextBytes(it) }
            val theirs = steps { connection.call(Methods.JoinNonce, paramsOf(PairJoinNonceParams(started.requestId, hex(mine))), PairJoinNonce.serializer()) }
            // The server's nonce must be the one it committed to before it knew this one.
            val committed = JoinMatch.parseNonce(theirs.serverNonce)
            if (committed == null || !MessageDigest.isEqual(JoinMatch.commit(committed).toByteArray(), started.commitment.lowercase().toByteArray())) throw JoinFailure.Untrusted()
            showCode(JoinMatch.code(seen, mine, committed, started.requestId))
            // The server ends the request at its own time; this only keeps a server that went quiet from holding the phone for ever.
            val approved = try {
                withTimeout((theirs.expiresSeconds.coerceAtLeast(0) + 30) * 1000L) {
                    connection.call(Methods.JoinWait, paramsOf(PairJoinRequestParams(started.requestId)), PairJoinApproved.serializer())
                }
            } catch (e: TimeoutCancellationException) { throw JoinFailure.Expired() }
            // Approved, says the server: its proof must come from the finish code the server's page shows, typed here, before anything is asked for or kept.
            try {
                withTimeout(approved.finishSeconds.coerceAtLeast(0) * 1000L) {
                    var tries = 0
                    while (true) {
                        if (tries == FINISH_TRIES) throw JoinFailure.FinishMismatch()
                        val typed = finishCode(tries > 0) ?: throw JoinFailure.FinishMismatch()
                        if (JoinMatch.finishMatches(typed, approved.proof, seen, mine, committed, started.requestId)) break
                        tries++
                    }
                }
            } catch (e: TimeoutCancellationException) { throw JoinFailure.FinishMismatch() }
            val claimed = steps { connection.call(Methods.JoinFinish, paramsOf(PairJoinRequestParams(started.requestId)), PairClaimed.serializer()) }
            val token = Tokens.decode(claimed.token)
            if (token == null || claimed.deviceId.isEmpty()) throw JoinFailure.Failed()
            val joined = JoinedDevice(claimed.deviceId, token, seen, connection.node)
            // Kept first, then said: a phone that could not keep its key says nothing, and the server removes it again.
            keep(joined)
            steps { connection.call(Methods.JoinAck, paramsOf(PairJoinRequestParams(started.requestId))) }
            return joined
        } catch (e: ServerRefused) {
            throw when (e.error.word()) {
                "join_declined" -> JoinFailure.Declined()
                "join_expired" -> JoinFailure.Expired()
                else -> JoinFailure.Failed()
            }
        } finally {
            connection.close()
        }
    }

    // The steps around the wait take a server moments: one that does not answer them in time is a connection that failed, not a request that ran out.
    private suspend fun <T> steps(block: suspend () -> T): T = try {
        withTimeout(Connection.OPEN_SECONDS * 1000) { block() }
    } catch (e: TimeoutCancellationException) { throw ConnectionLost("The server did not answer in time.") }
}
