package com.natvlabs.messagelink

import android.net.Uri
import android.os.Bundle
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ShareIntakeTest {
    private val own = "com.natvlabs.messagelink.files"
    private val card = SharedAddress("content", "com.android.contacts", "contacts")
    private val gallery = SharedAddress("content", "media", "external")
    private val photo = SharedAddress("content", "com.google.android.apps.photos.contentprovider", "0")

    /** Android's answers about one file, counting how often each was asked. */
    private class Facts(private val reads: Boolean = false, private val saved: Boolean = false) : SharedFileFacts {
        var readsAsked = 0
        var savedAsked = 0
        override fun senderReads(): Boolean { readsAsked++; return reads }
        override fun savedHere(): Boolean { savedAsked++; return saved }
    }

    private fun keeps(address: SharedAddress, sdk: Int, senderReads: Boolean, savedHere: Boolean = false): Boolean {
        val facts = Facts(senderReads, savedHere)
        val kept = ShareIntake.keeps(address, own, sdk, facts)
        assertTrue("asked each at most once", facts.readsAsked <= 1 && facts.savedAsked <= 1)
        return kept
    }

    // Another app without READ_CONTACTS shares a contact's card: Message Link, which holds it, would read the card with its own rights.
    @Test fun refusesAContactsFileTheSenderCannotReadFromAndroid15() {
        assertFalse(keeps(card, sdk = 35, senderReads = false))
        assertFalse(keeps(card, sdk = 37, senderReads = false))
        assertTrue(keeps(card, sdk = 35, senderReads = true))
    }

    // The contacts provider answers to both of its names, and to either with a user in front ("0@com.android.contacts"), as Android resolves it.
    @Test fun knowsTheContactsProviderByEveryName() {
        for (authority in listOf("contacts", "0@com.android.contacts", "0@contacts", "x@y@com.android.contacts")) {
            assertFalse(authority, keeps(SharedAddress("content", authority, "contacts"), sdk = 35, senderReads = false))
        }
    }

    // A photo Message Link saved itself (the viewer's Save) is its own MediaStore row, which it reads as the owner without a grant: another app that
    // guesses the row's address gets no further than with a contact's card. A gallery sharing that photo back is refused too, as Android's check
    // doesn't count READ_MEDIA_*. Before Android 15 the photo is taken as before.
    @Test fun refusesAPhotoThisAppSavedFromASenderThatCannotReadItFromAndroid15() {
        assertFalse(keeps(gallery, sdk = 35, senderReads = false, savedHere = true))
        assertFalse(keeps(SharedAddress("content", "0@media", "external"), sdk = 37, senderReads = false, savedHere = true))
        assertTrue(keeps(gallery, sdk = 35, senderReads = true, savedHere = true))
        assertTrue(keeps(gallery, sdk = 34, senderReads = false, savedHere = true))
    }

    // A gallery or file app shares MediaStore files it reads through READ_MEDIA_*, which Android's check doesn't count; Message Link reads another
    // app's row only through the grant the share carries.
    @Test fun keepsOtherAppsFilesWithoutAskingTheSender() {
        for (sdk in listOf(31, 35, 37)) {
            val media = Facts(reads = false, saved = false)
            assertTrue(ShareIntake.keeps(gallery, own, sdk, media))
            assertEquals(0, media.readsAsked)
            val other = Facts(reads = false, saved = true)
            assertTrue(ShareIntake.keeps(photo, own, sdk, other))
            assertEquals(0, other.readsAsked + other.savedAsked)
        }
    }

    // Before Android 15 Android can't say what the sender may read: the file is taken as before.
    @Test fun keepsEveryContentFileBeforeAndroid15() {
        assertTrue(keeps(card, sdk = 34, senderReads = false))
        assertTrue(keeps(card, sdk = 31, senderReads = false))
    }

    // A photo shared from Message Link's own viewer comes back through its FileProvider; nothing else of this app's own files comes in.
    @Test fun keepsThisAppsOwnSharedFoldersOnly() {
        for (sdk in listOf(31, 34, 35)) {
            assertTrue(keeps(SharedAddress("content", own, "media"), sdk, senderReads = true))
            assertTrue(keeps(SharedAddress("content", own, "camera"), sdk, senderReads = true))
            assertTrue(keeps(SharedAddress("content", "0@$own", "media"), sdk, senderReads = true))
            assertFalse(keeps(SharedAddress("content", own, "diagnostics"), sdk, senderReads = true))
            assertFalse(keeps(SharedAddress("content", "0@$own", "diagnostics"), sdk, senderReads = true))
            assertFalse(keeps(SharedAddress("content", own, null), sdk, senderReads = true))
        }
    }

    // Another app that knows the address of a cached photo, which Message Link reads as the FileProvider's owner, gets no further than with a contact's
    // card. Before Android 15 the photo is taken as before.
    @Test fun refusesThisAppsOwnFilesFromASenderThatCannotReadThemFromAndroid15() {
        for (folder in listOf("media", "camera")) {
            assertFalse(keeps(SharedAddress("content", own, folder), sdk = 35, senderReads = false))
            assertFalse(keeps(SharedAddress("content", "0@$own", folder), sdk = 37, senderReads = false))
            assertTrue(keeps(SharedAddress("content", own, folder), sdk = 34, senderReads = false))
        }
    }

    // A file path would be read with Message Link's own rights, whatever the version.
    @Test fun refusesAnythingButContent() {
        for (sdk in listOf(31, 35)) {
            assertFalse(keeps(SharedAddress("file", null, "data"), sdk, senderReads = true))
            assertFalse(keeps(SharedAddress(null, null, null), sdk, senderReads = true))
            assertFalse(keeps(SharedAddress("content", null, null), sdk, senderReads = true))
        }
    }

    // Below Android 14 IntentCompat hands back EXTRA_STREAM's list unchecked, so another app can put anything in it. (Only things that aren't a Uri
    // here: android.net.Uri has no body on the PC's JVM.)
    @Test fun dropsWhatIsNotAUri() {
        for (sdk in listOf(31, 32, 33, 35)) {
            assertEquals(emptyList<Uri>(), ShareIntake.kept(listOf(Bundle(), "content://com.android.contacts/contacts/1", null), own, sdk, enough = 11) { Facts(true) })
        }
    }

    @Test fun asksAndroidOnlyWhenItDecides() {
        val facts = Facts(reads = true, saved = true)
        ShareIntake.keeps(SharedAddress("file", null, "data"), own, 35, facts)
        ShareIntake.keeps(SharedAddress("content", own, "diagnostics"), own, 35, facts)
        ShareIntake.keeps(SharedAddress("content", own, "media"), own, 34, facts)
        ShareIntake.keeps(card, own, 34, facts)
        ShareIntake.keeps(gallery, own, 34, facts)
        ShareIntake.keeps(photo, own, 37, facts)
        assertEquals(0, facts.readsAsked + facts.savedAsked)
        // Only a MediaStore file is looked up as one this app saved.
        ShareIntake.keeps(card, own, 35, facts)
        ShareIntake.keeps(SharedAddress("content", own, "media"), own, 35, facts)
        assertEquals(0, facts.savedAsked)
    }

    // A share none of whose files is asked about is sorted at once, with no call into Android (MainActivity.shared).
    @Test fun saysWhichFilesAreAskedAbout() {
        assertTrue(ShareIntake.asks(card, own, 35))
        assertTrue(ShareIntake.asks(SharedAddress("content", "0@contacts", "contacts"), own, 37))
        assertTrue(ShareIntake.asks(SharedAddress("content", own, "media"), own, 35))
        assertTrue(ShareIntake.asks(gallery, own, 35))
        assertTrue(ShareIntake.asks(SharedAddress("content", "0@media", "external"), own, 37))
        assertFalse(ShareIntake.asks(card, own, 34))
        assertFalse(ShareIntake.asks(gallery, own, 34))
        assertFalse(ShareIntake.asks(photo, own, 37))
        assertFalse(ShareIntake.asks(SharedAddress("content", own, "diagnostics"), own, 35))
        assertFalse(ShareIntake.asks(SharedAddress("file", "com.android.contacts", "contacts"), own, 35))
        assertFalse(ShareIntake.asksAbout(listOf(Bundle(), "content://com.android.contacts/contacts/1", null), own, 35))
    }
}
