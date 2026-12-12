package com.natvlabs.messagelink.contacts

import android.provider.ContactsContract.CommonDataKinds.Email
import android.provider.ContactsContract.CommonDataKinds.Organization
import android.provider.ContactsContract.CommonDataKinds.Phone
import android.provider.ContactsContract.CommonDataKinds.Photo
import android.provider.ContactsContract.CommonDataKinds.StructuredName
import android.provider.ContactsContract.CommonDataKinds.StructuredPostal
import android.provider.ContactsContract.CommonDataKinds.Website
import com.natvlabs.messagelink.contacts.SharedContact.Row
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

// A contact shared from the phone, written as a vCard 3.0 from the rows the picker or the provider hands over: every field once, escaped and folded as
// the format wants, and nothing the rows did not hold.
class SharedContactTest {
    private fun card(vararg lines: String) = lines.joinToString("") { "$it\r\n" }

    @Test
    fun aContactIsWrittenFieldByField() {
        val rows = listOf(
            Row(StructuredName.CONTENT_ITEM_TYPE, mapOf(1 to "Dr. Jane Q Doe", 2 to "Jane", 3 to "Doe", 4 to "Dr.", 5 to "Q")),
            Row(Phone.CONTENT_ITEM_TYPE, mapOf(1 to "+1 312-555-0199", 2 to "${Phone.TYPE_MOBILE}")),
            // The same number from a second account on the phone goes once.
            Row(Phone.CONTENT_ITEM_TYPE, mapOf(1 to "+13125550199", 2 to "${Phone.TYPE_MOBILE}")),
            Row(Phone.CONTENT_ITEM_TYPE, mapOf(1 to "(312) 555-0142", 2 to "${Phone.TYPE_WORK}")),
            Row(Email.CONTENT_ITEM_TYPE, mapOf(1 to "jane@example.com", 2 to "${Email.TYPE_HOME}")),
            Row(Organization.CONTENT_ITEM_TYPE, mapOf(1 to "Example Clinic", 4 to "Nurse")),
            Row(StructuredPostal.CONTENT_ITEM_TYPE, mapOf(1 to "1 Main St\nSpringfield", 2 to "${StructuredPostal.TYPE_HOME}", 4 to "1 Main St", 7 to "Springfield", 9 to "62701")),
            Row(Website.CONTENT_ITEM_TYPE, mapOf(1 to "example.com")),
        )
        assertEquals(card(
            "BEGIN:VCARD", "VERSION:3.0",
            "N:Doe;Jane;Q;Dr.;", "FN:Dr. Jane Q Doe",
            "TEL;TYPE=CELL:+1 312-555-0199", "TEL;TYPE=WORK:(312) 555-0142",
            "EMAIL;TYPE=INTERNET,HOME:jane@example.com",
            "ORG:Example Clinic", "TITLE:Nurse",
            "ADR;TYPE=HOME:;;1 Main St;Springfield;;62701;",
            "URL:example.com",
            "END:VCARD",
        ), SharedContact.vCard("Dr. Jane Q Doe", rows))
    }

    @Test
    fun valuesAreEscaped() {
        val rows = listOf(
            Row(Organization.CONTENT_ITEM_TYPE, mapOf(1 to "Smith, Jones; Partners")),
            // An address held only as written goes in the street's place, its line breaks kept as \n.
            Row(StructuredPostal.CONTENT_ITEM_TYPE, mapOf(1 to "1 Main St\nSpringfield")),
        )
        val written = SharedContact.vCard("Back\\slash", rows)
        assertTrue(written.contains("\r\nN:Back\\\\slash;;;;\r\nFN:Back\\\\slash\r\n"))
        assertTrue(written.contains("\r\nORG:Smith\\, Jones\\; Partners\r\n"))
        assertTrue(written.contains("\r\nADR:;;1 Main St\\nSpringfield;;;;\r\n"))
    }

    @Test
    fun longLinesFoldWithoutSplittingACharacter() {
        val name = "Ølë ".repeat(30).trim()
        val written = SharedContact.vCard(name, emptyList())
        for (line in written.split("\r\n")) assertTrue(line, line.toByteArray(Charsets.UTF_8).size <= 75)
        // Unfolded, the name reads as it was.
        val unfolded = written.replace("\r\n ", "")
        assertTrue(unfolded.contains("\r\nFN:$name\r\n"))
        assertFalse(written.contains("�"))
    }

