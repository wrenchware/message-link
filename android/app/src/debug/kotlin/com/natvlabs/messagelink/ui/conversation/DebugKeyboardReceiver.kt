package com.natvlabs.messagelink.ui.conversation

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.ImageDecoder
import android.graphics.Paint
import android.graphics.drawable.AnimatedImageDrawable
import android.net.Uri
import java.io.ByteArrayOutputStream
import java.io.File

/**
 * A picture handed to the open conversation's composer as if the keyboard had committed it (debug builds only), to try what Gboard does not send on
 * the emulator. With no extras it makes an animated WebP from Android's own WebP encoder (lossless whole frames and lossy frames with alpha at an
 * offset, blended and cleared), checks Android reads it as animated, and hands it over with the clip type image/webp:
 * `adb -s emulator-5572 shell am broadcast -a com.natvlabs.messagelink.DEBUG_KEYBOARD -n com.natvlabs.messagelink.dev/com.natvlabs.messagelink.ui.conversation.DebugKeyboardReceiver`
 * `--es file <name>` hands over that file of the app's cache folder instead, and `--es type <type>` names the clip's type. The GIF the WebP becomes
 * is also left in the cache folder as debug-keyboard.gif, to be read on the PC.
 */
class DebugKeyboardReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        Thread {
            try {
                val cache = context.cacheDir
                val named = intent.getStringExtra("file")
                // A file of the cache folder itself, never a path out of it to another of the app's private files.
                val file = if (named != null) File(cache, named).canonicalFile.takeIf { it.parentFile == cache.canonicalFile } ?: return@Thread else File(cache, "debug-keyboard.webp").also { out ->
                    val webp = animatedWebp()
                    out.writeBytes(webp)
                    val drawable = runCatching { ImageDecoder.decodeDrawable(ImageDecoder.createSource(java.nio.ByteBuffer.wrap(webp))) }.getOrNull()
                    val began = android.os.SystemClock.uptimeMillis()
                    val gif = webpAsGif(webp)
                    gif?.let { File(cache, "debug-keyboard.gif").writeBytes(it) }
                    android.util.Log.i("MessageLink", "debug keyboard webp bytes=${webp.size} android_animated=${drawable is AnimatedImageDrawable} " +
                        "gif_bytes=${gif?.size ?: 0} gif_frames=${gif?.let { gifFrameCount(it) } ?: 0} ms=${android.os.SystemClock.uptimeMillis() - began}")
                }
                val type = intent.getStringExtra("type") ?: if (named == null) "image/webp" else "image/gif"
                KeyboardHook.received.tryEmit(listOf(Uri.fromFile(file)) to listOf(type))
            } finally {
                pending.finish()
            }
        }.start()
    }

    // Twelve frames on a 240 by 180 canvas: even ones whole and lossless (VP8L), odd ones a half-clear 120 by 80 patch at (40, 40), lossy with alpha
    // (ALPH and VP8), blended over the frame before, every other one cleared after it shows.
    private fun animatedWebp(): ByteArray {
        val w = 240
        val h = 180
        val body = ByteArrayOutputStream()
        fun le(v: Int, n: Int) = ByteArray(n) { ((v shr (8 * it)) and 0xFF).toByte() }
        fun chunk(fourcc: String, payload: ByteArray) = fourcc.toByteArray() + le(payload.size, 4) + payload + (if (payload.size % 2 == 1) byteArrayOf(0) else ByteArray(0))
        body.write(chunk("VP8X", byteArrayOf(0x12) + ByteArray(3) + le(w - 1, 3) + le(h - 1, 3)))
        body.write(chunk("ANIM", le(0, 4) + le(0, 2)))
        val paint = Paint(Paint.ANTI_ALIAS_FLAG)
        for (i in 0 until 12) {
            val whole = i % 2 == 0
            val fw = if (whole) w else 120
            val fh = if (whole) h else 80
            val bitmap = Bitmap.createBitmap(fw, fh, Bitmap.Config.ARGB_8888)
            val canvas = Canvas(bitmap)
            if (whole) {
                canvas.drawColor(Color.rgb(20 * i, 80, 200 - 15 * i))
                paint.color = Color.YELLOW
                canvas.drawCircle(20f + 18f * i, 90f, 24f, paint)
            } else {
                paint.color = Color.argb(128, 255, 0, 0)
                canvas.drawRect(0f, 0f, fw.toFloat(), fh.toFloat(), paint)
                paint.color = Color.GREEN
                canvas.drawCircle(60f, 40f, 30f, paint)
            }
            val encoded = ByteArrayOutputStream()
            bitmap.compress(if (whole) Bitmap.CompressFormat.WEBP_LOSSLESS else Bitmap.CompressFormat.WEBP_LOSSY, 80, encoded)
            bitmap.recycle()
            val still = encoded.toByteArray()
            val parts = riffChunks(still).filter { it.fourcc == "ALPH" || it.fourcc == "VP8 " || it.fourcc == "VP8L" }
            val frame = ByteArrayOutputStream()
            val x = if (whole) 0 else 40
            frame.write(le(x / 2, 3) + le(x / 2, 3) + le(fw - 1, 3) + le(fh - 1, 3) + le(80, 3))
            frame.write((if (whole) 0x02 else 0x00) or (if (!whole && i % 4 == 1) 0x01 else 0))
            for (part in parts) frame.write(still, part.head, part.end - part.head)
            body.write(chunk("ANMF", frame.toByteArray()))
        }
        val inner = body.toByteArray()
        return "RIFF".toByteArray() + le(inner.size + 4, 4) + "WEBP".toByteArray() + inner
    }
}
