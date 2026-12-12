package com.natvlabs.messagelink.contacts

import android.app.Activity
import android.content.ContentResolver
import android.content.Context
import android.content.Intent
import android.database.Cursor
import android.net.Uri
import android.os.Build
import android.provider.ContactsContract
import android.provider.ContactsContract.CommonDataKinds.Email
import android.provider.ContactsContract.CommonDataKinds.Organization
import android.provider.ContactsContract.CommonDataKinds.Phone
import android.provider.ContactsContract.CommonDataKinds.Photo
import android.provider.ContactsContract.CommonDataKinds.StructuredName
import android.provider.ContactsContract.CommonDataKinds.StructuredPostal
import android.provider.ContactsContract.CommonDataKinds.Website
import android.provider.ContactsPickerSessionContract
import androidx.activity.result.contract.ActivityResultContract
import com.natvlabs.messagelink.model.OutgoingFile

/**
 * A contact from the phone, sent as a contact card (a .vcf file) as Google Messages' + → Contact sends one: the name, numbers, email addresses, company,
 * addresses, websites and photo, written here as a vCard 3.0. Notes, birthdays and the rest stay on the phone.
 *
 * Android 17's contacts picker hands over just those fields of the contact picked, with no permission
 * (ACTION_PICK_CONTACTS). Before 17 the classic picker grants the contact's name only (its vCard address is refused too),
 * so its fields need the contacts permission, asked then.
 */
object SharedContact {
    /**
     * RFC 6350's type. Google Messages files it as a contact card (libgm's TEXT_VCARD); text/x-vcard, the type Android's provider names, has no entry there
     * and would go as a plain text file.
     */
    const val TYPE = "text/vcard"
    private const val EXTENSION = ".vcf"
    /** A contact's photo here is its thumbnail, a few kilobytes; a larger one is left out rather than make the card one no service sends. */
    private const val PHOTO_LIMIT = 256 * 1024
    const val NEEDS_PERMISSION = "Message Link needs your contacts to share one. You can allow it in the phone's Settings."
    const val UNREADABLE = "That contact couldn't be read."
    const val NO_PICKER = "No app on this phone picks contacts."

    /** What a card carries: the kinds asked of Android 17's picker, and read before it. */
    val FIELDS = listOf(
        StructuredName.CONTENT_ITEM_TYPE, Phone.CONTENT_ITEM_TYPE, Email.CONTENT_ITEM_TYPE, Organization.CONTENT_ITEM_TYPE,
        StructuredPostal.CONTENT_ITEM_TYPE, Website.CONTENT_ITEM_TYPE, Photo.CONTENT_ITEM_TYPE,
    )

    /** Whether this phone has Android 17's picker, which hands over the fields asked for without the contacts permission. */
    val systemPicker: Boolean get() = Build.VERSION.SDK_INT >= Build.VERSION_CODES.CINNAMON_BUN

    /** One row of a contact's data, as ContactsContract.Data holds it: its kind, DATA1 to DATA10 by number, and DATA15's photo for a photo. */
    class Row(val mimeType: String, private val data: Map<Int, String>, val photo: ByteArray? = null) {
        operator fun get(column: Int): String? = data[column]?.trim()?.takeIf { it.isNotEmpty() }
        fun type(): Int? = get(2)?.toIntOrNull()
    }

    sealed interface Read {
        data class Card(val file: OutgoingFile) : Read
        /** The classic picker's grant did not reach the contact's fields: the contacts permission does. */
        data object NeedsPermission : Read
        data object Unreadable : Read
    }

    /** Android 17's picker, asked for [FIELDS] of one contact; its answer is a session to read with [readSession]. */
    class PickOne : ActivityResultContract<Unit, Uri?>() {
        override fun createIntent(context: Context, input: Unit): Intent =
            Intent(ContactsPickerSessionContract.ACTION_PICK_CONTACTS)
                .putStringArrayListExtra(ContactsPickerSessionContract.EXTRA_PICK_CONTACTS_REQUESTED_DATA_FIELDS, ArrayList(FIELDS))

        override fun parseResult(resultCode: Int, intent: Intent?): Uri? = intent?.data?.takeIf { resultCode == Activity.RESULT_OK }
    }

