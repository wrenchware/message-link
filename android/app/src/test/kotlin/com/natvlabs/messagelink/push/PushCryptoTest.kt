package com.natvlabs.messagelink.push

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.security.KeyFactory
import java.security.spec.PKCS8EncodedKeySpec
import java.util.Base64

/**
 * The phone opens a push the server sealed (tests/MessageLink.ContractTests/Fixtures/android-push.json, written by the harness's PushCryptoChecks with the
 * server's WebPushEncryption), so what one end seals the other opens. The key in the fixture was made for that file and nothing else.
 */
class PushCryptoTest {
    @Test
    fun opensWhatTheServerSealed() {
        val path = System.getenv("MESSAGES_PUSH_FIXTURE")
        assumeTrue("MESSAGES_PUSH_FIXTURE names no fixture; run android/Test-Protocol.ps1", path != null)
        val fixture = Json.parseToJsonElement(File(path!!).readText()).jsonObject
        fun bytes(name: String) = Base64.getDecoder().decode(fixture[name]!!.jsonPrimitive.content)
        val key = KeyFactory.getInstance("EC").generatePrivate(PKCS8EncodedKeySpec(bytes("phonePrivatePkcs8")))
        val opened = PushCrypto.decrypt(bytes("sealedPush"), key, bytes("phonePublic"), bytes("auth"))
        assertEquals(fixture["plaintext"]!!.jsonPrimitive.content, String(opened, Charsets.UTF_8))
    }

    @Test
    fun namesItsKeyAsWebPushDoes() {
        val pair = java.security.KeyPairGenerator.getInstance("EC").apply { initialize(java.security.spec.ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        val point = PushCrypto.encode(pair.public as java.security.interfaces.ECPublicKey)
        assertEquals(65, point.size)
        assertArrayEquals(byteArrayOf(4), point.copyOf(1))
    }
}
