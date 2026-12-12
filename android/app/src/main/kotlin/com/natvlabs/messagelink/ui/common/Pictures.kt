package com.natvlabs.messagelink.ui.common

import android.graphics.ImageDecoder
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.blur
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.unit.dp
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asAndroidBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.unit.IntSize
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.ui.theme.Grid
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.withContext
import java.nio.ByteBuffer

/** A message's file on the phone (a recording, a clip), read from the server the first time (InboxStore.mediaFile); null where there is no server. */
val LocalMediaFiles = staticCompositionLocalOf<(suspend (Picture) -> java.io.File?)?> { null }

/** A recording to play and draw (InboxStore.recordingOf); null where there is no server. */
val LocalRecordings = staticCompositionLocalOf<(suspend (Picture) -> com.natvlabs.messagelink.model.Recording?)?> { null }

/** Reads a picture the server holds ([Boolean]: the smaller copy a conversation draws); null where there is no server. */
val LocalPictures = staticCompositionLocalOf<(suspend (Picture, Boolean) -> ByteArray?)?> { null }

/**
 * A message's picture from the server, filling its space; the space stays the bubble's quiet colour until it arrives. One decoded before (a row scrolled
 * back, a conversation opened again) is drawn in the row's first frame, from [DecodedPictures]; and while the picture's id changes (a photo sent from here
 * confirmed under the server's id, a preview made whole) the pixels already shown stay until the new ones are ready, rather than the tile going blank.
 * Decoded for the space it is laid out in ([sized]); unsized, at the size a conversation's photo has, so it shares the conversation's copy (the viewer's
 * blurred backdrop).
 */
@Composable
fun RemotePicture(picture: Picture, modifier: Modifier = Modifier, inline: Boolean = true, sized: Boolean = true) {
    val load = LocalPictures.current
    val ready = DecodedPictures.best(picture, inline)
    var shown by remember { mutableStateOf(ready) }
    // The diary's watch on the tile from its first drawn frame, pixels in it or not (LateDraws). Unsized is the viewer's backdrop.
    val first = remember { LateDraws.Tile(video = picture.isVideo, backdrop = !sized) }
    // Not state the tile recomposes on: only the decoding below reads it.
    val box = remember { mutableStateOf(IntSize.Zero) }
    LaunchedEffect(picture.key, inline, sized) {
        val sizes = if (sized) snapshotFlow { box.value }.filter { it.width > 0 && it.height > 0 } else kotlinx.coroutines.flow.flowOf(null)
        // A new size bucket (a rotated phone) asks again; a pixel or two either way does not.
        sizes.distinctUntilChanged { a, b -> a?.let { stepOf(it) } == b?.let { stepOf(it) } }.collectLatest { want ->
            // Held here too, so a picture the cache lets go of while it is on screen stays drawn.
            DecodedPictures.covering(picture, inline, want)?.let { shown = it; return@collectLatest }
            DecodedPictures.prepare(picture, inline, load ?: return@collectLatest, want)?.let { shown = it; return@collectLatest }
            // Nothing read or decoded, and the tile still empty.
            if (shown == null) first.failed()
        }
    }
    val drawn = ready ?: shown
    val follow = followDraws(first, drawn != null)
    // A preview (Google hands one over while its phone fetches the whole photo: the attachment's availability says so) is
    // drawn blurred, as Google Messages draws one, and the whole photo fades in over it when it comes. Stretched sharp, a
    // preview is a pixelated mess that snaps into the photo.
    var previewed by remember { mutableStateOf<ImageBitmap?>(null) }
    if (picture.attachment.availability != null && drawn != null && previewed !== drawn) previewed = drawn
    var under by remember { mutableStateOf<ImageBitmap?>(null) }
    val fade = remember { androidx.compose.animation.core.Animatable(1f) }
    LaunchedEffect(drawn) {
        val blurred = previewed
        if (blurred == null || drawn == null || drawn === blurred) return@LaunchedEffect
        previewed = null
        under = blurred
        fade.snapTo(0f)
        try { fade.animateTo(1f, androidx.compose.animation.core.tween(PREVIEW_FADE_MS)) } finally { under = null }
    }
    Box(modifier.background(MaterialTheme.colorScheme.surfaceContainerHighest).onSizeChanged { box.value = it }.then(follow)) {
        under?.let { Image(it, contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize().blur(PREVIEW_BLUR)) }
        drawn?.let {
            Image(it, contentDescription = null, contentScale = ContentScale.Crop,
                modifier = Modifier.fillMaxSize().then(if (it === previewed) Modifier.blur(PREVIEW_BLUR) else Modifier).graphicsLayer { alpha = fade.value })
        }
    }
}