    /** Whether a file is a contact card, by its type or, when a service names none, its ending. */
    fun isCard(name: String?, mimeType: String?): Boolean {
        val type = mimeType?.substringBefore(';')?.trim()?.lowercase()
        if (type == "text/vcard" || type == "text/x-vcard" || type == "text/directory") return true
        val lower = name?.lowercase() ?: return false
        return lower.endsWith(".vcf") || lower.endsWith(".vcard")
    }

    /**
     * The name a card is shown by until the card itself is read: its file name without the ending. Phones name the file
     * after the person; Google Messages' own copy of a card sent from here comes back named for when it was sent
     * ("20240115_132828"), so the card's name replaces it.
     */
    fun shownName(name: String): String {
        val dot = name.lastIndexOf('.')
        return if (dot > 0 && name.substring(dot).lowercase() in setOf(".vcf", ".vcard")) name.substring(0, dot) else name
    }

    /** A card is read to show whose it is; one past this is not a contact card worth downloading unasked (the PC's ContactCardFile.ReadLimit). */
    const val READ_LIMIT = 256L * 1024

    /**
     * The name a contact card gives: its FN, or else its N written the way a name is read; null when it holds neither. Only the first card in a file counts.
     * vCard 2.1, 3.0 and 4.0 all arrive: folded lines, 2.1's quoted-printable names and 3.0's escapes are undone, as the PC's ContactCardFile does.
     */
    fun nameIn(text: String): String? {
        var formatted: String? = null
        var structured: String? = null
        var cards = 0
        for (line in unfold(text.removePrefix("﻿"))) {
            val colon = valueStart(line)
            if (colon <= 0) continue
            val head = line.substring(0, colon).split(';')
            val property = head[0].substringAfterLast('.').trim().uppercase()
            val value = line.substring(colon + 1)
            if (property == "BEGIN" && value.trim().equals("VCARD", ignoreCase = true)) { if (++cards > 1) break; continue }
            if (cards != 1) continue
            val parameters = head.drop(1).map { it.trim() }
            val quoted = parameters.any { it.equals("QUOTED-PRINTABLE", ignoreCase = true) || it.equals("ENCODING=QUOTED-PRINTABLE", ignoreCase = true) }
            val decoded = if (quoted) quotedPrintable(value, parameters.firstOrNull { it.startsWith("CHARSET=", ignoreCase = true) }?.substringAfter('=')) else value
            when (property) {
                "FN" -> if (formatted == null) formatted = clean(unescape(decoded))
                "N" -> if (structured == null) structured = structuredName(decoded)
            }
        }
        return formatted ?: structured
    }

    // RFC 6350 folds a long line by starting the next with a space or tab. vCard 2.1's quoted-printable ends a broken line with "=" instead, and the next
    // starts in column one.
    private fun unfold(text: String): List<String> {
        val lines = mutableListOf<String>()
        val current = StringBuilder()
        var softBreak = false
        for (raw in text.lines()) {
            if (current.isNotEmpty() && (softBreak || (raw.isNotEmpty() && (raw[0] == ' ' || raw[0] == '\t')))) {
                if (softBreak) current.setLength(current.length - 1)
                current.append(if (softBreak) raw else raw.substring(1))
            } else {
                if (current.isNotEmpty()) lines += current.toString()
                current.setLength(0); current.append(raw)
            }
            val line = current.toString()
            softBreak = line.endsWith('=') && valueStart(line) > 0 && line.substring(0, valueStart(line)).contains("QUOTED-PRINTABLE", ignoreCase = true)
        }
        if (current.isNotEmpty()) lines += current.toString()
        return lines
    }

    // The value begins after the first colon outside a quoted parameter (vCard 4 quotes TYPE lists).
    private fun valueStart(line: String): Int {
        var quoted = false
        for (i in line.indices) {
            if (line[i] == '"') quoted = !quoted else if (line[i] == ':' && !quoted) return i
        }
        return -1
    }

