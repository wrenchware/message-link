package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Photos the PC chose, read as its LocalAvatarRows writes them (System.Text.Json: `{"Bytes":"<Base64>"}`, or null Bytes for the service's picture). */
class AvatarRowsTest {
    private val profile = "0A1B2C"
    private fun row(json: String) = Json.parseToJsonElement(json)

    @Test
    fun aPhotoThePcChoseIsDrawnFromItsRow() {
        val id = "contact:google messages:p:dad"
        val key = AvatarRows.key(profile, id)
        val png = byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
        val view = SharedView(mapOf<String, JsonElement>(key to row("""{"Bytes":"iVBORw0KGgo="}""")), SharedKeys.profileOf("local"), null)
        // Filed under the profile: the same id under another profile is another person's row.
        assertNull(view.avatar(id))
        val mine = SharedView(mapOf(AvatarRows.key(SharedKeys.profileOf("local")!!, id) to row("""{"Bytes":"iVBORw0KGgo="}""")), SharedKeys.profileOf("local"), null)
        val photo = mine.avatar(id) as AvatarRows.Choice.Photo
        assertArrayEquals(png, mine.avatarBytes(photo.key))
        assertTrue(AvatarRows.isRowSource(photo.source))
        assertEquals(photo.key, AvatarRows.keyOfSource(photo.source))
        // A new picture is a new source, so it is drawn again.
        val other = AvatarRows.choiceOf(photo.key, row("""{"Bytes":"iVBORw0KGgoA"}""")) as AvatarRows.Choice.Photo
        assertNotEquals(photo.source, other.source)
        assertNull(view.avatarBytes("chatpref:00"))
    }

    @Test
    fun theServicesPictureAgainAndNoRow() {
        assertEquals(AvatarRows.Choice.Service, AvatarRows.choiceOf("k", row("""{"Bytes":null}""")))
        assertNull(AvatarRows.choiceOf("k", row("""{"Other":1}""")))
        assertNull(AvatarRows.bytesOf(row("""{"Bytes":"not base64!"}""")))
        // What the phone writes reads back.
        val bytes = byteArrayOf(1, 2, 3)
        assertArrayEquals(bytes, AvatarRows.bytesOf(AvatarRows.value(bytes)))
        assertEquals(AvatarRows.Choice.Service, AvatarRows.choiceOf("k", AvatarRows.value(null)))
    }
}
