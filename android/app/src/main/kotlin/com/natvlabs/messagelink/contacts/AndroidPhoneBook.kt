package com.natvlabs.messagelink.contacts

import android.Manifest
import android.content.ContentProviderOperation
import android.content.ContentResolver
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.provider.ContactsContract
import android.provider.ContactsContract.CommonDataKinds
import androidx.core.content.ContextCompat
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject

/** Google's account type: contacts saved into it sync to Google Contacts. */
const val GOOGLE_ACCOUNT = "com.google"

/** The phone's contacts through ContactsContract, within one Google account. Reads and writes only; nothing here is logged. */
class AndroidPhoneBook(private val resolver: ContentResolver) : PhoneBook {
    override fun byNumber(account: String, number: String): List<Found> {
        val uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(number))
        val contacts = LinkedHashMap<Long, String>()
        resolver.query(uri, arrayOf(ContactsContract.PhoneLookup._ID, ContactsContract.PhoneLookup.DISPLAY_NAME), null, null, null)?.use { cursor ->
            while (cursor.moveToNext()) contacts.putIfAbsent(cursor.getLong(0), cursor.getString(1).orEmpty())
        }
        return contacts.map { (id, name) -> Found(name, rawIdsOf(account, id)) }
    }

    private fun rawIdsOf(account: String, contact: Long): Set<Long> {
        val ids = HashSet<Long>()
        resolver.query(ContactsContract.RawContacts.CONTENT_URI, arrayOf(ContactsContract.RawContacts._ID),
            "${ContactsContract.RawContacts.CONTACT_ID}=? AND ${ContactsContract.RawContacts.ACCOUNT_TYPE}=? AND ${ContactsContract.RawContacts.ACCOUNT_NAME}=? AND ${ContactsContract.RawContacts.DELETED}=0",
            arrayOf(contact.toString(), GOOGLE_ACCOUNT, account), null)?.use { cursor -> while (cursor.moveToNext()) ids += cursor.getLong(0) }
        return ids
    }

    override fun create(account: String, given: String?, family: String?, number: String, type: NumberType, company: String?): String {
        val operations = arrayListOf(
            ContentProviderOperation.newInsert(ContactsContract.RawContacts.CONTENT_URI)
                .withValue(ContactsContract.RawContacts.ACCOUNT_TYPE, GOOGLE_ACCOUNT)
                .withValue(ContactsContract.RawContacts.ACCOUNT_NAME, account)
                .build(),
        )
        if (!given.isNullOrBlank() || !family.isNullOrBlank()) operations += ContentProviderOperation.newInsert(ContactsContract.Data.CONTENT_URI)
            .withValueBackReference(ContactsContract.Data.RAW_CONTACT_ID, 0)
            .withValue(ContactsContract.Data.MIMETYPE, CommonDataKinds.StructuredName.CONTENT_ITEM_TYPE)
            .withValue(CommonDataKinds.StructuredName.GIVEN_NAME, given?.takeIf { it.isNotBlank() })
            .withValue(CommonDataKinds.StructuredName.FAMILY_NAME, family?.takeIf { it.isNotBlank() })
            .build()
        operations += ContentProviderOperation.newInsert(ContactsContract.Data.CONTENT_URI)
            .withValueBackReference(ContactsContract.Data.RAW_CONTACT_ID, 0)
            .withValue(ContactsContract.Data.MIMETYPE, CommonDataKinds.Phone.CONTENT_ITEM_TYPE)
            .withValue(CommonDataKinds.Phone.NUMBER, number)
            .withValue(CommonDataKinds.Phone.TYPE, phoneType(type))
            .build()
        if (!company.isNullOrBlank()) operations += ContentProviderOperation.newInsert(ContactsContract.Data.CONTENT_URI)
            .withValueBackReference(ContactsContract.Data.RAW_CONTACT_ID, 0)
            .withValue(ContactsContract.Data.MIMETYPE, CommonDataKinds.Organization.CONTENT_ITEM_TYPE)
            .withValue(CommonDataKinds.Organization.COMPANY, company)
            .build()
        resolver.applyBatch(ContactsContract.AUTHORITY, operations)
        return listOfNotNull(given?.takeIf { it.isNotBlank() }, family?.takeIf { it.isNotBlank() }).joinToString(" ").ifEmpty { company.orEmpty() }
    }

    override fun nameOf(account: String, raw: Long): String? =
        resolver.query(ContactsContract.RawContacts.CONTENT_URI, arrayOf(ContactsContract.RawContacts.DISPLAY_NAME_PRIMARY),
            "${ContactsContract.RawContacts._ID}=? AND ${ContactsContract.RawContacts.ACCOUNT_TYPE}=? AND ${ContactsContract.RawContacts.ACCOUNT_NAME}=? AND ${ContactsContract.RawContacts.DELETED}=0",
            arrayOf(raw.toString(), GOOGLE_ACCOUNT, account), null)?.use { cursor -> if (cursor.moveToFirst()) cursor.getString(0).orEmpty() else null }

    override fun addNumber(account: String, raw: Long, number: String, type: NumberType) {
        resolver.applyBatch(ContactsContract.AUTHORITY, arrayListOf(
            ContentProviderOperation.newInsert(ContactsContract.Data.CONTENT_URI)
                .withValue(ContactsContract.Data.RAW_CONTACT_ID, raw)
                .withValue(ContactsContract.Data.MIMETYPE, CommonDataKinds.Phone.CONTENT_ITEM_TYPE)
                .withValue(CommonDataKinds.Phone.NUMBER, number)
                .withValue(CommonDataKinds.Phone.TYPE, phoneType(type))
                .build(),
        ))
    }

    override fun setPhoto(account: String, number: String, bytes: ByteArray?): String {
        val found = byNumber(account, number).filter { it.rawIds.isNotEmpty() }
        if (found.isEmpty()) return PhoneContacts.NOT_FOUND
        if (found.size > 1) return PhoneContacts.SEVERAL
        val raw = found[0].rawIds.min()
        val operations = arrayListOf(
            ContentProviderOperation.newDelete(ContactsContract.Data.CONTENT_URI)
                .withSelection("${ContactsContract.Data.RAW_CONTACT_ID}=? AND ${ContactsContract.Data.MIMETYPE}=?", arrayOf(raw.toString(), CommonDataKinds.Photo.CONTENT_ITEM_TYPE))
                .build(),
        )
        if (bytes != null) operations += ContentProviderOperation.newInsert(ContactsContract.Data.CONTENT_URI)
            .withValue(ContactsContract.Data.RAW_CONTACT_ID, raw)
            .withValue(ContactsContract.Data.MIMETYPE, CommonDataKinds.Photo.CONTENT_ITEM_TYPE)
            .withValue(CommonDataKinds.Photo.PHOTO, fitted(bytes))
            .build()
        resolver.applyBatch(ContactsContract.AUTHORITY, operations)
        return PhoneContacts.SAVED
    }

    override fun search(account: String, query: String, limit: Int): List<PhoneContacts.Match> {
        val like = "%" + query.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_") + "%"
        val found = ArrayList<Pair<Long, String>>()
        resolver.query(ContactsContract.RawContacts.CONTENT_URI, arrayOf(ContactsContract.RawContacts._ID, ContactsContract.RawContacts.DISPLAY_NAME_PRIMARY),
            "${ContactsContract.RawContacts.ACCOUNT_TYPE}=? AND ${ContactsContract.RawContacts.ACCOUNT_NAME}=? AND ${ContactsContract.RawContacts.DELETED}=0 AND " +
                "${ContactsContract.RawContacts.DISPLAY_NAME_PRIMARY} LIKE ? ESCAPE '\\'",
            arrayOf(GOOGLE_ACCOUNT, account, like), ContactsContract.RawContacts.DISPLAY_NAME_PRIMARY)?.use { cursor ->
            while (cursor.moveToNext() && found.size < limit) found += cursor.getLong(0) to cursor.getString(1).orEmpty()
        }
        if (found.isEmpty()) return emptyList()
        val numbers = HashMap<Long, Int>()
        resolver.query(ContactsContract.Data.CONTENT_URI, arrayOf(ContactsContract.Data.RAW_CONTACT_ID),
            "${ContactsContract.Data.MIMETYPE}=? AND ${ContactsContract.Data.RAW_CONTACT_ID} IN (${found.joinToString(",") { "?" }})",
            arrayOf(CommonDataKinds.Phone.CONTENT_ITEM_TYPE, *found.map { it.first.toString() }.toTypedArray()), null)?.use { cursor ->
            while (cursor.moveToNext()) numbers.merge(cursor.getLong(0), 1, Int::plus)
        }
        return found.map { (id, name) -> PhoneContacts.Match(id.toString(), name.take(PhoneContacts.NAME), numbers[id] ?: 0) }
    }

    private fun phoneType(type: NumberType): Int = when (type) {
        NumberType.Mobile -> CommonDataKinds.Phone.TYPE_MOBILE
        NumberType.Home -> CommonDataKinds.Phone.TYPE_HOME
        NumberType.Work -> CommonDataKinds.Phone.TYPE_WORK
        NumberType.Main -> CommonDataKinds.Phone.TYPE_MAIN
        NumberType.Other -> CommonDataKinds.Phone.TYPE_OTHER
    }

    // A photo as the contacts provider takes it in one write: at most 720 px a side as JPEG, well inside a binder transaction (a PC's photo can be a megabyte).
    private fun fitted(bytes: ByteArray): ByteArray {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) throw IllegalArgumentException("not a picture")
        var sample = 1
        while (maxOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= MAX_SIDE) sample *= 2
        val decoded = BitmapFactory.decodeByteArray(bytes, 0, bytes.size, BitmapFactory.Options().apply { inSampleSize = sample }) ?: throw IllegalArgumentException("not a picture")
        val scale = MAX_SIDE.toFloat() / maxOf(decoded.width, decoded.height)
        val sized = if (scale < 1f) Bitmap.createScaledBitmap(decoded, (decoded.width * scale).toInt().coerceAtLeast(1), (decoded.height * scale).toInt().coerceAtLeast(1), true) else decoded
        return java.io.ByteArrayOutputStream().use { out -> sized.compress(Bitmap.CompressFormat.JPEG, 90, out); out.toByteArray() }
    }

    private companion object { const val MAX_SIDE = 720 }
}

