package com.natvlabs.messagelink.ui.conversation

import android.annotation.SuppressLint
import android.content.Context
import android.content.res.Configuration
import android.net.Uri
import android.os.Build
import android.os.ext.SdkExtensions
import android.widget.photopicker.EmbeddedPhotoPickerFeatureInfo
import androidx.annotation.RequiresApi
import androidx.annotation.RequiresExtension
import androidx.activity.compose.BackHandler
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.Orientation
import androidx.compose.foundation.gestures.draggable
import androidx.compose.foundation.gestures.rememberDraggableState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.core.content.FileProvider
import androidx.photopicker.compose.EmbeddedPhotoPicker
import androidx.photopicker.compose.EmbeddedPhotoPickerState
import androidx.photopicker.compose.rememberEmbeddedPhotoPickerState
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.LocalDark
import kotlinx.coroutines.channels.Channel
import java.io.File
import java.time.LocalDateTime
import java.time.format.DateTimeFormatter

/**
 * Whether this phone has Android's embedded photo picker, the one Google Messages shows under its camera: Android 14 with SDK extension 15, which
 * Google Play system updates bring. It needs no permission: the phone's own picker draws the photos, and the app sees only those tapped.
 */
val embeddedPickerAvailable: Boolean =
    Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE && SdkExtensions.getExtensionVersion(Build.VERSION_CODES.UPSIDE_DOWN_CAKE) >= 15

/**
 * The photos and videos tapped in the camera and photos screen for the next send: each one's picker uri with the file read from it, and those still being read.
 * The screen keeps it beside its attached files, so a chip taken away, a send or a voice message clears the matching check in the picker.
 */
@Stable
class GalleryPicks {
    val read = mutableStateMapOf<Uri, OutgoingFile>()
    val reading = mutableStateMapOf<Uri, Unit>()
    /** Uris whose checks the open picker should clear; sent while it is closed, they wait and do nothing to the next one (a new session). */
    data class Unpick(val generation: Int, val uris: List<Uri>)
    val unpick = Channel<Unpick>(Channel.UNLIMITED)
    /** A new picker state each time the old one's checks no longer match what is attached: its own record changes only by the picker's taps. */
    var generation by mutableIntStateOf(0)
    val wanted: Set<Uri> get() = read.keys + reading.keys

    fun clearChecks(uris: List<Uri>) { unpick.trySend(Unpick(generation, uris)) }

    /** Forgets the picks whose files are no longer attached, and asks the picker to clear their checks. */
    fun keepOnly(attached: List<OutgoingFile>) {
        val gone = read.filterValues { file -> attached.none { it === file } }.keys.toList()
        if (gone.isEmpty()) return
        gone.forEach { read.remove(it) }
        clearChecks(gone)
    }
}

/**
 * The picker's state, kept by the composer while the panel comes and goes so the checks are there again when it reopens. [onPicked] hears only uris
 * not already picked: a reopened session hands the earlier ones over again.
 */
@SuppressLint("NewApi")
@RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
@RequiresExtension(extension = Build.VERSION_CODES.UPSIDE_DOWN_CAKE, version = 15)
@Composable
fun rememberGalleryState(picks: GalleryPicks, onPicked: (List<Uri>) -> Unit, onUnpicked: (List<Uri>) -> Unit, onFailed: () -> Unit, onDone: () -> Unit): EmbeddedPhotoPickerState {
    val initial = remember(picks.generation) { picks.wanted }
    return rememberEmbeddedPhotoPickerState(
        picks.generation,
        initialMediaSelection = initial,
        onUriPermissionGranted = { uris -> uris.filter { it !in picks.wanted }.takeIf { it.isNotEmpty() }?.let(onPicked) },
        onUriPermissionRevoked = onUnpicked,
        onSessionError = { onFailed() },
        // The picker's own Done, shown once it has the whole panel: without this it does nothing and the panel stays open.
        onSelectionComplete = onDone,
    )
}

@RequiresApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
@RequiresExtension(extension = Build.VERSION_CODES.UPSIDE_DOWN_CAKE, version = 15)
@Composable
internal fun Recent(state: EmbeddedPhotoPickerState, picks: GalleryPicks, expanded: Boolean, modifier: Modifier) {
    // Told when it has the panel, so it shows its own fuller view (its albums) as Google Messages' does.
    LaunchedEffect(state, expanded) { runCatching { state.isExpanded = expanded } }
    val dark = LocalDark.current
    val accent = MaterialTheme.colorScheme.primary
    val info = remember(dark, accent) {
        EmbeddedPhotoPickerFeatureInfo.Builder()
            .setMimeTypes(listOf("image/*", "video/*"))
            .setMaxSelectionLimit(MAX_PICKED)
            // A number on each check, in the order tapped, as Google Messages'.
            .setOrderedSelection(true)
            // The app's own light or dark (Settings may differ from the phone's).
            .setThemeNightMode(if (dark) Configuration.UI_MODE_NIGHT_YES else Configuration.UI_MODE_NIGHT_NO)
            .apply {
                // The picker takes only opaque accents between 5% and 90% luminance, and refuses others; its own blue then.
                if (accent.luminance() in 0.05f..0.9f) runCatching { setAccentColor(android.graphics.Color.pack(accent.copy(alpha = 1f).toArgb())) }
            }
            .build()
    }
    // Checks the screen took away (a chip removed, a send) cleared in the picker too, while it is open.
    LaunchedEffect(state) {
        for (request in picks.unpick) {
            // A closed session can leave a deselection queued. Its replacement was started with the right checks already; a late callback from the
            // old request could otherwise revoke a photo picked again in this session.
            if (request.generation == picks.generation) runCatching { state.deselectUris(request.uris) }
        }
    }
    // The picker draws in a surface of its own above the window, so it is not rounded or clipped here: its own grid has its own corners.
    EmbeddedPhotoPicker(state = state, embeddedPhotoPickerFeatureInfo = info, modifier = modifier.testTag("gallery.recent"))
}

/**
 * Where the app's own camera (InAppCamera.kt) puts a photo or clip for the composer: the app's cache, read in through the app's FileProvider
 * (res/xml/shared_files.xml) as a picked file is, then removed.
 */
object CameraShots {
    private const val FOLDER = "camera"

    /** A new file for a photo or clip, named as the phone's camera names them; the in-app camera (InAppCamera.kt) writes it itself. */
    fun file(context: Context, extension: String): File {
        val folder = File(context.cacheDir, FOLDER).apply { mkdirs() }
        // Anything a camera left behind (the app closed while it was open) goes after a day.
        folder.listFiles()?.filter { System.currentTimeMillis() - it.lastModified() > 24L * 60 * 60 * 1000 }?.forEach { it.delete() }
        val stem = (if (extension == "mp4") "VID_" else "IMG_") + LocalDateTime.now().format(DateTimeFormatter.ofPattern("yyyyMMdd_HHmmss"))
        // Two photos in one second from the viewfinder each keep a name of their own.
        return generateSequence(1) { it + 1 }.map { n -> File(folder, if (n == 1) "$stem.$extension" else "${stem}_$n.$extension") }.first { !it.exists() }
    }

    fun uriOf(context: Context, file: File): Uri = FileProvider.getUriForFile(context, context.packageName + ".files", file)

    fun remove(context: Context, uri: Uri) {
        uri.lastPathSegment?.let { File(File(context.cacheDir, FOLDER), it).delete() }
    }
}