    private fun quotedPrintable(value: String, charset: String?): String {
        val bytes = java.io.ByteArrayOutputStream()
        var i = 0
        while (i < value.length) {
            val c = value[i]
            val hex = if (c == '=' && i + 2 < value.length && value[i + 1].isHexDigit() && value[i + 2].isHexDigit()) value.substring(i + 1, i + 3).toInt(16) else null
            if (hex != null) { bytes.write(hex); i += 3; continue }
            bytes.write(c.toString().toByteArray(Charsets.UTF_8))
            i++
        }
        val encoding = runCatching { charset?.let { java.nio.charset.Charset.forName(it.trim('"')) } }.getOrNull() ?: Charsets.UTF_8
        return String(bytes.toByteArray(), encoding)
    }

    // Family;Given;Additional;Prefix;Suffix, written the way a person's name is read.
    private fun structuredName(value: String): String? {
        val parts = components(value).map { clean(unescape(it)) }
        fun part(n: Int) = parts.getOrNull(n)
        return clean(listOfNotNull(part(3), part(1), part(2), part(0), part(4)).joinToString(" "))
    }

    // Components are separated by semicolons that are not escaped.
    private fun components(value: String): List<String> {
        val parts = mutableListOf<String>()
        var start = 0
        var i = 0
        while (i < value.length) {
            when (value[i]) {
                '\\' -> i++
                ';' -> { parts += value.substring(start, i); start = i + 1 }
            }
            i++
        }
        parts += value.substring(minOf(start, value.length))
        return parts
    }

    private fun unescape(value: String): String {
        if ('\\' !in value) return value
        val out = StringBuilder(value.length)
        var i = 0
        while (i < value.length) {
            val c = value[i]
            if (c != '\\' || i + 1 == value.length) { out.append(c); i++; continue }
            val next = value[i + 1]
            out.append(if (next == 'n' || next == 'N') '\n' else next)
            i += 2
        }
        return out.toString()
    }

    private fun clean(value: String): String? = value.split(Regex("\\s+")).filter { it.isNotEmpty() }.joinToString(" ").takeIf { it.isNotEmpty() }

    private fun Char.isHexDigit() = this in '0'..'9' || this in 'a'..'f' || this in 'A'..'F'

    /**
     * Cards already read, by their picture key, so a row scrolled back or a conversation opened again shows the name in its first frame. A card that could
     * not be read is not kept, so a later view tries again (the PC's AttachmentCard keeps its reads the same way).
     */
    object Names {
        private val read = object : LinkedHashMap<String, String>(64, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, String>?) = size > 200
        }