/** What this phone did with each request, in its own preferences file: never names, numbers or photos, only ids and outcomes. The newest 200 are kept. */
class PrefsLedger(context: Context) : Ledger {
    private val prefs = context.getSharedPreferences("phone-contacts-ledger", Context.MODE_PRIVATE)

    override fun started(id: String) = prefs.contains(id)
    override fun start(id: String): Boolean { trim(); return prefs.edit().putString(id, "started|${System.currentTimeMillis()}").commit() }
    override fun answered(id: String): PhoneContacts.Done? {
        val kept = prefs.getString(id, null) ?: return null
        val parts = kept.split('|', limit = 4)
        if (parts.size < 3 || parts[0] != "answered") return null
        return PhoneContacts.Done(id, parts[2], parts.getOrNull(3)?.takeIf { it.isNotEmpty() })
    }
    override fun answer(done: PhoneContacts.Done) {
        prefs.edit().putString(done.id, "answered|${System.currentTimeMillis()}|${done.outcome}").commit()
    }

    private fun trim() {
        val all = prefs.all
        if (all.size < 200) return
        val oldest = all.entries.sortedBy { (it.value as? String)?.split('|')?.getOrNull(1)?.toLongOrNull() ?: 0L }.take(all.size - 150).map { it.key }
        prefs.edit().apply { oldest.forEach(::remove) }.commit()
    }
}