private val PREVIEW_BLUR = 12.dp
private const val PREVIEW_FADE_MS = 220

/**
 * Pictures already decoded, by picture and size, as the PC keeps them (DecodedImageCache, 64 MiB): a row coming back on screen draws its picture at once
 * instead of an empty tile and then a pop. The least recently drawn go first. Two asking for one picture share its decoding. Each is decoded for the space
 * it fills, by size step ([bucketOf]) rather than to one size for all: a grid's tile, a bubble and an avatar hold what they show and no more. A copy already
 * decoded that covers a space is drawn there rather than decoding another.
 *
 * The viewer's whole photographs are kept apart ([whole]), so one large photo never pushes a conversation's photos out, and are let go of when it closes.
 */
object DecodedPictures {
    /** [whole]: decoded at the picture's own size (or the largest made of it), so no larger copy of it exists to decode. */
    class Decoded(val image: ImageBitmap, val whole: Boolean) {
        val bytes get() = image.asAndroidBitmap().allocationByteCount
        fun covers(want: IntSize) = whole || (image.width >= want.width * COVERED && image.height >= want.height * COVERED)
    }

    // The sizes kept of each picture (its key and copy), to find one already decoded before asking for another.
    private val sizes = HashMap<String, MutableSet<String>>()
    private fun baseOf(key: String) = key.substringBeforeLast('@')

    private class Kept(bytes: Int) : android.util.LruCache<String, Decoded>(bytes) {
        override fun sizeOf(key: String, value: Decoded) = value.bytes
        override fun entryRemoved(evicted: Boolean, key: String, oldValue: Decoded, newValue: Decoded?) {
            if (newValue == null) synchronized(sizes) { sizes[baseOf(key)]?.let { it.remove(key); if (it.isEmpty()) sizes.remove(baseOf(key)) } }
        }
    }
    private val cache = Kept(64 * 1024 * 1024)
    private val whole = Kept(64 * 1024 * 1024)

