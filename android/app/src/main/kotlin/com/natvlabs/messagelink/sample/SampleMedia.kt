package com.natvlabs.messagelink.sample

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.zip.CRC32
import java.util.zip.DeflaterOutputStream

/**
 * The demo's pictures and recordings (the PC's sample server has the same, SamplePictures.cs and SampleAudio.cs): its people's faces and the photos sent
 * in its conversations, carried in resources/sample-faces and sample-photos (Unsplash License); link cards' pictures, soft two-color gradients made here
 * as PNGs; and a soft hum in syllables, words and phrases as a WAV, so a voicemail plays something real without a recording of anybody and its
 * waveform rises and falls as speech does.
 */
object SampleMedia {
    /** A picture's attachment id: `sample-media:<art>:<width>x<height>`. */
    const val PICTURE = "sample-media:"
    /** A photo in a conversation: `sample-photo:<name>`, carried in resources/sample-photos (Unsplash License). */
    const val PHOTO = "sample-photo:"
    /** A recording's: `sample-audio:<seconds>`. */
    const val AUDIO = "sample-audio:"
    /** Where a face is read from (a participant's avatar): `sample-face:<person>`. */
    const val FACE = "sample-face:"

    /** Whether the sample person [key] has a face; one without is drawn with initials. */
    fun hasFace(key: String) = SampleMedia::class.java.getResource(facePath(key)) != null

    private fun facePath(key: String) = "/sample-faces/$key.jpg"

    private fun face(key: String) = SampleMedia::class.java.getResourceAsStream(facePath(key))?.use { it.readBytes() }

    private fun photo(name: String) = SampleMedia::class.java.getResourceAsStream("/sample-photos/$name.jpg")?.use { it.readBytes() }

    // The phone's sample art, a few warm and cool pairs (ui/conversation/Bubbles.kt's PhotoArt).
    private val art = longArrayOf(0xFF8EC5FC, 0xFFE0C3FC, 0xFF9BE15D, 0xFF00C9A7, 0xFFFAD961, 0xFFF76B1C, 0xFF4FACFE, 0xFF00F2FE, 0xFFF093FB, 0xFFF5576C, 0xFF43E97B, 0xFF38F9D7)

    fun pictureId(art: Int, width: Int, height: Int) = "$PICTURE$art:${width}x$height"

    /** The bytes an attachment id names, drawn [inline] (the longer side 480, as a provider's preview) or whole; null for an id that is none of these. */
    fun bytesOf(id: String?, source: String?, inline: Boolean): ByteArray? {
        if (source != null && source.startsWith(FACE)) return face(source.removePrefix(FACE))
        if (id == null) return null
        if (id.startsWith(PHOTO)) return photo(id.removePrefix(PHOTO))
        if (id.startsWith(AUDIO)) return id.removePrefix(AUDIO).toIntOrNull()?.takeIf { it in 1..600 }?.let(::wav)
        if (!id.startsWith(PICTURE)) return null
        val parts = id.removePrefix(PICTURE).split(':', 'x')
        val (n, width, height) = parts.takeIf { it.size == 3 }?.map { it.toIntOrNull() ?: return null } ?: return null
        if (width !in 1..2048 || height !in 1..2048) return null
        if (!inline) return png(n, width, height)
        val scale = minOf(1.0, 480.0 / maxOf(width, height))
        return png(n, maxOf(1, Math.round(width * scale).toInt()), maxOf(1, Math.round(height * scale).toInt()))
    }

