package com.wrenchware.messages.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Test
import java.security.MessageDigest

/** The keys the PC reads (ProtocolMethods.SharedState.cs) come out the same as the byte-at-a-time hex they were made with, kept or not. */
class SharedKeysTest {
    private fun formatted(bytes: ByteArray, upper: Boolean) = bytes.joinToString("") { (if (upper) "%02X" else "%02x").format(it) }

    @Test
    fun hexIsTheFormattersHex() {
        val random = java.util.Random(7)
        for (size in listOf(0, 1, 16, 32, 33)) repeat(50) {
            val bytes = ByteArray(size).also(random::nextBytes)
            assertEquals(formatted(bytes, true), Hex.upper(bytes))
            assertEquals(formatted(bytes, false), Hex.lower(bytes))
        }
    }

    @Test
    fun keysAreTheDigestsAndKeptPerProfile() {
        fun made(profile: String, category: String, id: String) =
            "$category:" + formatted(MessageDigest.getInstance("SHA-256").digest("$profile\n$id".toByteArray(Charsets.UTF_8)), true)
        val profile = SharedKeys.profileOf("sample:local-key")!!
        assertEquals(formatted(MessageDigest.getInstance("SHA-256").digest("desktop:127.0.0.1:23373\nsample:local-key".toByteArray()), true), profile)
        for (id in listOf("messenger:sam", "google-direct:maya", "é ✓ 🎂")) repeat(2) {
            assertEquals(made(profile, SharedKeys.ChatPreference, id), SharedKeys.keyOf(profile, SharedKeys.ChatPreference, id))
            assertEquals(made(profile, SharedKeys.Draft, id), SharedKeys.keyOf(profile, SharedKeys.Draft, id))
        }
        assertNotEquals(SharedKeys.keyOf(profile, SharedKeys.Draft, "messenger:sam"), SharedKeys.keyOf(profile + "\nowner:x", SharedKeys.Draft, "messenger:sam"))
        // Past what is kept, keys are still right.
        repeat(3_000) { assertEquals(made("p", SharedKeys.Snooze.category, "chat$it"), SharedKeys.keyOf("p", SharedKeys.Snooze.category, "chat$it")) }
        assertEquals(made("p", SharedKeys.Snooze.category, "chat1"), SharedKeys.keyOf("p", SharedKeys.Snooze.category, "chat1"))
    }
}
