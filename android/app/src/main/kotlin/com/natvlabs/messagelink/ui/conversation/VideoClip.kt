package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.graphics.SurfaceTexture
import android.media.AudioAttributes
import android.media.MediaPlayer
import android.view.Surface
import android.view.TextureView
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.DpSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull
import java.io.File

/**
 * Opening a clip starts it; neighbouring pages never download or play one until they are on show. [frame] places and shapes the playing picture as
 * the viewer does its still, and the controls show with the viewer's own ([controls]).
 */
@Composable
internal fun VideoClip(
    active: Boolean, aspect: Float, read: suspend () -> File?, onTap: () -> Unit, frame: Modifier = Modifier, controls: Boolean = true,
    still: @Composable () -> Unit,
) {
    var file by remember { mutableStateOf<File?>(null) }
    var loading by remember { mutableStateOf(false) }
    var failure by remember { mutableStateOf<String?>(null) }
    var attempt by remember { mutableIntStateOf(0) }
    var playing by remember { mutableStateOf(true) }
    val load by rememberUpdatedState(read)
    LaunchedEffect(active, attempt) {
        if (!active || file != null) return@LaunchedEffect
        failure = null
        loading = true
        try {
            file = withTimeoutOrNull(150_000) { load() }
            if (file == null) failure = "This video couldn't be loaded. Check the connection to Message Link Server and try again."
        } finally { loading = false }
    }
    val playback = remember(file, attempt) { ClipPlayback() }
    val lifecycle by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    val enabled = active && playing && lifecycle.isAtLeast(Lifecycle.State.RESUMED)
    SideEffect { playback.playWhenReady = enabled && failure == null }
    DisposableEffect(playback) { onDispose { playback.release() } }
    var position by remember { mutableFloatStateOf(0f) }
    // Material's state-held slider (the value-and-callback one is deprecated): it follows the clip, and a drag seeks it. While a finger holds it, the
    // clip does not pull it back to where the clip had been.
    val seek = remember { SliderState() }
    LaunchedEffect(playback, enabled) {
        while (enabled) { if (!seek.isDragging) position = playback.progress; delay(200) }
    }
    LaunchedEffect(playback.completed) { if (playback.completed) { playing = false; position = 0f } }
    LaunchedEffect(playback.failed) {
        if (playback.failed) failure = "This video couldn't be played. Try again, or save it to open in another app."
    }
    // A decoder or surface that never draws its first frame must not leave a blank player for ever.
    LaunchedEffect(playback, enabled, playback.rendering, failure) {
        if (file != null && enabled && !playback.rendering && failure == null) {
            delay(20_000)
            failure = "This video couldn't be played. Try again, or save it to open in another app."
        }
    }
    // A tap anywhere on the page, as on a photo's; the controls keep their own.
    Box(Modifier.fillMaxSize().pointerInput(onTap) { detectTapGestures(onTap = { onTap() }) }, contentAlignment = Alignment.Center) {
        if (!playback.rendering || failure != null) still()
        val shown = file
        // Fitted inside the page as the still is: filling the page's width, a tall clip would run over the viewer's bar and reactions.
        if (shown != null && failure == null) key(playback) { Box(frame.aspectRatio(playback.aspect ?: aspect)) {
            AndroidView(
                factory = { context -> TextureView(context).apply { playback.bind(this, shown) } },
                onRelease = { playback.release() },
                modifier = Modifier.fillMaxSize(),
            )
            // Along the clip's own foot, on the viewer's dark whatever the phone's theme, and only on the page on show.
            AnimatedVisibility(active && controls, Modifier.align(Alignment.BottomCenter).padding(12.dp), enter = fadeIn(), exit = fadeOut()) {
                ClipControls(playing, onPlaying = { playing = it }, position, playback.duration, seek, onSeek = { at, exact ->
                    position = at
                    playback.seek(at, exact)
                })
            }
        } }
        if (active && failure == null && (loading || shown != null && !playback.rendering)) LoadingIndicator(
            color = Color.White, modifier = Modifier.size(48.dp).testTag("viewer.loading"),
        )
        val error = failure
        if (error != null) Column(
            horizontalAlignment = Alignment.CenterHorizontally,
            modifier = Modifier.padding(24.dp),
        ) {
            Text(error, color = Color.White, style = MaterialTheme.typography.bodyMedium)
            TextButton(onClick = { failure = null; playing = true; attempt++ }, modifier = Modifier.testTag("viewer.retry")) { Text("Try again") }
        }
    }
}

