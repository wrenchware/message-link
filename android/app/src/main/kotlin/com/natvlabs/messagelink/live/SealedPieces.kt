package com.natvlabs.messagelink.live

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import javax.crypto.Cipher

/**
 * A stream sealed in pieces of [piece] bytes, each its own AES-GCM seal bound to [bound], its place and whether it is the
 * last: for what is too large to hold whole more than once (a stand-in's files, up to 100 MB each). With one seal over the
 * whole, the cipher would hand back the file whole, and opening it would buffer all of it before its tag is checked.
 * Opening checks each piece before any of it is read; a piece missing, out of place or cut short fails it. [sealer] gives a
 * cipher ready to encrypt (its own IV), [opener] one ready to decrypt under the IV given; the AAD is added here.
 */
internal class SealedPieces(
    private val sealer: () -> Cipher, private val opener: (iv: ByteArray) -> Cipher, private val bound: ByteArray, private val piece: Int = PIECE,
) {
    /** [write]'s bytes sealed onto [out]. Every write throws on failure, so a full disk never leaves a file that fails only when opened. */
    fun seal(out: OutputStream, write: (OutputStream) -> Unit) {
        val data = DataOutputStream(out)
        val sealing = object : OutputStream() {
            val buffer = ByteArray(piece)
            var held = 0
            var index = 0
            fun seal(last: Boolean) {
                val cipher = sealer().apply { updateAAD(aad(index++, last)) }
                val sealed = cipher.doFinal(buffer, 0, held)
                data.writeBoolean(last)
                data.write(cipher.iv.size)
                data.write(cipher.iv)
                data.writeInt(sealed.size)
                data.write(sealed)
                held = 0
            }
            override fun write(b: Int) { if (held == piece) seal(false); buffer[held++] = b.toByte() }
            override fun write(b: ByteArray, off: Int, len: Int) {
                var at = off
                while (at < off + len) {
                    if (held == piece) seal(false)
                    val count = minOf(piece - held, off + len - at)
                    System.arraycopy(b, at, buffer, held, count)
                    held += count
                    at += count
                }
            }
        }
        write(sealing)
        sealing.seal(last = true)
        data.flush()
    }

    /** [read] over what [input] holds, opened a piece at a time; thrown when any of it is not as sealed, or [read] leaves some unread. */
    fun <T> open(input: InputStream, read: (InputStream) -> T): T {
        val data = DataInputStream(input)
        val opening = object : InputStream() {
            var plain = ByteArray(0)
            var at = 0
            var index = 0
            var ended = false
            // False once the last piece has been read through.
            fun next(): Boolean {
                while (at == plain.size) {
                    if (ended) return false
                    val last = when (data.readUnsignedByte()) { 0 -> false; 1 -> true; else -> throw IOException("piece") }
                    val iv = ByteArray(data.readUnsignedByte().also { if (it != IV) throw IOException("piece") }).also { data.readFully(it) }
                    val size = data.readInt()
                    if (size < 16 || size > piece + 16) throw IOException("piece")
                    val sealed = ByteArray(size).also { data.readFully(it) }
                    plain = opener(iv).apply { updateAAD(aad(index++, last)) }.doFinal(sealed)
                    at = 0
                    if (last) { ended = true; if (data.read() != -1) throw IOException("trailing") }
                }
                return true
            }
            override fun read(): Int = if (next()) plain[at++].toInt() and 0xff else -1
            override fun read(b: ByteArray, off: Int, len: Int): Int {
                if (len == 0) return 0
                if (!next()) return -1
                val count = minOf(len, plain.size - at)
                System.arraycopy(plain, at, b, off, count)
                at += count
                return count
            }
        }
        return read(opening).also { if (opening.read() != -1) throw IOException("unread") }
    }

    private fun aad(index: Int, last: Boolean) = bound + "|$index|${if (last) "last" else "more"}".toByteArray()

    companion object {
        const val PIECE = 1024 * 1024
        /** GCM's IV, as the phone's keystore makes it. */
        const val IV = 12
    }
}
