package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.serialization.Serializable
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Test

class KeptShapeTest {
    @Serializable private data class Before(val words: String = "")
    @Serializable private data class After(val words: String = "", val button: String? = null)

    // A copy written before a field existed is read whole again: asked only what changed, it would never gain the field (a card's button, say).
    @Test fun aCopyFromBeforeAFieldIsReadAgain() {
        val old = WireJson.decodeFromString(KeptConversation.serializer(), """{"messages":[],"revision":"epoch.7"}""")
        assertEquals(0, old.shape)
        assertNull(old.current().revision)
    }

    @Test fun aCopyInTheSameShapeKeepsItsRevision() {
        val copy = KeptConversation(emptyList(), revision = "epoch.7", shape = keptShape)
        assertEquals("epoch.7", copy.current().revision)
        val back = WireJson.decodeFromString(KeptConversation.serializer(), WireJson.encodeToString(KeptConversation.serializer(), copy))
        assertEquals("epoch.7", back.current().revision)
    }

    @Test fun aNewFieldChangesTheShape() {
        assertNotEquals(shapeOf(Before.serializer().descriptor), shapeOf(After.serializer().descriptor))
        assertEquals(shapeOf(After.serializer().descriptor), shapeOf(After.serializer().descriptor))
    }

    @Serializable @kotlinx.serialization.SerialName("Copy") private data class Plain(val words: String = "")
    @Serializable @kotlinx.serialization.SerialName("Copy") private data class WithOwn(val words: String = "", @KeptHere val ahead: List<String> = emptyList())

    // A field the phone keeps of its own (KeptConversation.ahead) is no reason to read every kept copy whole again.
    @Test fun aFieldKeptHereLeavesTheShape() {
        assertEquals(shapeOf(Plain.serializer().descriptor), shapeOf(WithOwn.serializer().descriptor))
    }

    @Test fun theShapeReachesTheFieldsOfAKeptMessage() {
        val withoutMessages = shapeOf(Before.serializer().descriptor)
        assertNotEquals(withoutMessages, keptShape)
        assertEquals(keptShape, shapeOf(KeptConversation.serializer().descriptor))
    }
}