/** Save contacts from your PC on this phone: on, and into which Google account. */
object PhoneContactsSetting {
    private const val FILE = "phone-contacts"
    private const val ACCOUNT = "account"

    fun read(context: Context): PhoneContacts.Setting? =
        context.getSharedPreferences(FILE, Context.MODE_PRIVATE).getString(ACCOUNT, null)?.takeIf { it.isNotBlank() }?.let(PhoneContacts::Setting)

    fun write(context: Context, account: String?) {
        context.getSharedPreferences(FILE, Context.MODE_PRIVATE).edit().apply { if (account == null) remove(ACCOUNT) else putString(ACCOUNT, account) }.commit()
    }

    /** Both contacts permissions, which the switch asks for. */
    val permissions = arrayOf(Manifest.permission.READ_CONTACTS, Manifest.permission.WRITE_CONTACTS)

    fun allowed(context: Context): Boolean = permissions.all { ContextCompat.checkSelfPermission(context, it) == PackageManager.PERMISSION_GRANTED }

    /** The Google accounts this phone shows the app (with the contacts permission, Google's are visible). */
    fun googleAccounts(context: Context): List<String> = runCatching {
        android.accounts.AccountManager.get(context).getAccountsByType(GOOGLE_ACCOUNT).map { it.name }.distinct()
    }.getOrDefault(emptyList())

    /** Serves what waits on [call] with this phone's setting, permission and contacts; a fixed word for the diary. */
    suspend fun serve(context: Context, call: suspend (String, JsonObject?) -> JsonElement): String {
        val prefs = context.getSharedPreferences(FILE, Context.MODE_PRIVATE)
        val setting = read(context)
        // A phone that never turned it on says nothing: one call less on every connection, and nothing a server before 29 has to refuse.
        if (setting == null && !prefs.getBoolean(TOLD_ON, false)) return "never"
        // Read afresh at the start and before each write. The account removed from the phone since it was chosen counts as off, as if the switch were.
        val now = {
            val current = read(context)
            PhoneContacts.Now(current, allowed(context) && (current == null || googleAccounts(context).let { it.isEmpty() || current.account in it }))
        }
        val outcome = PhoneContacts.serve(now, { AndroidPhoneBook(context.contentResolver) }, PrefsLedger(context), call)
        // What the server was last told: once it heard off, a phone left off says nothing again.
        if (outcome == "off" || outcome.startsWith("served")) prefs.edit().putBoolean(TOLD_ON, outcome != "off").commit()
        return outcome
    }

    private const val TOLD_ON = "told_on"
}
