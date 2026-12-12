package com.natvlabs.messagelink.ui.conversation

import java.io.ByteArrayOutputStream
import java.io.OutputStream

// What a picture's own bytes say about it, and an animated WebP drawn again as a GIF (KeyboardContent). Plain Kotlin, so the JVM tests reach all of it;
// only the decoding of each WebP frame is Android's (BitmapFactory), handed in.

/** A picture's kind by its signature, whatever its name or its provider says. */
enum class PictureKind(val type: String, val extension: String) {
    Gif("image/gif", "gif"), Png("image/png", "png"), Jpeg("image/jpeg", "jpg"), Webp("image/webp", "webp");

    companion object {
        fun of(bytes: ByteArray): PictureKind? {
            fun starts(vararg b: Int) = bytes.size >= b.size && b.indices.all { bytes[it] == b[it].toByte() }
            return when {
                // GIF87a or GIF89a.
                starts(0x47, 0x49, 0x46, 0x38) && bytes.size >= 6 && (bytes[4] == '7'.code.toByte() || bytes[4] == '9'.code.toByte()) && bytes[5] == 'a'.code.toByte() -> Gif
                starts(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A) -> Png
                starts(0xFF, 0xD8, 0xFF) -> Jpeg
                bytes.size >= 12 && starts(0x52, 0x49, 0x46, 0x46) && ascii(bytes, 8) == "WEBP" -> Webp
                else -> null
            }
        }
    }
}

/**
 * The type a file is sent with: a picture's signature wins over what its provider named (a keyboard's provider can say image/png of a GIF, and a GIF sent
 * as anything but image/gif goes to Messenger as a still); anything else keeps the provider's type, and is told from its first bytes only when it has none.
 */
fun typeByContent(named: String?, bytes: ByteArray): String =
    PictureKind.of(bytes)?.type ?: named?.takeIf { it.isNotBlank() && it != "application/octet-stream" } ?: "application/octet-stream"

/** Whether a picture moves: a GIF of more than one frame, a WebP with an animation, an APNG. */
fun isAnimated(bytes: ByteArray, kind: PictureKind? = PictureKind.of(bytes)): Boolean = when (kind) {
    PictureKind.Gif -> gifFrameCount(bytes, stopAt = 2) > 1
    PictureKind.Webp -> riffChunks(bytes).any { it.fourcc == "ANIM" || it.fourcc == "ANMF" || (it.fourcc == "VP8X" && it.size > 0 && bytes[it.start].toInt() and 0x02 != 0) }
    PictureKind.Png -> isApng(bytes)
    else -> false
}

/** A GIF's frames, counted to [stopAt] at most: its image descriptors, walked block by block. */
fun gifFrameCount(b: ByteArray, stopAt: Int = Int.MAX_VALUE): Int {
    if (b.size < 13) return 0
    var at = 13
    val screen = b[10].toInt() and 0xFF
    if (screen and 0x80 != 0) at += 3 * (1 shl ((screen and 7) + 1))
    var frames = 0
    while (at < b.size) {
        when (b[at].toInt() and 0xFF) {
            0x21 -> at = skipSubBlocks(b, at + 2) ?: return frames
            0x2C -> {
                if (at + 10 > b.size) return frames
                if (++frames >= stopAt) return frames
                val image = b[at + 9].toInt() and 0xFF
                at += 10
                if (image and 0x80 != 0) at += 3 * (1 shl ((image and 7) + 1))
                at = skipSubBlocks(b, at + 1) ?: return frames
            }
            else -> return frames
        }
    }
    return frames
}

private fun skipSubBlocks(b: ByteArray, start: Int): Int? {
    var at = start
    while (at < b.size) {
        val length = b[at].toInt() and 0xFF
        at += 1
        if (length == 0) return at
        at += length
    }
    return null
}

// An APNG names its animation (acTL) before its first image data.
private fun isApng(b: ByteArray): Boolean {
    var at = 8
    while (at + 8 <= b.size) {
        val length = be32(b, at)
        val type = ascii(b, at + 4)
        if (type == "acTL") return true
        // A length past the end (a damaged or cut-off file) would carry the place past Int's end and read from before the start.
        if (type == "IDAT" || length < 0 || length > b.size - at - 12) return false
        at += 12 + length
    }
    return false
}

class RiffChunk(val fourcc: String, val start: Int, val size: Int) {
    /** Where the chunk's header begins, and where the next one does (a chunk of odd size is padded to even). */
    val head get() = start - 8
    val end get() = start + size + (size and 1)
}