    /** A PNG of [width] by [height] in art [n]'s colors, top left to bottom right. */
    fun png(n: Int, width: Int, height: Int): ByteArray {
        val pair = Math.floorMod(n, art.size / 2)
        val from = art[pair * 2]
        val to = art[pair * 2 + 1]
        val raw = ByteArray((width * 3 + 1) * height)
        val span = maxOf(1, width + height - 2).toDouble()
        for (y in 0 until height) {
            val row = y * (width * 3 + 1)
            for (x in 0 until width) {
                val t = (x + y) / span
                raw[row + 1 + x * 3] = mix(from shr 16, to shr 16, t)
                raw[row + 2 + x * 3] = mix(from shr 8, to shr 8, t)
                raw[row + 3 + x * 3] = mix(from, to, t)
            }
        }
        val out = ByteArrayOutputStream()
        out.write(byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A))
        chunk(out, "IHDR", ByteBuffer.allocate(13).putInt(width).putInt(height).put(8).put(2).put(0).put(0).put(0).array())
        val packed = ByteArrayOutputStream()
        DeflaterOutputStream(packed).use { it.write(raw) }
        chunk(out, "IDAT", packed.toByteArray())
        chunk(out, "IEND", ByteArray(0))
        return out.toByteArray()
    }

    private fun mix(from: Long, to: Long, t: Double): Byte {
        val a = (from and 0xFF).toInt()
        val b = (to and 0xFF).toInt()
        return Math.round(a + (b - a) * t).toInt().toByte()
    }

    private fun chunk(out: ByteArrayOutputStream, type: String, data: ByteArray) {
        out.write(ByteBuffer.allocate(4).putInt(data.size).array())
        val typed = type.toByteArray(Charsets.US_ASCII) + data
        out.write(typed)
        out.write(ByteBuffer.allocate(4).putInt(CRC32().apply { update(typed) }.value.toInt()).array())
    }

    private const val RATE = 8000

    /** [seconds] of a soft two-note chime, each second a note for its first half, the fifth above for the next quarter, then quiet. */
    fun wav(seconds: Int): ByteArray {
        val samples = seconds * RATE
        val wav = ByteBuffer.allocate(44 + samples * 2).order(ByteOrder.LITTLE_ENDIAN)
        wav.put("RIFF".toByteArray()).putInt(36 + samples * 2).put("WAVEfmt ".toByteArray()).putInt(16).putShort(1).putShort(1).putInt(RATE).putInt(RATE * 2)
            .putShort(2).putShort(16).put("data".toByteArray()).putInt(samples * 2)
        val syllables = syllables(seconds)
        var next = 0
        var phase = 0.0
        for (i in 0 until samples) {
            val time = i / RATE.toDouble()
            while (next < syllables.size && time >= syllables[next].end) next++
            var value = 0.0
            val now = syllables.getOrNull(next)
            if (now != null && time >= now.start) {
                // A syllable swells and fades, its pitch falling a little, with two overtones so it hums rather than beeps.
                val x = (time - now.start) / (now.end - now.start)
                phase += 2 * Math.PI * now.pitch * (1 - 0.15 * x) / RATE
                value = Math.sin(Math.PI * x) * now.loudness * (Math.sin(phase) + 0.5 * Math.sin(2 * phase) + 0.25 * Math.sin(3 * phase)) / 1.75 * 0.3
            }
            wav.putShort((value * Short.MAX_VALUE).toInt().toShort())
        }
        return wav.array()
    }

    private class Syllable(val start: Double, val end: Double, val loudness: Double, val pitch: Double)

    // Speech's rhythm, as the sample server's SampleAudio.cs makes it from the same generator: words of one to three syllables with a short gap after each,
    // and a breath after every three to seven words, each phrase louder or softer than the last, so a recording sounds the same every time and on both samples.
    private fun syllables(seconds: Int): List<Syllable> {
        var state = seconds.toLong() + 1
        fun next(): Double { state = (state * 1103515245 + 12345) and 0x7fffffff; return state / 2147483648.0 }
        val syllables = mutableListOf<Syllable>()
        var at = 0.2
        while (at < seconds - 0.4) {
            val phrase = 0.35 + next() * 0.65
            val words = 3 + (next() * 5).toInt()
            var word = 0
            while (word < words && at < seconds - 0.4) {
                repeat(1 + (next() * 3).toInt()) {
                    val length = 0.1 + next() * 0.14
                    syllables += Syllable(at, at + length, phrase * (0.2 + next() * 0.8), 140 + next() * 60)
                    at += length + 0.015
                }
                at += 0.05 + next() * 0.1
                word++
            }
            at += 0.45 + next() * 0.8
        }
        return syllables
    }
}