    @Test
    fun aPhotoGoesWithItsType() {
        val png = byteArrayOf(0x89.toByte(), 'P'.code.toByte(), 'N'.code.toByte(), 'G'.code.toByte(), 13, 10, 26, 10)
        val written = SharedContact.vCard("Jane Doe", listOf(Row(Photo.CONTENT_ITEM_TYPE, emptyMap(), png))).replace("\r\n ", "")
        assertTrue(written.contains("\r\nPHOTO;ENCODING=b;TYPE=PNG:" + java.util.Base64.getEncoder().encodeToString(png) + "\r\n"))
        // Past what a thumbnail is, it stays on the phone.
        val large = SharedContact.vCard("Jane Doe", listOf(Row(Photo.CONTENT_ITEM_TYPE, emptyMap(), ByteArray(300 * 1024))))
        assertFalse(large.contains("PHOTO"))
    }

    @Test
    fun aCardIsNamedForItsContact() {
        val file = SharedContact.cardOf(null, listOf(Row(StructuredName.CONTENT_ITEM_TYPE, mapOf(1 to "Jane Doe"))))!!
        assertEquals("Jane Doe.vcf", file.name)
        assertEquals(SharedContact.TYPE, file.mimeType)
        assertNull(SharedContact.cardOf(null, emptyList()))
        assertEquals("Jane Doe.vcf", SharedContact.fileName(" Jane / Doe? "))
        assertEquals("Contact.vcf", SharedContact.fileName(null))
        assertEquals("Contact.vcf", SharedContact.fileName("..."))
        assertEquals("Jane Doe", SharedContact.shownName("Jane Doe.vcf"))
        assertEquals("notes.txt", SharedContact.shownName("notes.txt"))
    }

    @Test
    fun aCardsNameIsReadWhateverItsVersion() {
        // Android's own export: vCard 2.1, quoted-printable for anything past ASCII, a soft break inside the value.
        assertEquals("Ann Élise", SharedContact.nameIn(card(
            "BEGIN:VCARD", "VERSION:2.1",
            "N;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=C3=89lise;Ann;;;",
            "FN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Ann =",
            "=C3=89lise",
            "END:VCARD",
        )))
        // 3.0's escapes and folding, a byte-order mark in front.
        assertEquals("Smith, Jane", SharedContact.nameIn("﻿" + card("BEGIN:VCARD", "VERSION:3.0", "FN:Smith\\, J", " ane", "END:VCARD")))
        // No FN: the structured name, read the way a name is.
        assertEquals("Dr. Jane Q Doe", SharedContact.nameIn(card("BEGIN:VCARD", "VERSION:3.0", "N:Doe;Jane;Q;Dr.;", "END:VCARD")))
        // Only the first card counts; text that holds none names nobody.
        assertEquals("First", SharedContact.nameIn(card("BEGIN:VCARD", "FN:First", "END:VCARD", "BEGIN:VCARD", "FN:Second", "END:VCARD")))
        assertNull(SharedContact.nameIn("FN:Not a card"))
        assertNull(SharedContact.nameIn(""))
    }

    @Test
    fun aCardWrittenHereReadsBackItsName() {
        for (name in listOf("Jane Doe", "Smith, Jane; Esq.", "Ølë ".repeat(30).trim())) {
            assertEquals(name, SharedContact.nameIn(SharedContact.vCard(name, listOf(Row(Phone.CONTENT_ITEM_TYPE, mapOf(1 to "+1 312 555 0199"))))))
        }
    }

    @Test
    fun aCardIsKnownByItsTypeOrItsEnding() {
        assertTrue(SharedContact.isCard("Jane.VCF", null))
        assertTrue(SharedContact.isCard(null, "text/x-vcard; charset=utf-8"))
        assertTrue(SharedContact.isCard("contact", SharedContact.TYPE))
        assertFalse(SharedContact.isCard("notes.txt", "text/plain"))
        assertFalse(SharedContact.isCard(null, null))
    }
}