/** Play and pause, where the clip is and how long it runs, and a scrubber: a drag follows key frames, and letting go seeks to the very frame. */
@Composable
private fun ClipControls(
    playing: Boolean, onPlaying: (Boolean) -> Unit, position: Float, length: Int, seek: SliderState, onSeek: (Float, Boolean) -> Unit,
) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().background(Color.Black.copy(alpha = 0.55f), CircleShape).padding(start = 4.dp, end = 16.dp),
    ) {
        IconButton(onClick = { onPlaying(!playing) }, modifier = Modifier.testTag("viewer.play")) {
            Icon(if (playing) Symbols.Pause else Symbols.PlayArrow, if (playing) "Pause" else "Play", tint = Color.White)
        }
        val time = MaterialTheme.typography.labelMedium.copy(fontFeatureSettings = "tnum")
        Text(clipClock((position * length).toInt()), style = time, color = Color.White)
        SideEffect { seek.value = position }
        val white = SliderDefaults.colors(thumbColor = Color.White, activeTrackColor = Color.White, inactiveTrackColor = Color.White.copy(alpha = 0.3f))
        val touch = remember { MutableInteractionSource() }
        Slider(
            seek, onValueChange = { onSeek(it, false) }, onValueChangeFinished = { onSeek(seek.value, true) },
            colors = white, interactionSource = touch,
            // A player's scrubber: a thin line and a slim handle, rather than a setting's thick track.
            thumb = { SliderDefaults.Thumb(touch, colors = white, thumbSize = DpSize(4.dp, 20.dp)) },
            track = { SliderDefaults.Track(it, Modifier.height(4.dp), colors = white, drawStopIndicator = null, thumbTrackGapSize = 4.dp) },
            modifier = Modifier.weight(1f).padding(horizontal = 12.dp).testTag("viewer.seek"),
        )
        Text(clipClock(length), style = time, color = Color.White.copy(alpha = 0.8f))
    }
}

private fun clipClock(ms: Int): String { val seconds = ms / 1000; return "%d:%02d".format(seconds / 60, seconds % 60) }

/** A TextureView shares the viewer's animated, clipped layer; VideoView's separate SurfaceView does not. */
internal class ClipPlayback {
    private var player: MediaPlayer? = null
    private var surface: Surface? = null
    private var prepared = false
    private var at = 0
    var rendering by mutableStateOf(false)
        private set
    var failed by mutableStateOf(false)
        private set
    var completed by mutableStateOf(false)
        private set
    var aspect by mutableStateOf<Float?>(null)
        private set
    /** Its length in milliseconds once it is ready, 0 before. */
    var duration by mutableIntStateOf(0)
        private set
    // Where a seek is going until the player gets there: its own position lags behind, and the slider would jump back to it.
    private var seekingTo: Int? = null
    var playWhenReady = false
        set(value) { if (field != value) { field = value; update() } }
    val progress: Float get() = player?.takeIf { prepared && it.duration > 0 }?.let { (seekingTo ?: it.currentPosition) / it.duration.toFloat() } ?: 0f

    fun bind(view: TextureView, file: File) {
        view.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(texture: SurfaceTexture, width: Int, height: Int) {
                val out = Surface(texture).also { surface = it }
                val next = MediaPlayer().also { player = it }
                try {
                    next.setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build())
                    next.setSurface(out)
                    next.setOnPreparedListener {
                        if (player !== it) return@setOnPreparedListener
                        prepared = true
                        duration = it.duration.coerceAtLeast(0)
                        if (at > 0) it.seekTo(at)
                        update()
                    }
                    next.setOnVideoSizeChangedListener { p, w, h -> if (player === p && w > 0 && h > 0) aspect = w.toFloat() / h }
                    // Back to its first frame, where the slider goes, rather than holding its last under a slider at the start.
                    next.setOnCompletionListener { if (player === it) { completed = true; it.seekTo(0) } }
                    next.setOnSeekCompleteListener { if (player === it) seekingTo = null }
                    next.setOnErrorListener { p, what, extra ->
                        if (player !== p) return@setOnErrorListener true
                        android.util.Log.i("MessageLink", "video playback failed what=$what extra=$extra")
                        failed = true; release(); true
                    }
                    next.setDataSource(file.path)
                    next.prepareAsync()
                } catch (e: Exception) {
                    android.util.Log.i("MessageLink", "video playback failed type=${e.javaClass.simpleName}")
                    failed = true; release()
                }
            }
            override fun onSurfaceTextureSizeChanged(texture: SurfaceTexture, width: Int, height: Int) = Unit
            override fun onSurfaceTextureUpdated(texture: SurfaceTexture) { if (prepared && !failed) rendering = true }
            override fun onSurfaceTextureDestroyed(texture: SurfaceTexture): Boolean {
                at = player?.takeIf { prepared }?.currentPosition ?: at
                release()
                return true
            }
        }
    }

    private fun update() {
        val p = player?.takeIf { prepared } ?: return
        if (playWhenReady) {
            if (completed) { p.seekTo(0); completed = false }
            p.start()
        } else if (p.isPlaying) p.pause()
    }

    /** A drag goes to the nearest key frame, quick enough to follow the finger; letting go, to the very frame. */
    fun seek(fraction: Float, exact: Boolean = true) {
        player?.takeIf { prepared }?.let {
            val to = (fraction.coerceIn(0f, 1f) * it.duration).toInt()
            seekingTo = to
            it.seekTo(to.toLong(), if (exact) MediaPlayer.SEEK_CLOSEST else MediaPlayer.SEEK_CLOSEST_SYNC)
            completed = false
        }
    }
    fun release() {
        prepared = false
        seekingTo = null
        player?.release(); player = null
        surface?.release(); surface = null
        rendering = false
    }
}