/** The chunks of a RIFF file (a WebP) from [from] to [until], stopping at the first that runs past the end. */
fun riffChunks(b: ByteArray, from: Int = 12, until: Int = b.size): List<RiffChunk> {
    val chunks = mutableListOf<RiffChunk>()
    var at = from
    while (at + 8 <= until) {
        val size = le32(b, at + 4)
        if (size < 0 || size > until - at - 8) break
        chunks += RiffChunk(ascii(b, at), at + 8, size)
        at += 8 + size + (size and 1)
    }
    return chunks
}

/** One frame of an animated WebP: where it sits on the canvas, how long it shows, and its picture as a WebP file of its own. */
class WebpFrame(val x: Int, val y: Int, val width: Int, val height: Int, val durationMs: Int, val blend: Boolean, val disposeToBackground: Boolean, val still: ByteArray)

class WebpAnimation(val width: Int, val height: Int, val loops: Int, val frames: List<WebpFrame>)

/** An animated WebP taken apart (the container's own layout, WebP's RIFF specification); null when it is not one. */
fun demuxWebp(b: ByteArray): WebpAnimation? {
    if (PictureKind.of(b) != PictureKind.Webp) return null
    val chunks = riffChunks(b)
    val header = chunks.firstOrNull { it.fourcc == "VP8X" }?.takeIf { it.size >= 10 } ?: return null
    val width = le24(b, header.start + 4) + 1
    val height = le24(b, header.start + 7) + 1
    val loops = chunks.firstOrNull { it.fourcc == "ANIM" }?.takeIf { it.size >= 6 }?.let { (b[it.start + 4].toInt() and 0xFF) or ((b[it.start + 5].toInt() and 0xFF) shl 8) } ?: 0
    val frames = chunks.filter { it.fourcc == "ANMF" && it.size >= 16 }.map { frame ->
        val s = frame.start
        val flags = b[s + 15].toInt() and 0xFF
        val fw = le24(b, s + 6) + 1
        val fh = le24(b, s + 9) + 1
        val parts = riffChunks(b, s + 16, frame.start + frame.size)
        val image = parts.firstOrNull { it.fourcc == "VP8 " || it.fourcc == "VP8L" } ?: return null
        val alpha = parts.firstOrNull { it.fourcc == "ALPH" }?.takeIf { image.fourcc == "VP8 " }
        WebpFrame(
            x = le24(b, s) * 2, y = le24(b, s + 3) * 2, width = fw, height = fh, durationMs = le24(b, s + 12),
            blend = flags and 0x02 == 0, disposeToBackground = flags and 0x01 != 0,
            still = stillWebp(b, image, alpha, fw, fh),
        )
    }
    if (frames.isEmpty()) return null
    return WebpAnimation(width, height, loops, frames)
}

// A frame's bitstream as a WebP file a still decoder reads: lossy with its alpha needs the extended header to carry both.
private fun stillWebp(b: ByteArray, image: RiffChunk, alpha: RiffChunk?, width: Int, height: Int): ByteArray {
    val out = ByteArrayOutputStream(image.end - image.head + (alpha?.let { it.end - it.head } ?: 0) + 40)
    out.write("RIFF".toByteArray(Charsets.US_ASCII))
    val body = 4 + (if (alpha != null) 18 + (alpha.end - alpha.head) else 0) + (image.end - image.head)
    writeLe(out, body, 4)
    out.write("WEBP".toByteArray(Charsets.US_ASCII))
    if (alpha != null) {
        out.write("VP8X".toByteArray(Charsets.US_ASCII)); writeLe(out, 10, 4)
        out.write(0x10); out.write(0); out.write(0); out.write(0)
        writeLe(out, width - 1, 3); writeLe(out, height - 1, 3)
        out.write(b, alpha.head, minOf(alpha.end, b.size) - alpha.head)
        if (alpha.end > b.size) out.write(0)
    }
    out.write(b, image.head, minOf(image.end, b.size) - image.head)
    if (image.end > b.size) out.write(0)
    return out.toByteArray()
}

/**
 * Draws an animation's frames on its canvas in turn, as WebP's decoder does (blending each over what is there or replacing it, and clearing a frame's
 * place after it when it asks), and hands each finished canvas to [each] with how long it shows. [decode] turns a frame's still into its pixels (ARGB,
 * not premultiplied, the frame's own size). The canvas is reused: [each] must not keep it, and says false to stop there (no frame after it is decoded).
 * False when a frame could not be decoded.
 */
