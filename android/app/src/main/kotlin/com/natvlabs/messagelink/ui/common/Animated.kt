package com.natvlabs.messagelink.ui.common

import android.graphics.ImageDecoder
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.graphics.drawable.AnimatedImageDrawable
import android.graphics.drawable.Drawable
import android.media.MediaPlayer
import android.view.Surface
import android.view.TextureView
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.material3.MaterialTheme
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.drawscope.drawIntoCanvas
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.viewinterop.AndroidView
import com.natvlabs.messagelink.model.Picture
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.nio.ByteBuffer

/** A GIF, however its service hands it over: a GIF file (Google Messages, Messenger's own) or a silent clip marked as one (Messenger's GifPlayback). */
val Picture.moves: Boolean get() = attachment.isGif || attachment.mimeType.equals("image/gif", ignoreCase = true)

private val Picture.isClip: Boolean get() = attachment.type == "video" || attachment.mimeType?.startsWith("video/", ignoreCase = true) == true

/**
 * A GIF that moves where it sits, silent and looping, as Google Messages and the PC's AnimatedAttachment play one: its still ([RemotePicture]) until the
 * first frame is ready, so the tile never blanks. A GIF file is read whole (the conversation's smaller copy is a still) and drawn by Android's own animated
 * decoder; a clip loops in a TextureView, which the bubble's rounded corners clip as they do the still.
 */
@Composable
fun MovingPicture(picture: Picture, modifier: Modifier = Modifier) {
    if (picture.isClip) {
        // A clip has no still to read (the server makes none for a GIF clip): the tile's quiet colour until its first frame.
        Box(modifier.background(MaterialTheme.colorScheme.surfaceContainerHighest)) { LoopingClip(picture) }
    } else Box(modifier) {
        RemotePicture(picture, Modifier.fillMaxSize())
        MovingImage(picture)
    }
}

@Composable
private fun MovingImage(picture: Picture) {
    val load = LocalPictures.current ?: return
    var drawable by remember(picture.key) { mutableStateOf<AnimatedImageDrawable?>(null) }
    LaunchedEffect(picture.key) {
        val bytes = load(picture, false) ?: run { android.util.Log.i("MessageLink", "gif moving=no kind=image read=none"); return@LaunchedEffect }
        val decoded = withContext(Dispatchers.Default) {
            runCatching {
                ImageDecoder.decodeDrawable(ImageDecoder.createSource(ByteBuffer.wrap(bytes))) { decoder, info, _ ->
                    // A bubble is at most a few hundred dp across: frames decoded past that only cost memory.
                    val scale = minOf(1f, MOVING_SIDE.toFloat() / maxOf(info.size.width, info.size.height))
                    if (scale < 1f) decoder.setTargetSize(maxOf(1, (info.size.width * scale).toInt()), maxOf(1, (info.size.height * scale).toInt()))
                }
            }.getOrNull() as? AnimatedImageDrawable
        } ?: run { android.util.Log.i("MessageLink", "gif moving=no kind=image bytes=${bytes.size}"); return@LaunchedEffect }
        android.util.Log.i("MessageLink", "gif moving=yes kind=image bytes=${bytes.size}")
        decoded.repeatCount = AnimatedImageDrawable.REPEAT_INFINITE
        drawable = decoded
    }
    // The one this effect was made for, held: read when it is disposed, the state is already the next one, and the effect for "none yet" would stop
    // the GIF that had just started, which then shows its first frame for good.
    DisposableEffect(drawable) { val held = drawable; onDispose { held?.stop() } }
    val shown = drawable ?: return
    // In an ImageView, whose drawable callback Android drives frame by frame. Drawn straight onto a Compose canvas, the drawable shows its first frame
    // and stays there whenever nothing else on screen asks for a new one (two frames 400 ms apart are identical).
    AndroidView(
        factory = { context -> android.widget.ImageView(context).apply { scaleType = android.widget.ImageView.ScaleType.CENTER_CROP } },
        update = { view -> if (view.drawable !== shown) { view.setImageDrawable(shown); shown.start() } },
        modifier = Modifier.fillMaxSize(),
    )
}

@Composable
private fun LoopingClip(picture: Picture) {
    val files = LocalMediaFiles.current ?: return
    var path by remember(picture.key) { mutableStateOf<String?>(null) }
    LaunchedEffect(picture.key) { path = files(picture)?.path; if (path == null) android.util.Log.i("MessageLink", "gif moving=no kind=clip read=none") }
    // Shown once its first frame is drawn: before that a TextureView is black over the still.
    var rendering by remember(picture.key) { mutableStateOf(false) }
    val from = path ?: return
    AndroidView(
        factory = { context ->
            TextureView(context).apply {
                surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                    var player: MediaPlayer? = null
                    var surface: Surface? = null
                    var video = 0 to 0
                    fun crop() {
                        val (vw, vh) = video
                        if (vw <= 0 || vh <= 0 || width <= 0 || height <= 0) return
                        val view = width.toFloat() / height
                        val clip = vw.toFloat() / vh
                        setTransform(Matrix().apply {
                            if (clip > view) setScale(clip / view, 1f, width / 2f, height / 2f) else setScale(1f, view / clip, width / 2f, height / 2f)
                        })
                    }
                    override fun onSurfaceTextureAvailable(texture: SurfaceTexture, w: Int, h: Int) {
                        val out = Surface(texture).also { surface = it }
                        player = runCatching {
                            MediaPlayer().apply {
                                setDataSource(from)
                                setSurface(out)
                                isLooping = true
                                setVolume(0f, 0f)
                                setOnVideoSizeChangedListener { _, vw, vh -> video = vw to vh; crop() }
                                setOnInfoListener { _, what, _ -> if (what == MediaPlayer.MEDIA_INFO_VIDEO_RENDERING_START) { rendering = true; android.util.Log.i("MessageLink", "gif moving=yes kind=clip") }; false }
                                setOnPreparedListener { it.start() }
                                // A clip that will not play leaves the still.
                                setOnErrorListener { _, what, _ -> rendering = false; android.util.Log.i("MessageLink", "gif moving=no kind=clip error=$what"); true }
                                prepareAsync()
                            }
                        }.getOrNull()
                    }
                    override fun onSurfaceTextureSizeChanged(texture: SurfaceTexture, w: Int, h: Int) = crop()
                    override fun onSurfaceTextureDestroyed(texture: SurfaceTexture): Boolean {
                        player?.release(); player = null
                        surface?.release(); surface = null
                        return true
                    }
                    override fun onSurfaceTextureUpdated(texture: SurfaceTexture) = Unit
                }
            }
        },
        modifier = Modifier.fillMaxSize().graphicsLayer { alpha = if (rendering) 1f else 0f },
    )
}

private const val MOVING_SIDE = 720
