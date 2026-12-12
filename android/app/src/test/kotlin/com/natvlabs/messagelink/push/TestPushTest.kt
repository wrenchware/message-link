package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.protocol.PushMessage
import com.natvlabs.messagelink.protocol.WireJson
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class TestPushTest {
    // The server page's test push (PushHealth.SendTestAsync): kind test, its id as the message's, nothing else.
    @Test fun answersOnlyTheServersTestWithItsId() {
        val test = WireJson.decodeFromString(PushMessage.serializer(), """{"v":1,"kind":"test","chatId":"","messageId":"0123456789abcdef"}""")
        assertEquals(TestPush.Shown("0123456789abcdef"), TestPush.shownOf(test))
        // As push.testShown's params: {"id": ...}, the server's PushTestShownParams.
        assertEquals("""{"id":"0123456789abcdef"}""", paramsOf(TestPush.shownOf(test)!!).toString())
        assertNull(TestPush.shownOf(test.copy(kind = "message")))
        assertNull(TestPush.shownOf(test.copy(messageId = null)))
        assertNull(TestPush.shownOf(test.copy(messageId = " ")))
        assertNull(TestPush.shownOf(test.copy(messageId = "x".repeat(65))))
        assertEquals("push.testShown", TestPush.METHOD)
    }

    // The account signal the server sends when its pushes are turned on or its files replaced (AccountSignals.Push); the backup signal and anything odd are not it.
    @Test fun readsThePushSignalAndNothingElse() {
        assertTrue(PushSignal.changed(buildJsonObject { put("name", "push") }))
        assertFalse(PushSignal.changed(buildJsonObject { put("name", "backup"); put("value", true) }))
        assertFalse(PushSignal.changed(buildJsonObject { put("name", 1) }))
        assertFalse(PushSignal.changed(JsonPrimitive("push")))
        assertFalse(PushSignal.changed(null))
    }
}
