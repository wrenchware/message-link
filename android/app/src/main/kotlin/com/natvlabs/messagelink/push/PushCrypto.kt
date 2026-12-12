package com.natvlabs.messagelink.push

import java.math.BigInteger
import java.nio.ByteBuffer
import java.security.KeyFactory
import java.security.PrivateKey
import java.security.interfaces.ECPublicKey
import java.security.spec.ECPoint
import java.security.spec.ECPublicKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Web Push message encryption (RFC 8291) over the aes128gcm content coding (RFC 8188), the phone's half: the server encrypts each notification to the
 * phone's P-256 key and a secret the phone made at registration, so Firebase carries only ciphertext. Plain functions over a [PrivateKey] from any provider:
 * on the phone the key lives in Android's keystore and never leaves it; the checks on the PC's JVM use a software key.
 */
object PushCrypto {
    private const val HEADER = 16 + 4 + 1

    /** A P-256 public key as the 65-byte uncompressed point (0x04 || x || y) Web Push names it by. */
    fun encode(key: ECPublicKey): ByteArray = byteArrayOf(4) + fixed(key.w.affineX) + fixed(key.w.affineY)

    /** Opens one aes128gcm message: its header names the server's one-time key; [uaPublic] is this phone's, [auth] its secret. */
    fun decrypt(message: ByteArray, uaPrivate: PrivateKey, uaPublic: ByteArray, auth: ByteArray): ByteArray {
        require(message.size > HEADER) { "too short" }
        val buffer = ByteBuffer.wrap(message)
        val salt = ByteArray(16).also { buffer.get(it) }
        val recordSize = buffer.int
        val idLength = buffer.get().toInt() and 0xff
        require(idLength == 65 && message.size > HEADER + idLength) { "the sender's key is missing" }
        val asPublic = ByteArray(idLength).also { buffer.get(it) }
        val record = ByteArray(buffer.remaining()).also { buffer.get(it) }
        // One record only: what a push holds fits in it, and a message of more is no notification this server sends.
        require(record.size <= recordSize) { "more than one record" }

        val agreement = KeyAgreement.getInstance("ECDH")
        agreement.init(uaPrivate)
        agreement.doPhase(decode(asPublic), true)
        val ecdh = agreement.generateSecret()

        val keyInfo = "WebPush: info".toByteArray() + 0 + uaPublic + asPublic
        val ikm = hmac(hmac(auth, ecdh), keyInfo + 1)
        val prk = hmac(salt, ikm)
        val cek = hmac(prk, "Content-Encoding: aes128gcm".toByteArray() + 0 + 1).copyOf(16)
        val nonce = hmac(prk, "Content-Encoding: nonce".toByteArray() + 0 + 1).copyOf(12)

        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(cek, "AES"), GCMParameterSpec(128, nonce))
        val padded = cipher.doFinal(record)
        // The last record ends in 0x02 and then nothing but zeros (RFC 8188 2): the delimiter is the last byte that is not zero.
        val end = padded.indexOfLast { it != 0.toByte() }
        require(end >= 0 && padded[end] == 2.toByte()) { "no last-record delimiter" }
        return padded.copyOf(end)
    }

    private fun decode(point: ByteArray): ECPublicKey {
        require(point.size == 65 && point[0] == 4.toByte()) { "not an uncompressed P-256 point" }
        val params = java.security.AlgorithmParameters.getInstance("EC")
            .apply { init(java.security.spec.ECGenParameterSpec("secp256r1")) }
            .getParameterSpec(java.security.spec.ECParameterSpec::class.java)
        val spec = ECPublicKeySpec(ECPoint(BigInteger(1, point.copyOfRange(1, 33)), BigInteger(1, point.copyOfRange(33, 65))), params)
        return KeyFactory.getInstance("EC").generatePublic(spec) as ECPublicKey
    }

    private fun hmac(key: ByteArray, data: ByteArray): ByteArray =
        Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(key, "HmacSHA256")) }.doFinal(data)

    private fun fixed(value: BigInteger): ByteArray {
        val bytes = value.toByteArray().let { if (it.size > 32) it.copyOfRange(it.size - 32, it.size) else it }
        return ByteArray(32 - bytes.size) + bytes
    }

    private operator fun ByteArray.plus(value: Int): ByteArray = this + byteArrayOf(value.toByte())
}