        fun known(key: String): String? = synchronized(read) { read[key] }
        fun keep(key: String, name: String) { synchronized(read) { read[key] = name } }
    }

    /** A file name for a card of [displayName]: the characters a file name cannot hold left out, "Contact" when nothing is left. */
    fun fileName(displayName: String?): String {
        val kept = displayName.orEmpty().filter { it >= ' ' && it !in "\\/:*?\"<>|" }.split(' ').filter { it.isNotEmpty() }.joinToString(" ")
            .trimEnd('.').take(60).trim()
        return kept.ifEmpty { "Contact" } + EXTENSION
    }

    /** The card file for a contact shown as [displayName] with [rows]; null when there is nothing to put on it. */
    fun cardOf(displayName: String?, rows: List<Row>): OutgoingFile? {
        val name = displayName?.trim()?.takeIf { it.isNotEmpty() } ?: rows.firstOrNull { it.mimeType == StructuredName.CONTENT_ITEM_TYPE }?.get(1)
        if (name == null && rows.none { it.mimeType != Photo.CONTENT_ITEM_TYPE }) return null
        return OutgoingFile(fileName(name ?: rows.firstNotNullOfOrNull { it[1] }), TYPE, vCard(name, rows).toByteArray(Charsets.UTF_8))
    }

    /** [rows] written as a vCard 3.0: N and FN first, then each number, email address, company, postal address, website and photo, each value once. */
    fun vCard(displayName: String?, rows: List<Row>): String {
        val lines = mutableListOf("BEGIN:VCARD", "VERSION:3.0")
        val structured = rows.firstOrNull { it.mimeType == StructuredName.CONTENT_ITEM_TYPE }
        val shown = displayName?.trim()?.takeIf { it.isNotEmpty() } ?: structured?.get(1)
        // Family;Given;Middle;Prefix;Suffix. A contact with no parts keeps its whole name as the family name, as phones read a card with one.
        lines += "N:" + if (structured != null && (2..6).any { structured[it] != null }) {
            listOf(3, 2, 5, 4, 6).joinToString(";") { escape(structured[it]) }
        } else escape(shown) + ";;;;"
        lines += "FN:" + escape(shown ?: rows.firstNotNullOfOrNull { it[1] })
        val seen = mutableSetOf<String>()
        fun once(key: String) = seen.add(key)
        for (row in rows.filter { it.mimeType == Phone.CONTENT_ITEM_TYPE }) {
            val number = row[1] ?: continue
            if (!once("tel " + number.filter { it.isDigit() || it == '+' })) continue
            lines += "TEL" + types(phoneType(row.type())) + ":" + escape(number)
        }
        for (row in rows.filter { it.mimeType == Email.CONTENT_ITEM_TYPE }) {
            val address = row[1] ?: continue
            if (!once("email " + address.lowercase())) continue
            lines += "EMAIL" + types(listOf("INTERNET") + listOfNotNull(when (row.type()) { Email.TYPE_HOME -> "HOME"; Email.TYPE_WORK -> "WORK"; else -> null })) +
                ":" + escape(address)
        }
        for (row in rows.filter { it.mimeType == Organization.CONTENT_ITEM_TYPE }) {
            val company = row[1]; val department = row[5]; val title = row[4]
            if (company != null || department != null) if (once("org $company;$department")) lines += "ORG:" + escape(company) + (department?.let { ";" + escape(it) } ?: "")
            if (title != null && once("title $title")) lines += "TITLE:" + escape(title)
        }
        for (row in rows.filter { it.mimeType == StructuredPostal.CONTENT_ITEM_TYPE }) {
            // PO box; extended; street; city; region; postal code; country. An address the phone holds only as written goes in the street's place.
            val parts = listOf(row[5], row[6], row[4], row[7], row[8], row[9], row[10])
            val written = if (parts.all { it == null }) listOf(null, null, row[1], null, null, null, null) else parts
            if (written.all { it == null } || !once("adr " + written.joinToString(";"))) continue
            val type = when (row.type()) { StructuredPostal.TYPE_HOME -> "HOME"; StructuredPostal.TYPE_WORK -> "WORK"; else -> null }
            lines += "ADR" + types(listOfNotNull(type)) + ":" + written.joinToString(";") { escape(it) }
        }
        for (row in rows.filter { it.mimeType == Website.CONTENT_ITEM_TYPE }) {
            val url = row[1] ?: continue
            if (once("url $url")) lines += "URL:" + escape(url)
        }
        rows.firstOrNull { it.mimeType == Photo.CONTENT_ITEM_TYPE && it.photo != null && it.photo.size in 1..PHOTO_LIMIT }?.photo?.let { photo ->
            val png = photo.size > 4 && photo[0] == 0x89.toByte() && photo[1] == 'P'.code.toByte() && photo[2] == 'N'.code.toByte() && photo[3] == 'G'.code.toByte()
            lines += "PHOTO;ENCODING=b;TYPE=" + (if (png) "PNG" else "JPEG") + ":" + java.util.Base64.getEncoder().encodeToString(photo)
        }
        lines += "END:VCARD"
        return lines.joinToString("") { fold(it) + "\r\n" }
    }

    private fun phoneType(type: Int?): List<String> = when (type) {
        Phone.TYPE_MOBILE, Phone.TYPE_WORK_MOBILE -> listOf("CELL")
        Phone.TYPE_HOME -> listOf("HOME")
        Phone.TYPE_WORK -> listOf("WORK")
        Phone.TYPE_FAX_HOME -> listOf("HOME", "FAX")
        Phone.TYPE_FAX_WORK -> listOf("WORK", "FAX")
        Phone.TYPE_PAGER, Phone.TYPE_WORK_PAGER -> listOf("PAGER")
        Phone.TYPE_MAIN -> listOf("PREF")
        else -> listOf("VOICE")
    }

    private fun types(types: List<String>) = if (types.isEmpty()) "" else ";TYPE=" + types.joinToString(",")

    /** A text value with vCard 3.0's escapes: backslash, comma and semicolon, and line breaks as \n. */
    private fun escape(value: String?): String = value.orEmpty()
        .replace("\\", "\\\\").replace(",", "\\,").replace(";", "\\;").replace("\r\n", "\\n").replace("\n", "\\n").replace("\r", "\\n")

    /** RFC 2425 folding: no line longer than 75 bytes, each further piece starting with a space, never splitting a character. */
    internal fun fold(line: String): String {
        if (line.toByteArray(Charsets.UTF_8).size <= 75) return line
        val out = StringBuilder()
        var used = 0
        var limit = 75
        var at = 0
        while (at < line.length) {
            val point = line.codePointAt(at)
            val size = String(Character.toChars(point)).toByteArray(Charsets.UTF_8).size
            if (used + size > limit) { out.append("\r\n "); used = 0; limit = 74 }
            out.appendCodePoint(point)
            used += size
            at += Character.charCount(point)
        }
        return out.toString()
    }

    /** The contact Android 17's picker handed over in [session]: the rows of the first contact in it, grouped by its lookup key. */
    fun readSession(resolver: ContentResolver, session: Uri): Read {
        val rows = mutableListOf<Row>()
        var name: String? = null
        try {
            // The session's cursor follows ContactsContract.Data, and takes no selection of its own.
            resolver.query(session, null, null, null, null)?.use { cursor ->
                val key = cursor.getColumnIndex(ContactsContract.Contacts.LOOKUP_KEY)
                var first: String? = null
                while (cursor.moveToNext()) {
                    val lookup = if (key >= 0) cursor.getString(key) else null
                    if (first == null) first = lookup
                    if (lookup != first) continue
                    if (name == null) name = text(cursor, ContactsContract.Contacts.DISPLAY_NAME_PRIMARY) ?: text(cursor, ContactsContract.Contacts.DISPLAY_NAME)
                    rowOf(cursor)?.let(rows::add)
                }
            }
        } catch (e: SecurityException) {
            return Read.Unreadable
        } catch (e: IllegalArgumentException) {
            return Read.Unreadable
        }
        return cardOf(name, rows)?.let(Read::Card) ?: Read.Unreadable
    }

    /** The contact the classic picker handed over as [picked]: its name under the picker's grant, its fields under the contacts permission. */
    fun readPicked(resolver: ContentResolver, picked: Uri): Read {
        var name: String? = null
        try {
            resolver.query(picked, arrayOf(ContactsContract.Contacts.DISPLAY_NAME), null, null, null)?.use { if (it.moveToFirst()) name = it.getString(0) }
        } catch (e: SecurityException) {
            return Read.NeedsPermission
        }
        val rows = mutableListOf<Row>()
        try {
            val data = Uri.withAppendedPath(picked, ContactsContract.Contacts.Data.CONTENT_DIRECTORY)
            val kinds = FIELDS.joinToString(",") { "?" }
            resolver.query(data, null, "${ContactsContract.Data.MIMETYPE} IN ($kinds)", FIELDS.toTypedArray(), null)?.use { cursor ->
                while (cursor.moveToNext()) rowOf(cursor)?.let(rows::add)
            }
        } catch (e: SecurityException) {
            return Read.NeedsPermission
        } catch (e: IllegalArgumentException) {
            return Read.Unreadable
        }
        return cardOf(name, rows)?.let(Read::Card) ?: Read.Unreadable
    }

    private fun rowOf(cursor: Cursor): Row? {
        val kind = text(cursor, ContactsContract.Data.MIMETYPE) ?: return null
        if (kind !in FIELDS) return null
        val data = (1..10).mapNotNull { n -> text(cursor, "data$n")?.let { n to it } }.toMap()
        val photo = if (kind == Photo.CONTENT_ITEM_TYPE) cursor.getColumnIndex(Photo.PHOTO).takeIf { it >= 0 }?.let { runCatching { cursor.getBlob(it) }.getOrNull() } else null
        return Row(kind, data, photo)
    }

    // A column the cursor lacks, or one holding a number or a picture, is read as nothing.
    private fun text(cursor: Cursor, column: String): String? {
        val index = cursor.getColumnIndex(column)
        if (index < 0 || cursor.getType(index) == Cursor.FIELD_TYPE_BLOB) return null
        return runCatching { cursor.getString(index) }.getOrNull()
    }
}