fun compositeWebp(animation: WebpAnimation, decode: (WebpFrame) -> IntArray?, each: (IntArray, Int) -> Boolean): Boolean {
    val w = animation.width
    val h = animation.height
    val canvas = IntArray(w * h)
    var clear: WebpFrame? = null
    for (frame in animation.frames) {
        clear?.let { done -> for (y in done.y until minOf(h, done.y + done.height)) java.util.Arrays.fill(canvas, y * w + done.x.coerceAtMost(w), y * w + minOf(w, done.x + done.width), 0) }
        val pixels = decode(frame) ?: return false
        if (pixels.size < frame.width * frame.height) return false
        for (fy in 0 until frame.height) {
            val y = frame.y + fy
            if (y >= h) break
            for (fx in 0 until frame.width) {
                val x = frame.x + fx
                if (x >= w) break
                val src = pixels[fy * frame.width + fx]
                canvas[y * w + x] = if (frame.blend) over(src, canvas[y * w + x]) else src
            }
        }
        if (!each(canvas, frame.durationMs)) return true
        clear = frame.takeIf { it.disposeToBackground }
    }
    return true
}

// Source over destination, neither premultiplied.
private fun over(src: Int, dst: Int): Int {
    val sa = src ushr 24
    if (sa == 255) return src
    if (sa == 0) return dst
    val da = dst ushr 24
    val dw = da * (255 - sa) / 255
    val oa = sa + dw
    fun mix(shift: Int) = ((((src shr shift) and 0xFF) * sa + ((dst shr shift) and 0xFF) * dw) / oa) and 0xFF
    return (oa shl 24) or (mix(16) shl 16) or (mix(8) shl 8) or mix(0)
}

/** [src] (sw by sh, ARGB) averaged down into [out] (dw by dh): each pixel of the result is the mean of the source pixels it covers, weighted by alpha. */
fun scaleDown(src: IntArray, sw: Int, sh: Int, out: IntArray, dw: Int, dh: Int) {
    for (y in 0 until dh) {
        val y0 = y * sh / dh
        val y1 = maxOf(y0 + 1, (y + 1) * sh / dh)
        for (x in 0 until dw) {
            val x0 = x * sw / dw
            val x1 = maxOf(x0 + 1, (x + 1) * sw / dw)
            var a = 0L; var r = 0L; var g = 0L; var bl = 0L
            for (sy in y0 until y1) for (sx in x0 until x1) {
                val p = src[sy * sw + sx]
                val pa = (p ushr 24).toLong()
                a += pa; r += ((p shr 16) and 0xFF) * pa; g += ((p shr 8) and 0xFF) * pa; bl += (p and 0xFF) * pa
            }
            val n = (y1 - y0) * (x1 - x0)
            out[y * dw + x] = if (a == 0L) 0 else (((a / n).toInt() shl 24) or ((r / a).toInt() shl 16) or ((g / a).toInt() shl 8) or (bl / a).toInt())
        }
    }
}

/**
 * Writes an animated GIF: GIF89a, looping [loops] times (0 for ever), each frame the whole canvas with its own palette of at most 256 colors (median
 * cut), anything under half opaque transparent, and no dithering, which would only add noise that moves from frame to frame.
 */
class GifWriter(private val out: OutputStream, private val width: Int, private val height: Int, loops: Int) {
    private val indices = ByteArray(width * height)
    private val nearest = IntArray(1 shl 18) { -1 }
    private val touched = IntArray(width * height)
    private val counts = IntArray(1 shl 18)
    private var carry = 0.0

    init {
        out.write("GIF89a".toByteArray(Charsets.US_ASCII))
        writeLe(out, width, 2); writeLe(out, height, 2)
        out.write(0); out.write(0); out.write(0)
        out.write(byteArrayOf(0x21, 0xFF.toByte(), 0x0B)); out.write("NETSCAPE2.0".toByteArray(Charsets.US_ASCII))
        out.write(byteArrayOf(3, 1)); writeLe(out, loops.coerceIn(0, 0xFFFF), 2); out.write(0)
    }

