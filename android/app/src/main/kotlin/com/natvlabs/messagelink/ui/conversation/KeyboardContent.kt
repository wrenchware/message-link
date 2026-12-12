package com.natvlabs.messagelink.ui.conversation

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import androidx.compose.runtime.Composable
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.platform.InterceptPlatformTextInput
import androidx.compose.ui.platform.PlatformTextInputMethodRequest
import java.io.ByteArrayOutputStream

// Pictures from the keyboard (Gboard's GIF and sticker tabs): what the composer tells the keyboard it takes, and a moving picture made a GIF before it
// joins the send, since a GIF is what every service animates (Messenger sends image/gif as its looping video; anything else of image/ goes as a still).

/**
 * The types the composer's field names to the keyboard, GIF first. Compose's contentReceiver names its own fixed list (any
 * type, any image, any video) and has no way to change it, so [KeyboardPictures] puts this one in its place when the field's
 * connection is made. Gboard (17.2 on an emulator) commits the same either way: a GIF, or an animated sticker, as image/gif,
 * a still sticker as image/png, never WebP or MP4, and its GIF tab is greyed out unless image/gif is taken. Naming GIF
 * first, rather than leaving a wildcard first, is for keyboards that take the field's first type their picture comes in;
 * the wildcards after it keep everything Compose's list took.
 */
val KEYBOARD_TYPES = arrayOf("image/gif", "image/png", "image/webp", "image/jpeg", "image/*", "video/*")

/** Debug builds only: pictures handed in by adb as if the keyboard had committed them (DebugKeyboardReceiver), with the types its clip would name. */
object KeyboardHook {
    val received = kotlinx.coroutines.flow.MutableSharedFlow<Pair<List<android.net.Uri>, List<String>>>(extraBufferCapacity = 4)
}

/**
 * Around the composer: the field's connection to the keyboard made as Compose makes it, then the types it takes named as [KEYBOARD_TYPES]. Only a field
 * that takes content at all (one with a contentReceiver, which names types) is touched.
 */
@OptIn(ExperimentalComposeUiApi::class)
@Composable
fun KeyboardPictures(content: @Composable () -> Unit) {
    InterceptPlatformTextInput(
        interceptor = { request, next ->
            next.startInputMethod(object : PlatformTextInputMethodRequest {
                override fun createInputConnection(outAttributes: EditorInfo): InputConnection {
                    val connection = request.createInputConnection(outAttributes)
                    if (outAttributes.contentMimeTypes != null) outAttributes.contentMimeTypes = KEYBOARD_TYPES
                    return connection
                }
            })
        },
        content = content,
    )
}

/** The largest side a GIF made here has: a keyboard's GIFs are smaller already (Tenor's are under 500), and every pixel costs every frame. */
private const val GIF_SIDE = 480

/** The most a GIF made here may weigh; past it, it is made again smaller, and at the smallest step the WebP goes as it came. */
private const val GIF_BYTES = 8L * 1024 * 1024

/** The most frames a GIF made here draws: a keyboard's are a few seconds long. */
private const val GIF_FRAMES = 600

/**
 * An animated WebP drawn again as a GIF: each frame decoded on its own by Android's still decoder, laid on the canvas as WebP's decoder lays it, and
 * written at [GIF_SIDE] or smaller until it weighs under [GIF_BYTES]. Null when it cannot be (not an animated WebP, a frame that will not decode, too
 * large), and the WebP then goes as it is.
 */
fun webpAsGif(bytes: ByteArray): ByteArray? {
    val animation = demuxWebp(bytes)?.takeIf { it.frames.size in 2..GIF_FRAMES } ?: return null
    var side = minOf(GIF_SIDE, maxOf(animation.width, animation.height))
    // The first try is at the size it is, however small: otherwise a sticker under 120 px would go as a WebP, never tried at all.
    while (true) {
        val scale = side.toDouble() / maxOf(animation.width, animation.height)
        val w = maxOf(1, Math.round(animation.width * scale).toInt())
        val h = maxOf(1, Math.round(animation.height * scale).toInt())
        val out = ByteArrayOutputStream()
        val writer = GifWriter(out, w, h, animation.loops)
        val small = if (w != animation.width || h != animation.height) IntArray(w * h) else null
        var tooLarge = false
        // Too large already, the rest of its frames are not decoded: the next try starts again smaller.
        val drawn = compositeWebp(animation, ::decodeFrame) { canvas, duration ->
            if (small != null) scaleDown(canvas, animation.width, animation.height, small, w, h)
            writer.frame(small ?: canvas, duration)
            tooLarge = out.size() > GIF_BYTES
            !tooLarge
        }
        if (!drawn) return null
        if (!tooLarge) { writer.finish(); return out.toByteArray() }
        side = side * 3 / 4
        if (side < 120) return null
    }
}

private fun decodeFrame(frame: WebpFrame): IntArray? {
    val options = BitmapFactory.Options().apply { inPreferredConfig = Bitmap.Config.ARGB_8888; inPremultiplied = false }
    val bitmap = BitmapFactory.decodeByteArray(frame.still, 0, frame.still.size, options) ?: return null
    try {
        if (bitmap.width != frame.width || bitmap.height != frame.height) return null
        return IntArray(frame.width * frame.height).also { bitmap.getPixels(it, 0, frame.width, 0, 0, frame.width, frame.height) }
    } finally {
        bitmap.recycle()
    }
}

/**
 * What the keyboard handed over, in one line of fixed fields (no names, no addresses): the type its provider gave, the types its clip named, the
 * signature of the bytes, whether they move, their size, and what goes on (the type sent, and whether it was drawn again as a GIF).
 */
fun keyboardLine(provider: String?, clip: List<String>, bytes: ByteArray, sent: String, converted: Boolean, sentBytes: Int, ms: Long): String {
    val kind = PictureKind.of(bytes)
    return "keyboard content provider=${provider ?: "none"} clip=${clip.joinToString(",").ifEmpty { "none" }} sniffed=${kind?.name?.lowercase() ?: "unknown"} " +
        "animated=${if (isAnimated(bytes, kind)) "yes" else "no"} bytes=${bytes.size} sent=$sent converted=${if (converted) "gif" else "no"} sent_bytes=$sentBytes ms=$ms"
}
