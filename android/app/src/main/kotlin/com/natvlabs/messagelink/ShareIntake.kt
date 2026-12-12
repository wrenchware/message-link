package com.natvlabs.messagelink

import android.content.ContentResolver
import android.net.Uri
import android.os.Build

/** A shared file's address as [ShareIntake] reads it: a Uri's parts, so the rule also runs on the PC's JVM, where android.net.Uri has no body. */
internal data class SharedAddress(val scheme: String?, val authority: String?, val folder: String?) {
    companion object {
        fun of(uri: Uri) = SharedAddress(uri.scheme, uri.authority, uri.pathSegments.firstOrNull())
    }
}

/**
 * What Android says about one shared file, asked only when [ShareIntake] needs it. Each is a call into Android, so a share asked about is sorted off
 * the main thread (MainActivity.shared).
 */
internal interface SharedFileFacts {
    /** Whether the app that shared the file could read it itself, as Android worked out when the share arrived (ComponentCaller.checkContentUriPermission). */
    fun senderReads(): Boolean

    /** Whether the file is a MediaStore row this app made (the viewer's Save), which this app reads as its owner without any grant. */
    fun savedHere(): Boolean
}

/**
 * Which files another app's share (EXTRA_STREAM) Message Link takes in (MainActivity.shared). Each is read with this app's own rights (readPicked):
 * the grant the share carries, and also whatever this app reaches by itself. Of that, READ_CONTACTS reaches another app's files, this app's own
 * FileProvider reaches its cached media, and MediaStore lets it read the photos it saved, so a contact's card, a cached photo or a saved one is what a
 * sender could pass on without being able to read it itself.
 */
internal object ShareIntake {
    /** The folders this app's FileProvider hands out (res/xml/shared_files.xml), by the names its uris carry: the only own files a share may bring back in. */
    private val OWN_SHARED = setOf("media", "camera")

    /** The contacts provider's names (ContactsProvider2, readPermission READ_CONTACTS): the one provider this app reads by a permission of its own. */
    private val CONTACTS = setOf("com.android.contacts", "contacts")

    /** MediaStore's name. */
    private const val MEDIA = "media"

    /**
     * The files of a share that are taken in, by [keeps]. [offered] is EXTRA_STREAM's list as the sender built it: below Android 14 IntentCompat hands it
     * back without checking its items, so anything in it that isn't a Uri is dropped here, as a refused file is. Stops once [enough] are kept, so files
     * past those are never asked about.
     */
    fun kept(offered: List<*>, ownAuthority: String, sdk: Int, enough: Int, facts: (Uri) -> SharedFileFacts): List<Uri> =
        offered.asSequence().filterIsInstance<Uri>().filter { uri -> keeps(SharedAddress.of(uri), ownAuthority, sdk, facts(uri)) }.take(enough).toList()

    /** Whether any file of a share is asked about ([asks]): one that isn't can be sorted at once, with no call into Android. */
    fun asksAbout(offered: List<*>, ownAuthority: String, sdk: Int): Boolean =
        offered.filterIsInstance<Uri>().any { asks(SharedAddress.of(it), ownAuthority, sdk) }

    /**
     * Whether a shared file is taken in. Only content: a file path would be read with this app's own rights. This app's own share (a photo shared from
     * the viewer, back into another conversation) comes through its own FileProvider, which reaches only the media and camera folders; refused whole, a
     * photo shared from Message Link to Message Link would arrive as nothing.
     *
     * From Android 15 a contacts file, one of this app's own shared folders and a photo this app saved are taken only if the sender could read them
     * ([SharedFileFacts.senderReads]). Android answers yes for this app's own share back into itself, the FileProvider being its own, and for an app
     * this app shared the file with, which holds a grant for it. A gallery sharing a photo Message Link saved is answered no and refused: Android's
     * answer counts a provider's declared read permission and the sender's own uri grants, not READ_MEDIA_*, which MediaStore checks inside itself.
     * For the same reason any other MediaStore file is taken without asking the sender (on the Android 17 emulator asking refused every one a gallery
     * shared): this app reads another app's row only through the grant the share carries, which Android gives only when the sender could read it.
     *
     * Asked from Android 15 only, where that call arrived. Android 14's Activity.getLaunchedFromUid names the sender only when it opted in
     * (ActivityOptions.setShareIdentityEnabled) and only for the activity's first launch, so asking with it would refuse most contact cards shared from
     * other apps. Before 15 these files are taken as before.
     */
    fun keeps(address: SharedAddress, ownAuthority: String, sdk: Int, facts: SharedFileFacts): Boolean {
        val provider = providerOf(address) ?: return false
        if (provider == ownAuthority && address.folder !in OWN_SHARED) return false
        if (!asks(address, ownAuthority, sdk)) return true
        return when (provider) {
            MEDIA -> !facts.savedHere() || facts.senderReads()
            else -> facts.senderReads()
        }
    }

    /** Whether [keeps] asks Android about a file ([SharedFileFacts]): from Android 15, a contacts file, one of this app's own shared folders, and any MediaStore file. */
    fun asks(address: SharedAddress, ownAuthority: String, sdk: Int): Boolean {
        if (sdk < Build.VERSION_CODES.VANILLA_ICE_CREAM) return false
        val provider = providerOf(address) ?: return false
        return provider in CONTACTS || provider == MEDIA || provider == ownAuthority && address.folder in OWN_SHARED
    }

    /** The provider Android opens for a content address. A user in front ("0@com.android.contacts") names the same one (ContentProvider.getAuthorityWithoutUserId). */
    private fun providerOf(address: SharedAddress): String? =
        if (address.scheme != ContentResolver.SCHEME_CONTENT) null else address.authority?.substringAfterLast('@')
}
