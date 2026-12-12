package com.natvlabs.messagelink.live

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files

/**
 * A received file is handed to other apps under its sender's name, cleaned as the PC cleans a name it suggests for a save: the rows in
 * tests/MessageLink.ContractTests/Fixtures/received-file-names.json, which the harness's UntrustedContentChecks holds the PC to.
 */
class ReceivedNamesTest {
    @Test
    fun namesFilesAsThePcDoes() {
        // Gradle runs unit tests from the module's folder (android/app).
        val fixture = File("../../tests/MessageLink.ContractTests/Fixtures/received-file-names.json")
        assertTrue("the shared file names fixture is missing", fixture.isFile)
        val rows = Json.parseToJsonElement(fixture.readText()).jsonObject["rows"]!!.jsonArray
        assertTrue(rows.size > 60)
        rows.forEachIndexed { index, element ->
            val row = element.jsonObject
            val name = row["name"]!!.jsonPrimitive.contentOrNull
            val mime = row["mime"]!!.jsonPrimitive.contentOrNull
            // Row numbers only in what a failure says.
            assertEquals("row $index saved", row["saved"]!!.jsonPrimitive.content, ReceivedNames.saved(name, mime))
            assertEquals("row $index shown", row["shown"]!!.jsonPrimitive.content, ReceivedNames.shown(name, mime))
        }
    }

    @Test
    fun holdsThePcsFileTypes() {
        // The PC's FileTypes, which the harness writes (FileTypeChecks): the same endings and saved types, in the same order.
        val fixture = File("../../tests/MessageLink.ContractTests/Fixtures/file-types.json")
        assertTrue("the file types fixture is missing", fixture.isFile)
        val rows = Json.parseToJsonElement(fixture.readText()).jsonObject["rows"]!!.jsonArray.map { element ->
            val row = element.jsonObject
            row["endings"]!!.jsonArray.map { it.jsonPrimitive.content } to row["saved"]!!.jsonArray.map { it.jsonPrimitive.content }
        }
        assertEquals(rows, ReceivedNames.ROWS)
        // The endings Windows runs (AttachmentLabel on the PC), in the same fixture.
        val runnable = Json.parseToJsonElement(fixture.readText()).jsonObject["runnable"]!!.jsonArray.map { it.jsonPrimitive.content }
        assertTrue(runnable.size > 30)
        assertEquals(runnable.toSet(), ReceivedNames.RUNNABLE)
        // A row saved for no type is a kind Windows runs, so the MimeTypeMap can't name its ending either.
        for (ending in ReceivedNames.ROWS.filter { it.second.isEmpty() }.flatMap { it.first }) assertTrue(".$ending", ending in ReceivedNames.RUNNABLE)
        // A kind Windows runs is never given its ending, and a file with that ending opens by what the phone knows of it.
        assertEquals("statement", ReceivedNames.saved("statement", "application/java-archive"))
        // Not even when the phone's own MimeTypeMap names it, for any ending Windows runs.
        for (ending in runnable) {
            assertEquals(".$ending", "statement", ReceivedNames.saved("statement", "application/x-msdownload") { ending })
            assertEquals(".$ending", "statement", ReceivedNames.saved("statement", "application/x-msdownload") { ending.uppercase() })
            assertEquals(".$ending", "Attachment", ReceivedNames.saved(null, "application/x-msdownload") { ending })
        }
        assertEquals("audio/flac", ReceivedNames.viewType("application/octet-stream", "Attachment.flac"))
        assertEquals("image/jpeg", ReceivedNames.viewType(null, "IMG_1.JFIF"))
    }

    @Test
    fun aGenericTypeNeverNamesBin() {
        // The phone's MimeTypeMap names "bin" for application/octet-stream; that is no ending.
        assertEquals("notes", ReceivedNames.saved("notes", "application/octet-stream") { "bin" })
        assertEquals("Attachment", ReceivedNames.saved("3f2a9c1e8b7d4e6fa0c1d2e3f4a5b6c7", "application/octet-stream") { "bin" })
        // A type only the phone knows still names one, when the name has none.
        assertEquals("drawing.svg", ReceivedNames.saved("drawing", "image/svg+xml") { if (it == "image/svg+xml") "svg" else null })
        assertEquals("drawing.png", ReceivedNames.saved("drawing.png", "image/svg+xml") { "svg" })
    }

    @Test
    fun opensAGenericFileByItsEnding() {
        assertEquals("application/zip", ReceivedNames.viewType("application/octet-stream", "Attachment.zip"))
        assertEquals("application/pdf", ReceivedNames.viewType(null, "Lease.PDF"))
        assertEquals("text/x-vcard", ReceivedNames.viewType("application/octet-stream", "Alex Morgan.vcf"))
        assertEquals("application/x-thing", ReceivedNames.viewType("application/octet-stream", "a.thing") { if (it == "thing") "application/x-thing" else null })
        assertEquals("application/octet-stream", ReceivedNames.viewType("application/octet-stream", "notes"))
        assertEquals(null, ReceivedNames.viewType(null, "notes"))
        // A declared type that says something is kept.
        assertEquals("application/zip", ReceivedNames.viewType("application/zip; name=x", "Attachment"))
        assertEquals("image/png", ReceivedNames.viewType("image/png", "photo.jpg"))
    }

    @Test
    fun aLongNameFitsAFileName() {
        // Not "A" over and over: that is hexadecimal, so an identifier.
        val long = "Long".repeat(75) + ".pdf"
        assertEquals("Long".repeat(25) + ".pdf", ReceivedNames.saved(long, null))
        assertEquals("Attachment.pdf", ReceivedNames.saved("A".repeat(300) + ".pdf", null))
        // Wide characters are cut to what a file name holds, never through a pair.
        val wide = ReceivedNames.saved(String(Character.toChars(0x1F600)).repeat(90) + ".zip", null)
        assertTrue(wide.endsWith(".zip") && wide.toByteArray().size <= 200 && !wide.dropLast(4).last().isHighSurrogate())
    }

    @Test
    fun trimKeepsTheLimitAndRemovesEmptyFolders() {
        val folder = Files.createTempDirectory("media").toFile()
        try {
            File(folder, "0123abcd.bin").writeBytes(ByteArray(10))
            val old = File(File(folder, "aa").apply { mkdirs() }, "Old.zip").apply { writeBytes(ByteArray(60)); setLastModified(1_000_000) }
            val new = File(File(folder, "bb").apply { mkdirs() }, "New.pdf").apply { writeBytes(ByteArray(60)); setLastModified(2_000_000) }
            MediaFiles.trim(folder, 100)
            assertFalse("a file from the earlier layout stayed", File(folder, "0123abcd.bin").exists())
            assertFalse(old.exists())
            assertFalse("an emptied folder stayed", File(folder, "aa").exists())
            assertTrue(new.exists())
        } finally {
            folder.deleteRecursively()
        }
    }
}