    fun frame(argb: IntArray, durationMs: Int) {
        val (palette, transparent) = palette(argb)
        // Each frame's time in hundredths, the rounding carried on so the whole keeps its length; under two, viewers would show it slower.
        val exact = durationMs / 10.0 + carry
        val delay = maxOf(2, Math.round(exact).toInt())
        carry = exact - delay
        // Restored to the background after it shows: every frame is the whole canvas, so one with clear pixels never shows the last through them.
        out.write(byteArrayOf(0x21, 0xF9.toByte(), 4, ((2 shl 2) or (if (transparent) 1 else 0)).toByte()))
        writeLe(out, delay, 2); out.write(0); out.write(0)
        var bits = 1
        while ((1 shl bits) < palette.size) bits++
        out.write(0x2C); writeLe(out, 0, 2); writeLe(out, 0, 2); writeLe(out, width, 2); writeLe(out, height, 2)
        out.write(0x80 or (bits - 1))
        for (i in 0 until (1 shl bits)) { val c = palette.getOrElse(i) { 0 }; out.write((c shr 16) and 0xFF); out.write((c shr 8) and 0xFF); out.write(c and 0xFF) }
        var used = 0
        for (i in argb.indices) {
            val p = argb[i]
            if (transparent && (p ushr 24) < 128) { indices[i] = 0; continue }
            val key = code18(p)
            var index = nearest[key]
            if (index < 0) { index = closest(palette, if (transparent) 1 else 0, p); nearest[key] = index; touched[used++] = key }
            indices[i] = index.toByte()
        }
        for (i in 0 until used) nearest[touched[i]] = -1
        lzw(indices, maxOf(2, bits), out)
    }

    fun finish() { out.write(0x3B); out.flush() }

    // Median cut over the frame's colors at six bits a channel: the box with the most pixels times its widest side is split at its weighted median
    // until there are 256 (255 and a clear one when the frame has clear pixels).
    private fun palette(argb: IntArray): Pair<IntArray, Boolean> {
        var transparent = false
        val distinct = ArrayList<Int>()
        for (p in argb) {
            if ((p ushr 24) < 128) { transparent = true; continue }
            val key = code18(p)
            if (counts[key]++ == 0) distinct += key
        }
        val colors = distinct.toIntArray()
        val weights = IntArray(colors.size) { counts[colors[it]] }
        for (key in colors) counts[key] = 0
        val room = if (transparent) 255 else 256
        // Each box's score and widest channel are worked out once, when it is made: worked out again for every box at every split, a frame of many
        // colors cost a few hundred passes over all of them.
        val firsts = IntArray(room); val lasts = IntArray(room); val scores = LongArray(room); val axes = IntArray(room)
        var count = 0
        fun place(i: Int, first: Int, last: Int) {
            firsts[i] = first; lasts[i] = last; scores[i] = 0; axes[i] = 0
            if (first == last) return
            var population = 0L
            val lo = IntArray(3) { 63 }; val hi = IntArray(3)
            for (j in first..last) { population += weights[j]; for (c in 0..2) { val v = channel(colors[j], c); if (v < lo[c]) lo[c] = v; if (v > hi[c]) hi[c] = v } }
            val axis = (0..2).maxBy { hi[it] - lo[it] }
            scores[i] = population * (hi[axis] - lo[axis]); axes[i] = axis
        }
        if (colors.isNotEmpty()) place(count++, 0, colors.size - 1)
        while (count < room) {
            var best = -1; var bestScore = 0L
            for (i in 0 until count) if (scores[i] > bestScore) { bestScore = scores[i]; best = i }
            if (best < 0) break
            val first = firsts[best]; val last = lasts[best]; val axis = axes[best]
            // Sorted on the channel with the place within the box below it, so equal values keep their order (a stable sort) without boxing each one.
            val n = last - first + 1
            val keys = LongArray(n) { k -> (channel(colors[first + k], axis).toLong() shl 32) or k.toLong() }
            keys.sort()
            val sortedColors = IntArray(n) { colors[first + keys[it].toInt()] }
            val sortedWeights = IntArray(n) { weights[first + keys[it].toInt()] }
            sortedColors.copyInto(colors, first); sortedWeights.copyInto(weights, first)
            val total = sortedWeights.sumOf { it.toLong() }
            var running = 0L
            var cut = first
            for (k in 0 until n) { running += sortedWeights[k]; if (running * 2 >= total) { cut = first + k; break } }
            if (cut >= last) cut = last - 1
            place(best, first, cut)
            place(count++, cut + 1, last)
        }
        val boxes = (0 until count).map { firsts[it]..lasts[it] }
        val palette = IntArray(boxes.size + if (transparent) 1 else 0)
        val offset = if (transparent) 1 else 0
        for ((i, box) in boxes.withIndex()) {
            var n = 0L; var r = 0L; var g = 0L; var bl = 0L
            for (j in box) { val w = weights[j].toLong(); n += w; r += expand(channel(colors[j], 0)) * w; g += expand(channel(colors[j], 1)) * w; bl += expand(channel(colors[j], 2)) * w }
            palette[i + offset] = ((r / n).toInt() shl 16) or ((g / n).toInt() shl 8) or (bl / n).toInt()
        }
        return (if (palette.isEmpty()) intArrayOf(0) else palette) to transparent
    }