    // A decoding under way, and how many are waiting for it.
    private class Decoding {
        lateinit var job: kotlinx.coroutines.Deferred<Decoded?>
        var waiters = 0
    }
    private val decoding = HashMap<String, Decoding>()
    // Its own scope, so letting go of the server stops every read still waiting on it.
    @Volatile private var scope = newScope()
    private fun newScope() = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + Dispatchers.Default)

    private fun baseOf(picture: Picture, inline: Boolean) = picture.key + if (inline) "#inline" else "#full"
    private fun keyOf(picture: Picture, inline: Boolean, want: IntSize?) =
        baseOf(picture, inline) + "@" + (want?.let { "${bucketOf(it.width)}x${bucketOf(it.height)}" } ?: "whole")
    private fun keptFor(inline: Boolean) = if (inline) cache else whole

    // The copies of a picture decoded now, the largest first.
    private fun copies(picture: Picture, inline: Boolean): List<Decoded> {
        val keys = synchronized(sizes) { sizes[baseOf(picture, inline)]?.toList() }.orEmpty()
        val kept = keptFor(inline)
        return keys.mapNotNull { kept.get(it) }.sortedByDescending { it.image.width.toLong() * it.image.height }
    }

    /**
     * A copy already decoded elsewhere, handed over as the first frame of the picture under [key] (a conversation's copy): the tile above the field a
     * photo being sent was drawn from, so the collage that replaces it shows the photo at once, as the PC hands its composer's previews over, rather than
     * an empty tile until its own decoding is done. Its own copy, decoded for the tile's size, takes over when ready.
     */
    fun seed(key: String, image: ImageBitmap) {
        val kept = "$key#inline@seed"
        synchronized(sizes) { sizes.getOrPut(baseOf(kept)) { HashSet() }.add(kept) }
        cache.put(kept, Decoded(image, whole = false))
    }

    /** The largest copy of [picture] decoded now, for a first frame drawn before its space is measured; null for none. */
    fun best(picture: Picture, inline: Boolean = true): ImageBitmap? = copies(picture, inline).firstOrNull()?.image

    /** A copy of [picture] decoded now that fills [want] without being stretched ([inline]: a conversation's photo when null); null for none. */
    fun covering(picture: Picture, inline: Boolean, want: IntSize?): ImageBitmap? {
        val space = if (inline) want ?: conversationSize(picture) else null
        return copies(picture, inline).firstOrNull { space == null && it.whole || space != null && it.covers(space) }?.image
    }

    /**
     * The picture decoded for [want] (with [inline], the space it fills, a conversation's photo when null; otherwise the whole photograph), read and
     * decoded now unless a copy that covers it already is (or is being).
     */
    suspend fun prepare(picture: Picture, inline: Boolean, load: suspend (Picture, Boolean) -> ByteArray?, want: IntSize? = null): ImageBitmap? {
        val space = if (inline) want ?: conversationSize(picture) else null
        covering(picture, inline, space)?.let { return it }
        val key = keyOf(picture, inline, space)
        val kept = keptFor(inline)
        val entry = synchronized(decoding) {
            (decoding[key] ?: Decoding().also { started ->
                started.job = scope.async(start = kotlinx.coroutines.CoroutineStart.LAZY) {
                    try {
                        val bytes = load(picture, inline) ?: return@async null
                        // Decoded for the size step, so every space within it shares the one copy.
                        val step = space?.let { stepOf(it) }
                        decodeCovering(bytes, step, if (inline) INLINE_MAX else FULL_SIDE, if (inline) "inline" else "whole")?.also {
                            synchronized(sizes) { sizes.getOrPut(baseOf(key)) { HashSet() }.add(key) }
                            kept.put(key, it)
                        }
                    } finally {
                        synchronized(decoding) { if (decoding[key] === started) decoding.remove(key) }
                    }
                }
                decoding[key] = started
                started.job.start()
            }).also { it.waiters++ }
        }
        try {
            return entry.job.await()?.image
        } finally {
            synchronized(decoding) {
                entry.waiters--
                // Nobody waits for it any more (its row scrolled away, the look-ahead moved on): the read stops rather than queue ahead of what is on screen.
                if (entry.waiters == 0 && !entry.job.isCompleted) {
                    entry.job.cancel()
                    if (decoding[key] === entry) decoding.remove(key)
                }
            }
        }
    }

    /** The viewer closed: its whole photographs go (a conversation's copies stay), and what is held is said in sizes only. */
    fun releaseWhole() {
        android.util.Log.i("MessageLink", "pictures held conversation_kb=${cache.size() / 1024} whole_kb=${whole.size() / 1024} faces_kb=${DecodedFaces.size() / 1024}")
        whole.evictAll()
    }

    /** Forgets every picture and stops every read: the server was forgotten, and a read waiting on its connection would wait for ever. */
    fun clear() {
        cache.evictAll()
        whole.evictAll()
        DecodedFaces.clear()
        synchronized(decoding) { decoding.clear() }
        scope.cancel()
        scope = newScope()
    }

    /**
     * Default for an unmeasured single photo. The look-ahead passes the actual bubble or tile's size so groups do not decode at this larger size.
     */
    private fun conversationSize(picture: Picture): IntSize {
        val width = (Grid.photo.value * android.content.res.Resources.getSystem().displayMetrics.density).toInt()
        val w = picture.attachment.width ?: 0.0
        val h = picture.attachment.height ?: 0.0
        val aspect = if (w > 0 && h > 0) (w / h).toFloat() else 4f / 3f
        return photoSpace(width, aspect)
    }

    // A copy this much smaller than its space still draws sharp enough there (the step above it would be half again larger).
    private const val COVERED = 0.95f
}

/**
 * The decoded faces, by person and size step, so an avatar coming back on screen (a list scrolled back, a conversation opened again) draws its face in its
 * first frame without decoding it again. 8 MiB: a few hundred faces at a list's size.
 */
