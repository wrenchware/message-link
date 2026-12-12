package com.natvlabs.messagelink.ui.conversation

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import javax.imageio.ImageIO
import javax.imageio.metadata.IIOMetadataNode

/** A keyboard's pictures told by their bytes, and an animated WebP drawn again as a GIF that Java's own GIF reader reads back frame by frame. */
class PictureBytesTest {
    @Test
    fun signaturesWinOverTheProvidersType() {
        val gif = gif(2)
        assertEquals(PictureKind.Gif, PictureKind.of(gif))
        assertEquals("image/gif", typeByContent("image/png", gif))
        assertEquals("image/gif", typeByContent(null, gif))
        assertEquals("image/gif", typeByContent("application/octet-stream", gif))
        assertEquals("image/gif", typeByContent("image/gif", "GIF87a".toByteArray() + ByteArray(20)))
        // GIF8 alone is not a GIF.
        assertNull(PictureKind.of("GIF8xa".toByteArray()))
        val png = byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0)
        assertEquals("image/png", typeByContent("image/jpeg", png))
        assertEquals("image/jpeg", typeByContent("image/png", byteArrayOf(0xFF.toByte(), 0xD8.toByte(), 0xFF.toByte(), 0)))
        assertEquals("image/webp", typeByContent("image/png", animatedWebp(listOf(Frame(0, 0, 2, 2, 100, true, false, 0)), 2, 2)))
        // Anything it does not know keeps the provider's type, and falls back to octet-stream only with none.
        assertEquals("video/mp4", typeByContent("video/mp4", byteArrayOf(0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70)))
        assertEquals("image/heic", typeByContent("image/heic", ByteArray(16)))
        assertEquals("application/octet-stream", typeByContent(null, ByteArray(16)))
    }

    @Test
    fun animationIsTold() {
        assertTrue(isAnimated(gif(3)))
        assertFalse(isAnimated(gif(1)))
        assertEquals(3, gifFrameCount(gif(3)))
        val frames = listOf(Frame(0, 0, 2, 2, 100, true, false, 1), Frame(0, 0, 2, 2, 100, true, false, 2))
        assertTrue(isAnimated(animatedWebp(frames, 2, 2)))
        assertFalse(isAnimated(stillWebp()))
        // An APNG names its animation before its image data.
        val apng = byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A) + pngChunk("IHDR", 13) + pngChunk("acTL", 8) + pngChunk("IDAT", 4)
        val png = byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A) + pngChunk("IHDR", 13) + pngChunk("IDAT", 4)
        assertTrue(isAnimated(apng))
        assertFalse(isAnimated(png))
        // A chunk length that runs past the end (here near Int's top, which can carry the place around to below zero) is no APNG, and no crash.
        val damaged = byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A) + pngChunk("IHDR", 13) +
            byteArrayOf(0x7F, 0xFF.toByte(), 0xFF.toByte(), 0xF8.toByte()) + "tEXt".toByteArray() + ByteArray(16)
        assertFalse(isAnimated(damaged))
    }

    @Test
    fun namesFollowTheType() {
        assertEquals("image.gif", withExtension("image.webp", PictureKind.Gif))
        assertEquals("photo.jpeg", withExtension("photo.jpeg", PictureKind.Jpeg))
        assertEquals("File.gif", withExtension("File", PictureKind.Gif))
        assertEquals("a.GIF", withExtension("a.GIF", PictureKind.Gif))
    }

    @Test
    fun webpIsTakenApart() {
        val frames = listOf(Frame(0, 0, 4, 4, 70, false, false, 1), Frame(2, 2, 2, 2, 40, true, true, 2))
        val animation = demuxWebp(animatedWebp(frames, 4, 4, loops = 3))
        assertNotNull(animation)
        animation!!
        assertEquals(4, animation.width); assertEquals(4, animation.height); assertEquals(3, animation.loops)
        assertEquals(2, animation.frames.size)
        val second = animation.frames[1]
        assertEquals(2, second.x); assertEquals(2, second.y); assertEquals(2, second.width); assertEquals(40, second.durationMs)
        assertTrue(second.blend); assertTrue(second.disposeToBackground)
        assertFalse(animation.frames[0].blend)
        // Each frame's still is a WebP of its own, its bitstream inside.
        assertEquals(PictureKind.Webp, PictureKind.of(second.still))
        assertEquals(2, second.still[second.still.size - 1].toInt())
        assertNull(demuxWebp(stillWebp()))
    }

    @Test
    fun webpBecomesAGifThatPlays() {
        // Red, then a green square over its corner with half-clear blue at the side, then all of it cleared and drawn again in white.
        val frames = listOf(Frame(0, 0, 8, 8, 100, false, false, 1), Frame(4, 4, 4, 4, 50, true, true, 2), Frame(0, 0, 8, 8, 120, true, false, 3))
        val animation = demuxWebp(animatedWebp(frames, 8, 8))!!
        val out = ByteArrayOutputStream()
        val writer = GifWriter(out, 8, 8, animation.loops)
        val drawn = compositeWebp(animation, { frame ->
            val tag = frame.still[frame.still.size - 1].toInt()
            IntArray(frame.width * frame.height) { i ->
                when (tag) {
                    1 -> 0xFFFF0000.toInt()
                    2 -> if (i % frame.width == 0) 0x400000FF else 0xFF00FF00.toInt()
                    else -> 0xFFFFFFFF.toInt()
                }
            }
        }) { canvas, ms -> writer.frame(canvas, ms); true }
        writer.finish()
        assertTrue(drawn)
        // Told to stop (a GIF already too large), no frame after it is decoded.
        var decoded = 0
        assertTrue(compositeWebp(animation, { frame -> decoded++; IntArray(frame.width * frame.height) }) { _, _ -> false })
        assertEquals(1, decoded)
        val gif = out.toByteArray()
        assertEquals(PictureKind.Gif, PictureKind.of(gif))
        assertTrue(isAnimated(gif))
        assertEquals(3, gifFrameCount(gif))
        val reader = ImageIO.getImageReadersByFormatName("gif").next()
        reader.input = ImageIO.createImageInputStream(ByteArrayInputStream(gif))
        assertEquals(3, reader.getNumImages(true))
        val first = reader.read(0)
        assertEquals(0xFFFF0000.toInt(), first.getRGB(0, 0))
        val second = reader.read(1)
        assertEquals(0xFFFF0000.toInt(), second.getRGB(0, 0))
        assertEquals(0xFF00FF00.toInt(), second.getRGB(6, 6))
        // Quarter-opaque blue over red: still mostly red, a little blue.
        val blended = second.getRGB(4, 6)
        assertTrue(Integer.toHexString(blended), (blended shr 16 and 0xFF) > 150 && (blended and 0xFF) > 30)
        assertEquals(0xFFFFFFFF.toInt(), reader.read(2).getRGB(5, 5))
        assertEquals(listOf(10, 5, 12), (0..2).map { delayOf(reader.getImageMetadata(it)) })
    }

    @Test
    fun manyColoursKeepTheirShape() {
        // A smooth sweep of 4096 colours: the palette of 256 keeps every pixel near its own colour, and LZW's table fills and clears more than once.
        val w = 256
        val h = 128
        val out = ByteArrayOutputStream()
        val writer = GifWriter(out, w, h, 0)
        val pixels = IntArray(w * h) { i -> val x = i % w; val y = i / w; (0xFF shl 24) or (x shl 16) or ((y * 2) shl 8) or ((x xor y) and 0xFF) }
        writer.frame(pixels, 40)
        writer.frame(IntArray(w * h) { if (it % 3 == 0) 0 else pixels[it] }, 40)
        writer.finish()
        val reader = ImageIO.getImageReadersByFormatName("gif").next()
        reader.input = ImageIO.createImageInputStream(ByteArrayInputStream(out.toByteArray()))
        val image = reader.read(0)
        var worst = 0
        for (y in 0 until h) for (x in 0 until w) {
            val a = pixels[y * w + x]; val b = image.getRGB(x, y)
            worst = maxOf(worst, (0..2).maxOf { c -> Math.abs(((a shr (8 * c)) and 0xFF) - ((b shr (8 * c)) and 0xFF)) })
        }
        assertTrue("worst channel error $worst", worst < 64)
        val clear = reader.read(1)
        assertEquals(0, clear.getRGB(0, 0) ushr 24)
        assertEquals(0xFF, clear.getRGB(1, 0) ushr 24)
    }

    @Test
    fun scalingAveragesAndKeepsClear() {
        val src = intArrayOf(0xFFFF0000.toInt(), 0xFF0000FF.toInt(), 0, 0)
        val out = IntArray(1)
        scaleDown(src, 2, 2, out, 1, 1)
        // Half the pixels are clear: half opaque, and the colour of the two that are not, evenly.
        assertEquals(0x7F, out[0] ushr 24)
        assertEquals(0x7F, (out[0] shr 16) and 0xFF)
        assertEquals(0x7F, out[0] and 0xFF)
        val clear = IntArray(1)
        scaleDown(IntArray(4), 2, 2, clear, 1, 1)
        assertEquals(0, clear[0])
    }

    private fun delayOf(metadata: javax.imageio.metadata.IIOMetadata): Int {
        val root = metadata.getAsTree("javax_imageio_gif_image_1.0") as IIOMetadataNode
        return (root.getElementsByTagName("GraphicControlExtension").item(0) as IIOMetadataNode).getAttribute("delayTime").toInt()
    }

    // A frame whose bitstream is a stand-in VP8L chunk ending in [tag], which the test's decoder reads to know what to draw.
    private class Frame(val x: Int, val y: Int, val w: Int, val h: Int, val ms: Int, val blend: Boolean, val dispose: Boolean, val tag: Int)

    private fun animatedWebp(frames: List<Frame>, w: Int, h: Int, loops: Int = 0): ByteArray {
        val body = ByteArrayOutputStream()
        body.write(chunk("VP8X", byteArrayOf(0x02) + ByteArray(3) + le(w - 1, 3) + le(h - 1, 3)))
        body.write(chunk("ANIM", ByteArray(4) + le(loops, 2)))
        for (f in frames) {
            val header = le(f.x / 2, 3) + le(f.y / 2, 3) + le(f.w - 1, 3) + le(f.h - 1, 3) + le(f.ms, 3) +
                byteArrayOf(((if (f.blend) 0 else 2) or (if (f.dispose) 1 else 0)).toByte())
            body.write(chunk("ANMF", header + chunk("VP8L", byteArrayOf(0x2F, 0, 0, f.tag.toByte()))))
        }
        return riff(body.toByteArray())
    }

    private fun stillWebp() = riff(chunk("VP8L", byteArrayOf(0x2F, 0, 0, 0)))

    private fun riff(body: ByteArray) = "RIFF".toByteArray() + le(body.size + 4, 4) + "WEBP".toByteArray() + body

    private fun chunk(fourcc: String, payload: ByteArray) = fourcc.toByteArray() + le(payload.size, 4) + payload + (if (payload.size % 2 == 1) byteArrayOf(0) else ByteArray(0))

    private fun le(v: Int, n: Int) = ByteArray(n) { ((v shr (8 * it)) and 0xFF).toByte() }

    private fun pngChunk(type: String, length: Int) = byteArrayOf(0, 0, (length shr 8).toByte(), length.toByte()) + type.toByteArray() + ByteArray(length + 4)

    // A GIF of [frames] frames written by Java's own encoder.
    private fun gif(frames: Int): ByteArray {
        val out = ByteArrayOutputStream()
        val writer = ImageIO.getImageWritersByFormatName("gif").next()
        writer.output = ImageIO.createImageOutputStream(out)
        writer.prepareWriteSequence(null)
        repeat(frames) { i ->
            val image = java.awt.image.BufferedImage(4, 4, java.awt.image.BufferedImage.TYPE_INT_RGB).apply { setRGB(0, 0, i * 40) }
            writer.writeToSequence(javax.imageio.IIOImage(image, null, null), null)
        }
        writer.endWriteSequence()
        (writer.output as javax.imageio.stream.ImageOutputStream).close()
        return out.toByteArray()
    }
}
