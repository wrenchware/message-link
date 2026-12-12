package com.natvlabs.messagelink.ui.conversation

import android.graphics.Color
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaMuxer
import android.view.TextureView
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.uiautomator.By
import androidx.test.uiautomator.UiDevice
import androidx.test.uiautomator.Until
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.runBlocking

/** Device checks: a locally encoded clip, no server, pairing, conversation or real media. Run on the named emulator only. */
@RunWith(AndroidJUnit4::class)
class VideoClipTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val device = UiDevice.getInstance(instrumentation)

    @Test fun aMissingServiceThumbnailDrawsAFrameAndKeepsItAfterTheOriginalIsEvicted() = runBlocking {
        val clip = sampleVideo()
        val folder = File(instrumentation.targetContext.cacheDir, "posters-${java.util.UUID.randomUUID()}").apply { mkdirs() }
        val context = object : android.content.ContextWrapper(instrumentation.targetContext) { override fun getCacheDir() = folder }
        val media = com.natvlabs.messagelink.live.MediaFiles(context)
        val pictures = com.natvlabs.messagelink.live.PictureFiles(context)
        val posters = com.natvlabs.messagelink.live.VideoPosters(media, pictures)
        val picture = com.natvlabs.messagelink.model.Picture("sample-video-${folder.name}",
            com.natvlabs.messagelink.protocol.MessageAttachment(type = "video", mimeType = "video/mp4", id = "sample-video"))
        val reads = AtomicInteger()
        val thumbnails = AtomicInteger()
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MaterialTheme {
                    CompositionLocalProvider(com.natvlabs.messagelink.ui.common.LocalPictures provides { _: com.natvlabs.messagelink.model.Picture, _: Boolean ->
                        posters.read(picture, thumbnail = { thumbnails.incrementAndGet(); null }, original = {
                            reads.incrementAndGet()
                            media.fileOf(picture, true).also { clip.copyTo(it, overwrite = true) }
                        })
                    }) { com.natvlabs.messagelink.ui.common.RemotePicture(picture, Modifier.fillMaxSize()) }
                }
            } }
            assertTrue("the conversation draws a real frame when Google has no thumbnail", eventually {
                val image = instrumentation.uiAutomation.takeScreenshot() ?: return@eventually false
                val color = image.getPixel(image.width / 2, image.height / 2)
                image.recycle()
                Color.red(color) > 70 && Color.red(color) > Color.blue(color) + 30
            })
            assertEquals(1, reads.get())
            assertEquals(1, thumbnails.get())
        }
        media.forget()
        val again = com.natvlabs.messagelink.live.VideoPosters(com.natvlabs.messagelink.live.MediaFiles(context), com.natvlabs.messagelink.live.PictureFiles(context))
        val kept = again.read(picture, thumbnail = { error("The cached frame must need no server") }, original = { error("The original was evicted") })!!
        assertNotNull(android.graphics.BitmapFactory.decodeByteArray(kept, 0, kept.size)?.also { it.recycle() })
        pictures.forget(); folder.delete(); clip.delete()
        Unit
    }

    @Test fun aPlayedVideoNeedsNoThumbnailRequestAndPickedBytesProduceAnUprightStill() = runBlocking {
        val clip = sampleVideo(rotation = 90)
        val bytes = com.natvlabs.messagelink.live.VideoFrames.of(clip.readBytes())!!
        val decoded = android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size)!!
        assertTrue("the video's rotation is reflected in its poster", decoded.height > decoded.width)
        assertTrue(decoded.width <= 960 && decoded.height <= 960)
        decoded.recycle()
        val folder = File(instrumentation.targetContext.cacheDir, "posters-${java.util.UUID.randomUUID()}").apply { mkdirs() }
        val context = object : android.content.ContextWrapper(instrumentation.targetContext) { override fun getCacheDir() = folder }
        val media = com.natvlabs.messagelink.live.MediaFiles(context)
        val pictures = com.natvlabs.messagelink.live.PictureFiles(context)
        val picture = com.natvlabs.messagelink.model.Picture("already-played", com.natvlabs.messagelink.protocol.MessageAttachment(type = "video", mimeType = "video/mp4"))
        clip.copyTo(media.fileOf(picture, true), overwrite = true)
        val poster = com.natvlabs.messagelink.live.VideoPosters(media, pictures).read(picture,
            thumbnail = { error("The playable original is already on the phone") }, original = { error("Do not download it twice") })
        assertNotNull(poster)
        media.forget(); pictures.forget(); folder.delete(); clip.delete()
        Unit
    }

    @Test fun tappingTheVideoBadgeOpensTheViewerEvenWithoutAThumbnail() {
        val opened = AtomicInteger()
        val message = com.natvlabs.messagelink.model.Message("video", true, null, com.natvlabs.messagelink.model.Service.GoogleMessages, null,
            com.natvlabs.messagelink.model.Body.Photo(0, picture = com.natvlabs.messagelink.model.Picture("sample-video",
                com.natvlabs.messagelink.protocol.MessageAttachment(type = "video", mimeType = "video/mp4", id = "sample-video")), video = true), java.time.Instant.now())
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MaterialTheme {
                    MessageContent(message, Corners(true, false, false), androidx.compose.ui.graphics.Color.Black, androidx.compose.ui.graphics.Color.White,
                        300.dp, null, false, false, onLongPress = {}, onQuote = {}, onOpen = { opened.incrementAndGet() })
                }
            } }
            val badge = device.wait(Until.findObject(By.desc("Video")), 5_000)
            assertNotNull(badge)
            badge.click()
            assertTrue("the play badge must not swallow the tap meant to open the viewer", eventually { opened.get() == 1 })
        }
    }

    @Test fun openingRendersWithoutAThumbnailOrASecondPlayTap() {
        val clip = sampleVideo()
        val active = mutableStateOf(false)
        val reads = AtomicInteger()
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MaterialTheme {
                    Dialog({}, properties = DialogProperties(usePlatformDefaultWidth = false)) {
                        Box(Modifier.fillMaxSize().graphicsLayer { scaleX = 0.95f; scaleY = 0.95f; alpha = 0.95f }
                            .semantics { testTagsAsResourceId = true }) {
                            VideoClip(active.value, 4f / 3f, read = { reads.incrementAndGet(); clip }, onTap = {}) {}
                        }
                    }
                }
            } }
            device.waitForIdle(500)
            assertEquals("a neighbouring page must not fetch its video", 0, reads.get())
            instrumentation.runOnMainSync { active.value = true }
            assertTrue("opening starts the file read", device.wait(Until.hasObject(By.desc("Pause")), 10_000))
            assertTrue("a decoded video frame reaches the animated dialog", eventually {
                val image = instrumentation.uiAutomation.takeScreenshot() ?: return@eventually false
                val color = image.getPixel(image.width / 2, image.height / 2)
                image.recycle()
                Color.red(color) > 70 && Color.red(color) > Color.blue(color) + 30
            })
            assertEquals(1, reads.get())
            device.findObject(By.desc("Pause")).click()
            assertTrue(device.wait(Until.hasObject(By.desc("Play")), 5_000))
            device.findObject(By.desc("Play")).click()
            assertTrue(device.wait(Until.hasObject(By.desc("Pause")), 5_000))
        }
        clip.delete()
    }

    @Test fun aMissingDownloadAndAnInvalidVideoOfferRetry() {
        val broken = File(instrumentation.targetContext.cacheDir, "broken-video.mp4").apply { writeText("sample invalid media") }
        val tries = AtomicInteger()
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MaterialTheme {
                    Box(Modifier.fillMaxSize().semantics { testTagsAsResourceId = true }) {
                        VideoClip(true, 4f / 3f, read = { if (tries.incrementAndGet() == 1) null else broken }, onTap = {}) {}
                    }
                }
            } }
            assertTrue(device.wait(Until.hasObject(By.textContains("couldn't be loaded")), 10_000))
            device.findObject(By.text("Try again")).click()
            assertTrue("decoder errors must not leave a blank player", device.wait(Until.hasObject(By.textContains("couldn't be played")), 10_000))
            assertTrue(device.hasObject(By.text("Try again")))
            assertEquals(2, tries.get())
        }
        broken.delete()
    }

    @Test fun preparingOffscreenDoesNotStartAndDestroyingTheSurfaceReleasesThePlayer() {
        val clip = sampleVideo()
        val playback = ClipPlayback()
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                AndroidView(factory = { context -> TextureView(context).apply { playback.bind(this, clip) } }, modifier = Modifier.fillMaxSize(), onRelease = { playback.release() })
            } }
            assertTrue(eventually { var ready = false; instrumentation.runOnMainSync { ready = playback.aspect != null }; ready })
            var before = 0f
            instrumentation.runOnMainSync { before = playback.progress }
            assertEquals(0f, before, 0.01f)
            instrumentation.runOnMainSync { playback.playWhenReady = true }
            assertTrue(eventually { var moving = false; instrumentation.runOnMainSync { moving = playback.rendering && playback.progress > 0.02f }; moving })
            instrumentation.runOnMainSync { playback.playWhenReady = false }
            var paused = 0f
            instrumentation.runOnMainSync { paused = playback.progress }
            device.waitForIdle(500)
            instrumentation.runOnMainSync { assertEquals(paused, playback.progress, 0.02f) }
            scenario.moveToState(Lifecycle.State.DESTROYED)
            instrumentation.runOnMainSync { assertEquals(0f, playback.progress); assertFalse(playback.rendering) }
        }
        clip.delete()
    }

    private fun eventually(check: () -> Boolean): Boolean {
        val end = System.nanoTime() + 10_000_000_000L
        while (System.nanoTime() < end) { if (check()) return true; Thread.sleep(100) }
        return false
    }

    /** Six seconds of red frames, encoded on this emulator instead of committing or downloading somebody's video. */
    private fun sampleVideo(rotation: Int = 0): File {
        val file = File.createTempFile("video-check", ".mp4", instrumentation.targetContext.cacheDir)
        val format = MediaFormat.createVideoFormat("video/avc", 160, 120).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible)
            setInteger(MediaFormat.KEY_BIT_RATE, 128_000)
            setInteger(MediaFormat.KEY_FRAME_RATE, 10)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
        }
        val codec = MediaCodec.createEncoderByType("video/avc")
        val muxer = MediaMuxer(file.path, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
        muxer.setOrientationHint(rotation)
        var track = -1
        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            codec.start()
            val info = MediaCodec.BufferInfo()
            var sent = 0
            var done = false
            val deadline = System.nanoTime() + 15_000_000_000L
            while (!done && System.nanoTime() < deadline) {
                if (sent <= 60) {
                    val index = codec.dequeueInputBuffer(10_000)
                    if (index >= 0) {
                        if (sent == 60) codec.queueInputBuffer(index, 0, 0, sent * 100_000L, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                        else {
                            val image = codec.getInputImage(index)!!
                            image.planes.forEachIndexed { i, plane ->
                                val width = if (i == 0) 160 else 80
                                val height = if (i == 0) 120 else 60
                                val value = (if (i == 0) 82 else if (i == 1) 90 else 240).toByte()
                                for (y in 0 until height) for (x in 0 until width) plane.buffer.put(y * plane.rowStride + x * plane.pixelStride, value)
                            }
                            image.close()
                            codec.queueInputBuffer(index, 0, 160 * 120 * 3 / 2, sent * 100_000L, 0)
                        }
                        sent++
                    }
                }
                val index = codec.dequeueOutputBuffer(info, 10_000)
                if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) { track = muxer.addTrack(codec.outputFormat); muxer.start() }
                else if (index >= 0) {
                    if (info.size > 0 && info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG == 0) muxer.writeSampleData(track, codec.getOutputBuffer(index)!!, info)
                    done = info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0
                    codec.releaseOutputBuffer(index, false)
                }
            }
            check(done) { "The sample encoder did not finish" }
        } finally { codec.release(); if (track >= 0) muxer.stop(); muxer.release() }
        return file
    }
}