    private fun closest(palette: IntArray, from: Int, p: Int): Int {
        val r = (p shr 16) and 0xFF; val g = (p shr 8) and 0xFF; val b = p and 0xFF
        var best = from; var bestDistance = Int.MAX_VALUE
        for (i in from until palette.size) {
            val c = palette[i]
            val dr = ((c shr 16) and 0xFF) - r; val dg = ((c shr 8) and 0xFF) - g; val db = (c and 0xFF) - b
            val d = dr * dr * 3 + dg * dg * 4 + db * db * 2
            if (d < bestDistance) { bestDistance = d; best = i }
        }
        return best
    }
}

private fun code18(p: Int) = (((p shr 18) and 0x3F) shl 12) or (((p shr 10) and 0x3F) shl 6) or ((p shr 2) and 0x3F)
private fun channel(code: Int, c: Int) = (code shr (12 - 6 * c)) and 0x3F
private fun expand(v: Int) = (v shl 2) or (v shr 4)

// GIF's variable-length LZW, as giflib and every encoder since Poskanzer's write it: a clear code first, the code width growing once the next free
// code doesn't fit, and a clear code when the table holds 4096.
private fun lzw(indices: ByteArray, minCodeSize: Int, out: OutputStream) {
    out.write(minCodeSize)
    val clear = 1 shl minCodeSize
    val end = clear + 1
    val keys = IntArray(8192) { -1 }
    val codes = IntArray(8192)
    val block = ByteArray(255)
    var filled = 0
    var acc = 0L
    var accBits = 0
    var bits = minCodeSize + 1
    var maxCode = (1 shl bits) - 1
    var free = clear + 2
    var clearing = false
    fun emit(code: Int) {
        acc = acc or (code.toLong() shl accBits)
        accBits += bits
        while (accBits >= 8) {
            block[filled++] = acc.toByte()
            acc = acc ushr 8; accBits -= 8
            if (filled == 255) { out.write(255); out.write(block, 0, 255); filled = 0 }
        }
        if (clearing) { bits = minCodeSize + 1; maxCode = (1 shl bits) - 1; clearing = false }
        else if (free > maxCode) { bits++; maxCode = if (bits == 12) 4096 else (1 shl bits) - 1 }
    }
    emit(clear)
    if (indices.isNotEmpty()) {
        var prefix = indices[0].toInt() and 0xFF
        for (i in 1 until indices.size) {
            val k = indices[i].toInt() and 0xFF
            val key = (k shl 12) or prefix
            var slot = (key * -0x61c88647 ushr 19)
            var found = -1
            while (keys[slot] != -1) { if (keys[slot] == key) { found = codes[slot]; break }; slot = (slot + 1) and 8191 }
            if (found >= 0) { prefix = found; continue }
            emit(prefix)
            prefix = k
            if (free < 4096) { keys[slot] = key; codes[slot] = free++ }
            else { java.util.Arrays.fill(keys, -1); free = clear + 2; clearing = true; emit(clear) }
        }
        emit(prefix)
    }
    emit(end)
    if (accBits > 0) { block[filled++] = acc.toByte(); if (filled == 255) { out.write(255); out.write(block, 0, 255); filled = 0 } }
    if (filled > 0) { out.write(filled); out.write(block, 0, filled) }
    out.write(0)
}

private fun ascii(b: ByteArray, at: Int) = if (at + 4 <= b.size) String(b, at, 4, Charsets.US_ASCII) else ""
private fun le24(b: ByteArray, at: Int) = (b[at].toInt() and 0xFF) or ((b[at + 1].toInt() and 0xFF) shl 8) or ((b[at + 2].toInt() and 0xFF) shl 16)
private fun le32(b: ByteArray, at: Int) = le24(b, at) or ((b[at + 3].toInt() and 0xFF) shl 24)
private fun be32(b: ByteArray, at: Int) = ((b[at].toInt() and 0xFF) shl 24) or ((b[at + 1].toInt() and 0xFF) shl 16) or ((b[at + 2].toInt() and 0xFF) shl 8) or (b[at + 3].toInt() and 0xFF)
private fun writeLe(out: OutputStream, value: Int, bytes: Int) { for (i in 0 until bytes) out.write((value shr (8 * i)) and 0xFF) }