internal object DecodedFaces {
    /** [source]: the server's source this face was read from, when it is known to be current; null for the one kept on the phone, not yet asked about. */
    class Face(val image: ImageBitmap, val source: String?)
    private val cache = object : android.util.LruCache<String, Face>(8 * 1024 * 1024) {
        override fun sizeOf(key: String, value: Face) = value.image.asAndroidBitmap().allocationByteCount
    }
    operator fun get(key: String): Face? = cache.get(key)
    operator fun set(key: String, face: Face) { cache.put(key, face) }
    fun size() = cache.size()
    fun clear() = cache.evictAll()
}

/**
 * The size step at or above [px]: powers of two and the halfway steps between them (… 256, 384, 512, 768, 1024 …), so a picture is decoded at most half
 * again as large as its space on each side, and spaces of nearly the same size share one copy.
 */
fun bucketOf(px: Int): Int {
    var step = 64
    while (step < px && step < FULL_SIDE) step = if (step and (step - 1) == 0) step * 3 / 2 else step / 3 * 4
    return step
}

private fun stepOf(size: IntSize) = IntSize(bucketOf(size.width), bucketOf(size.height))

/** The same aspect clamp as Bubbles, at the available bubble width in pixels. */
internal fun photoSpace(width: Int, aspect: Float): IntSize =
    IntSize(width.coerceAtLeast(1), (width.coerceAtLeast(1) / aspect.coerceAtLeast(0.8f)).toInt().coerceAtLeast(1))

/** The most a conversation's copy is decoded to on its longer side, whatever its space; and the viewer's whole photograph. */
private const val INLINE_MAX = 2048
private const val FULL_SIDE = 4096

/**
 * A picture's bytes as something to draw, turned the way its camera said (a phone's own photo sent from here is the camera's file, often stored on its
 * side) and no larger than [maxSide] on its longer side. Null for bytes that are no picture.
 */
suspend fun decodePicture(bytes: ByteArray, maxSide: Int): ImageBitmap? = decodeCovering(bytes, null, maxSide, "fit")?.image

/**
 * The pictures above the field, decoded for their tiles, by the file each shows: what a send hands to the collage it draws (DecodedPictures.seed), so its
 * photos are there in the frame Send is pressed. Held only while the file is.
 */
object ChipPictures {
    private val kept = java.util.WeakHashMap<Any, ImageBitmap>()
    fun put(file: Any, image: ImageBitmap) = synchronized(kept) { kept[file] = image }
    fun of(file: Any): ImageBitmap? = synchronized(kept) { kept[file] }
}

/** How large a picture above the field is decoded: enough for its tile, and for a collage's tile to draw from until its own copy is ready. */
const val CHIP_PICTURE_SIDE = 512

/**
 * [bytes] decoded just large enough to fill [want] when cropped to it (as ContentScale.Crop draws it), never larger than the picture itself or than
 * [maxSide] on its longer side; the whole picture (within [maxSide]) when [want] is null. Each decoding writes one line of sizes and time, never what it is.
 */
internal suspend fun decodeCovering(bytes: ByteArray, want: IntSize?, maxSide: Int, kind: String): DecodedPictures.Decoded? = withContext(Dispatchers.Default) {
    val began = android.os.SystemClock.uptimeMillis()
    var from = IntSize.Zero
    var whole = false
    runCatching {
        ImageDecoder.decodeBitmap(ImageDecoder.createSource(ByteBuffer.wrap(bytes))) { decoder, info, _ ->
            val width = info.size.width
            val height = info.size.height
            from = IntSize(width, height)
            val limit = minOf(1f, maxSide.toFloat() / maxOf(width, height))
            var scale = want?.let { maxOf(it.width.toFloat() / width, it.height.toFloat() / height) } ?: limit
            if (scale >= limit) { scale = limit; whole = true }
            if (scale < 1f) decoder.setTargetSize(maxOf(1, (width * scale).toInt()), maxOf(1, (height * scale).toInt()))
        }
    }.getOrNull()?.let { bitmap ->
        android.util.Log.i("MessageLink", "picture decoded kind=$kind from=${from.width}x${from.height} to=${bitmap.width}x${bitmap.height} " +
            "space=${want?.let { "${it.width}x${it.height}" } ?: "none"} bytes=${bitmap.allocationByteCount} ms=${android.os.SystemClock.uptimeMillis() - began}")
        DecodedPictures.Decoded(bitmap.asImageBitmap(), whole)
    }
}
