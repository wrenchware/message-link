package com.natvlabs.messagelink.live

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.spec.GCMParameterSpec

/** A stand-in's files sealed a piece at a time (SealedPieces), under a plain AES key as the phone's keystore key stands in for here. */
class SealedPiecesTest {
    private val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
    private fun pieces(bound: String = "stand-in-files|op-1", piece: Int = 64) = SealedPieces(
        sealer = { Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key) } },
        opener = { iv -> Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, iv)) } },
        bound = bound.toByteArray(), piece = piece,
    )

    private fun sealed(plain: ByteArray, with: SealedPieces = pieces()) = ByteArrayOutputStream().also { out -> with.seal(out) { it.write(plain) } }.toByteArray()
    private fun opened(bytes: ByteArray, with: SealedPieces = pieces()) = with.open(ByteArrayInputStream(bytes)) { it.readBytes() }
    private fun fails(what: String, open: () -> Unit) = assertTrue(what, runCatching { open() }.isFailure)

    @Test
    fun whatIsSealedOpensTheSameAtEverySize() {
        for (size in listOf(0, 1, 63, 64, 65, 128, 1000)) {
            val plain = ByteArray(size) { (it * 7).toByte() }
            assertArrayEquals("size $size", plain, opened(sealed(plain)))
        }
    }

    /** Written a byte at a time and in one piece, the same bytes come back. */
    @Test
    fun smallWritesAndLargeOnesMeet() {
        val plain = ByteArray(200) { it.toByte() }
        val bytes = ByteArrayOutputStream().also { out -> pieces().seal(out) { s -> plain.take(10).forEach { s.write(it.toInt()) }; s.write(plain, 10, 190) } }.toByteArray()
        assertArrayEquals(plain, opened(bytes))
    }

    @Test
    fun anythingNotAsSealedFails() {
        val plain = ByteArray(200) { it.toByte() }
        val bytes = sealed(plain)
        fails("a byte changed") { opened(bytes.copyOf().also { it[it.size / 2] = (it[it.size / 2] + 1).toByte() }) }
        fails("the last piece cut off") { opened(bytes.copyOf(bytes.size - 20)) }
        fails("something after the last piece") { opened(bytes + byteArrayOf(0)) }
        fails("another stand-in's") { opened(bytes, pieces("stand-in-files|op-2")) }
        // The first piece's whole record dropped: the next is out of place.
        val record = 1 + 1 + 12 + 4 + 64 + 16
        fails("a piece dropped") { opened(bytes.copyOfRange(record, bytes.size)) }
        fails("read left unfinished") { pieces().open(ByteArrayInputStream(bytes)) { it.read() } }
        // The last of the four pieces 200 bytes make starts after three whole records.
        fails("the last piece's flag not 0 or 1") { opened(bytes.copyOf().also { it[3 * record] = 0xff.toByte() }) }
        fails("an IV of another length") { opened(bytes.copyOf().also { it[1] = 13 }) }
    }
}
