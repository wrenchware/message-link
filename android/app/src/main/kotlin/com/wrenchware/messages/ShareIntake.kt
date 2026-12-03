package com.wrenchware.messages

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
 * Which files another app's share (EXTRA_STREAM) Message Link takes in (MainActivity.shared). Each is read with this app's own rights (readPicked):
 * the grant the share carries, and also whatever this app's own permissions reach. Of those, only READ_CONTACTS reaches another app's files, so a
 * contact's card is the file a sender could pass on without being able to read it itself.
 */
internal object ShareIntake {
    /** The folders this app's FileProvider hands out (res/xml/shared_files.xml), by the names its uris carry: the only own files a share may bring back in. */
    private val OWN_SHARED = setOf("media", "camera")

    /** The contacts provider's names (ContactsProvider2, readPermission READ_CONTACTS): the one provider this app reads by a permission of its own. */
    private val CONTACTS = setOf("com.android.contacts", "contacts")

    /**
     * The files of a share that are taken in, by [keeps]. [offered] is EXTRA_STREAM's list as the sender built it: below Android 14 IntentCompat hands it
     * back without checking its items, so anything in it that isn't a Uri is dropped here, as a refused file is.
     */
    fun kept(offered: List<*>, ownAuthority: String, sdk: Int, senderReads: (Uri) -> Boolean): List<Uri> =
        offered.filterIsInstance<Uri>().filter { uri -> keeps(SharedAddress.of(uri), ownAuthority, sdk) { senderReads(uri) } }

    /**
     * Whether a shared file is taken in. Only content: a file path would be read with this app's own rights. This app's own share (a photo shared from
     * the viewer, back into another conversation) comes through its own FileProvider, which reaches only the media and camera folders; refused whole, a
     * photo shared from Message Link to Message Link would arrive as nothing. A contacts file is taken only if the sender could read it ([senderReads]).
     * Any other app's file this app reads only through the share's grant, which Android gives only when the sender could read the file.
     *
     * Only contacts files are asked about, because Android's answer (ComponentCaller.checkContentUriPermission) counts a provider's declared read
     * permission and the sender's own uri grants, not a permission a provider checks inside itself. MediaStore checks READ_MEDIA_* inside, so a gallery
     * or file app sharing the photos it reads is answered no; on the Android 17 emulator every MediaStore file such an app shared was refused.
     *
     * Asked from Android 15 only, where that call arrived. Android 14's Activity.getLaunchedFromUid names the sender only when it opted in
     * (ActivityOptions.setShareIdentityEnabled) and only for the activity's first launch, so asking with it would refuse most contact cards shared from
     * other apps. Before 15 a contacts file is taken as before.
     */
    fun keeps(address: SharedAddress, ownAuthority: String, sdk: Int, senderReads: () -> Boolean): Boolean {
        if (address.scheme != ContentResolver.SCHEME_CONTENT) return false
        // The provider Android opens for this address: a user in front ("0@com.android.contacts") names the same one (ContentProvider.getAuthorityWithoutUserId).
        val provider = address.authority?.substringAfterLast('@') ?: return false
        return when {
            provider == ownAuthority -> address.folder in OWN_SHARED
            provider in CONTACTS && sdk >= Build.VERSION_CODES.VANILLA_ICE_CREAM -> senderReads()
            else -> true
        }
    }
}
