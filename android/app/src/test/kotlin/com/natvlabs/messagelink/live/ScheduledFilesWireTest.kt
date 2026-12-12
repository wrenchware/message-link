package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.RowJson
import com.natvlabs.messagelink.protocol.ScheduledCreateParams
import com.natvlabs.messagelink.protocol.ScheduledText
import com.natvlabs.messagelink.protocol.ScheduledUpload
import com.natvlabs.messagelink.protocol.UploadRef
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test
import java.time.Instant

/** Send later's files (protocol 37) as the server's records spell them: the create's camelCase params, the row's PascalCase (.NET's defaults), the edit's answer. */
class ScheduledFilesWireTest {
    @Test
    fun aCreateNamesItsUploadsAndWordsAloneNameNone() {
        val upload = UploadRef("upload-1", "garden.png", "image/png", 10)
        val withFiles = WireJson.encodeToJsonElement(ScheduledCreateParams.serializer(),
            ScheduledCreateParams("op", "chat", "", Instant.EPOCH, files = listOf(ScheduledUpload(upload, 640, 480)))).jsonObject
        val file = withFiles.getValue("files").jsonArray.single().jsonObject
        assertEquals("upload-1", file.getValue("upload").jsonObject.getValue("uploadId").jsonPrimitive.content)
        assertEquals("640", file.getValue("width").jsonPrimitive.content)
        // Words alone are the create they always were: no files member at all.
        assertFalse("files" in WireJson.encodeToJsonElement(ScheduledCreateParams.serializer(), ScheduledCreateParams("op", "chat", "Hi", Instant.EPOCH)).jsonObject)
    }

    @Test
    fun aRowPartlySentDrawsWhatIsLeft() {
        val row = RowJson.decodeFromString(ScheduledRow.serializer(), """
            {"Id":"host:scheduled:op","ChatId":"chat","Text":"Hi","Due":"2026-11-30T20:00:00+00:00","State":"notSent","Reason":"refused","Attempt":1,
             "Files":[{"Name":"a.png","MimeType":"image/png","Length":10,"IsVoiceNote":false,"Width":4,"Height":3},
                      {"Name":"b.m4a","MimeType":"audio/mp4","Length":20,"IsVoiceNote":true,"DurationSeconds":2.5}],
             "SentFiles":1,"TextSent":true}
        """.trimIndent())
        assertEquals(listOf(1), row.filesLeft.map { it.first })
        assertEquals(2.5, row.filesLeft.single().second.durationSeconds!!, 0.0)
        assertEquals("", row.textLeft)
        assertEquals(com.natvlabs.messagelink.model.Scheduled.NotSentRefused, row.status)
        // A row of words alone, as an older server writes it, has nothing more to go.
        val words = RowJson.decodeFromString(ScheduledRow.serializer(), """{"Id":"x","ChatId":"chat","Text":"Hi","Due":"2026-11-30T20:00:00+00:00","State":"waiting","Reason":"none"}""")
        assertEquals(emptyList<Pair<Int, Any>>(), words.filesLeft)
        assertEquals("Hi", words.textLeft)
    }

    @Test
    fun anEditSaysWhichFilesItTookBack() {
        val text = WireJson.decodeFromString(ScheduledText.serializer(), """
            {"chatId":"chat","text":"Hi","due":"2026-11-30T20:00:00+00:00","files":[{"place":1,"file":{"name":"b.png","mimeType":"image/png","length":20,"width":4,"height":3}}]}
        """.trimIndent())
        assertEquals(1, text.files.single().place)
        assertEquals("b.png", text.files.single().file.name)
        assertEquals(4, text.files.single().file.width)
    }
}
