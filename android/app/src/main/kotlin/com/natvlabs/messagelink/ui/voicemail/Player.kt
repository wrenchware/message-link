package com.natvlabs.messagelink.ui.voicemail

import com.natvlabs.messagelink.ui.theme.Symbols
import android.media.AudioAttributes
import android.media.MediaMetadataRetriever
import android.media.MediaPlayer
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Recording
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/** One recording's playback (a voicemail or a voice message). The same state backs the Voicemail screen and the conversation. */
@Stable
class Playback(val id: String, val seconds: Int) {
    var progress by mutableFloatStateOf(0f)
    var playing by mutableStateOf(false)
    var speed by mutableFloatStateOf(1f)
    /** Reading the recording from the server, the first time it is played. */
    var loading by mutableStateOf(false)
    /** Why the last try to play it heard nothing: the server gave no recording for it, or reading it failed; null while nothing went wrong. */
    var problem by mutableStateOf<String?>(null)
    /** The recording, read from the server the first time it is played (InboxStore.recordingOf); null where no files are given (a preview). */
    var source: (suspend () -> Recording?)? = null
    /** How long it runs, read from the recording itself where the message gave no length (a Google Messages voice message carries none). */
    var measured by mutableIntStateOf(0)
    val length get() = if (seconds > 0) seconds else measured
    /** The recording's own waveform ([WaveformReader]), once it is read; until then the bars lie flat, or with no files to read (a preview) take a made-up shape. */
    var levels by mutableStateOf<FloatArray?>(null)
    val started get() = playing || progress > 0f
}

/**
 * The recordings' playback, one at a time: starting one stops the one playing. A recording from the server is read once into the phone's cache when it
 * comes on screen ([prepare]), as the PC reads one, and played with Android's player at the chosen speed; with no files to read it from (a preview), [Driver] moves
 * the playhead alone there.
 */
object Playbacks {
    private val all = mutableMapOf<String, Playback>()
    var current by mutableStateOf<Playback?>(null)
        private set
    private var player: MediaPlayer? = null
    private var playerOf: Playback? = null

    fun of(id: String, seconds: Int, source: (suspend () -> Recording?)? = null): Playback =
        all.getOrPut(id) { Playback(id, seconds) }.also { if (source != null) it.source = source }

    fun toggle(p: Playback) {
        if (p.playing) { p.playing = false; return }
        current?.let { if (it !== p) it.playing = false }
        current = p
        p.playing = true
    }

    fun seek(p: Playback, to: Float) {
        p.progress = to.coerceIn(0f, 1f)
        val ready = player?.takeIf { playerOf === p } ?: return
        runCatching { ready.seekTo((p.progress * ready.duration).toInt()) }
    }

    // One recording read at a time, so scrolling the Voicemail screen asks the server (and Google behind it) for them one after another.
    private val reading = kotlinx.coroutines.sync.Mutex()

    /**
     * A recording is read when it comes on screen, as the PC reads one (AudioAttachment.PrepareAsync): its waveform, and its length where the message
     * gave none, are taken from the recording, the copy Play then uses. A voicemail too. Never an Instagram one, where every download is a request of
     * the real account and Instagram gives the length anyway (the PC's RecordingsWaitForPlay).
     */
    suspend fun prepare(p: Playback, mediaId: String?) {
        if (p.levels != null && p.length > 0 || mediaId == null || mediaId.startsWith("instagram-media:")) return
        val source = p.source ?: return
        reading.withLock {
            if (p.levels != null && p.length > 0) return
            val recording = try { source() } catch (e: kotlinx.coroutines.CancellationException) { throw e } catch (_: Exception) { null } ?: return
            val (millis, levels) = withContext(Dispatchers.IO) {
                val millis = if (p.length > 0) null else runCatching {
                    MediaMetadataRetriever().use { recording.into(it); it.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DURATION)?.toLongOrNull() }
                }.getOrNull()
                millis to (p.levels ?: WaveformReader.levels(recording))
            }
            android.util.Log.i("MessageLink", "recording prepared waveform=${if (levels != null) "yes" else "no"} length=${if (p.length > 0) "given" else if (millis != null && millis > 0) "read" else "none"}")
            if (millis != null && millis > 0 && p.length <= 0) p.measured = ((millis + 500) / 1000).toInt().coerceAtLeast(1)
            if (levels != null) p.levels = levels
        }
    }

    @Composable
    fun Driver() {
        // Leaving the app pauses what is playing; the app's screen going for good lets the player go. Nothing plays on with no way to stop it.
        LifecycleEventEffect(Lifecycle.Event.ON_STOP) { current?.playing = false }
        DisposableEffect(Unit) {
            onDispose {
                runCatching { player?.release() }
                player = null
                playerOf = null
            }
        }
        val p = current ?: return
        LaunchedEffect(p, p.playing) {
            val source = p.source
            if (source == null) { pretend(p); return@LaunchedEffect }
            if (!p.playing) { player?.takeIf { playerOf === p }?.let { runCatching { it.pause() } }; return@LaunchedEffect }
            val ready = prepared(p, source)
            if (ready == null) { p.playing = false; return@LaunchedEffect }
            var speed = p.speed
            runCatching {
                if (p.progress > 0f) ready.seekTo((p.progress * ready.duration).toInt())
                ready.playbackParams = ready.playbackParams.setSpeed(speed)
                ready.start()
            }
            try {
                while (p.playing) {
                    withFrameNanos { }
                    if (p.speed != speed) { speed = p.speed; runCatching { ready.playbackParams = ready.playbackParams.setSpeed(speed) } }
                    val duration = ready.duration
                    if (duration > 0 && ready.isPlaying) p.progress = ready.currentPosition / duration.toFloat()
                }
            } finally {
                // Ended while still playing (another recording chosen, or the screen gone): paused, not left running unseen.
                if (p.playing) { runCatching { ready.pause() }; p.playing = false }
            }
        }
    }

    // With no files (a preview): the playhead moves at the chosen speed with nothing to hear.
    private suspend fun pretend(p: Playback) {
        if (!p.playing) return
        var last = withFrameNanos { it }
        while (p.playing) {
            val now = withFrameNanos { it }
            p.progress = (p.progress + (now - last) / 1e9f * p.speed / p.seconds.coerceAtLeast(1)).coerceAtMost(1f)
            last = now
            // At the end it stops and goes back to the start, ready to play again.
            if (p.progress >= 1f) { p.playing = false; p.progress = 0f }
        }
    }

    // One player at a time: the one for [p], read and made ready the first time; at its end it stops and goes back to the start.
    private suspend fun prepared(p: Playback, source: suspend () -> Recording?): MediaPlayer? {
        player?.takeIf { playerOf === p }?.let { return it }
        player?.release()
        player = null
        playerOf = null
        p.loading = true
        p.problem = null
        val recording = try { source() } catch (_: NoRecording) {
            // The server's copy of the message names no recording (an older voicemail): said, never played silently.
            android.util.Log.i("MessageLink", "voicemail play recording=none")
            p.problem = NO_RECORDING
            null
        } finally { p.loading = false }
        if (recording == null) {
            if (p.problem == null) { android.util.Log.i("MessageLink", "voicemail play recording=unread"); p.problem = NOT_READ }
            return null
        }
        // Made here, so it is released however the preparing ends: made inside it, one whose wait was cancelled (another recording chosen, the screen
        // gone) was never released. The preparing itself always finishes first, so the player is never released from under it on another thread.
        val made = MediaPlayer()
        val ready = try {
            withContext(Dispatchers.IO + kotlinx.coroutines.NonCancellable) {
                runCatching {
                    made.setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build())
                    recording.into(made)
                    made.prepare()
                }.isSuccess
            }
        } catch (e: kotlinx.coroutines.CancellationException) {
            made.release()
            throw e
        }
        if (!ready) { made.release(); android.util.Log.i("MessageLink", "voicemail play recording=unplayable"); p.problem = NOT_READ; return null }
        made.setOnCompletionListener { p.playing = false; p.progress = 0f }
        if (p.length <= 0 && made.duration > 0) p.measured = ((made.duration + 500) / 1000).coerceAtLeast(1)
        player = made
        playerOf = p
        return made
    }
}

fun secondsOf(clock: String): Int = clock.split(':').let { (m, s) -> m.toInt() * 60 + s.toInt() }

private fun clock(seconds: Int) = "%d:%02d".format(seconds / 60, seconds % 60)

/**
 * The player: Play (a circle that eases to a rounded square while playing), the waveform (tap or drag to move), the
 * time and the PC's speeds, 1×, 1.5× and 2×.
 */
@Composable
fun VoicemailPlayer(p: Playback, onPlay: () -> Unit, modifier: Modifier = Modifier, button: Dp = 48.dp) {
    val colours = MaterialTheme.colorScheme
    androidx.compose.foundation.layout.Column(modifier) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        val corner by animateDpAsState(if (p.playing) button * 0.3f else button / 2, MaterialTheme.motionScheme.fastSpatialSpec(), label = "play")
        Surface(
            color = colours.primary,
            contentColor = colours.onPrimary,
            shape = RoundedCornerShape(corner),
            modifier = Modifier.size(button).clip(RoundedCornerShape(corner)).clickable { onPlay(); Playbacks.toggle(p) },
        ) {
            Box(contentAlignment = Alignment.Center) {
                if (p.loading) androidx.compose.material3.LoadingIndicator(color = colours.onPrimary, modifier = Modifier.size(button * 0.7f))
                else AnimatedContent(p.playing, transitionSpec = { (scaleIn() + fadeIn()) togetherWith (scaleOut() + fadeOut()) }, label = "play icon") { playing ->
                    Icon(if (playing) Symbols.Pause else Symbols.PlayArrow, if (playing) "Pause" else "Play")
                }
            }
        }
        Spacer(Modifier.width(12.dp))
        Waveform(p.id, p.progress, colours.primary, colours.onSurfaceVariant.copy(alpha = 0.35f), { Playbacks.seek(p, it) },
            Modifier.weight(1f).height(32.dp), levels = p.levels, flat = p.source != null)
        Spacer(Modifier.width(12.dp))
        // The length the recording itself gave where the message gave none; no clock at all until one is known, rather than 0:00.
        val shown = if (p.started) (p.progress * p.length).toInt() else p.length
        Text(
            if (p.length > 0) clock(shown) else "",
            style = MaterialTheme.typography.labelLarge.copy(fontFeatureSettings = "tnum"),
            color = if (p.started) colours.primary else colours.onSurfaceVariant,
            textAlign = TextAlign.End,
            modifier = Modifier.width(36.dp),
        )
        Spacer(Modifier.width(8.dp))
        Text(
            when (p.speed) { 1f -> "1×"; 1.5f -> "1.5×"; else -> "2×" },
            style = MaterialTheme.typography.labelLarge,
            color = colours.onSurfaceVariant,
            textAlign = TextAlign.Center,
            modifier = Modifier
                .width(48.dp)
                .clip(CircleShape)
                .border(1.dp, colours.outlineVariant, CircleShape)
                .clickable { p.speed = when (p.speed) { 1f -> 1.5f; 1.5f -> 2f; else -> 1f } }
                .padding(vertical = 6.dp),
        )
    }
    p.problem?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = colours.error, modifier = Modifier.padding(top = 6.dp)) }
    }
}

/**
 * The waveform: bars in the played part take the accent, the rest stay quiet. Tap or drag to move the playhead. [levels] are the recording's own
 * ([Playback.levels]); [flat] draws them level while it is being read, as the PC does; with neither (no files to read, a preview) a made-up shape.
 */
@Composable
fun Waveform(seed: String, progress: Float, played: Color, rest: Color, onSeek: (Float) -> Unit, modifier: Modifier = Modifier, levels: FloatArray? = null,
    flat: Boolean = false) {
    Canvas(
        modifier
            .pointerInput(seed) { detectTapGestures { onSeek(it.x / size.width) } }
            .pointerInput(seed) { detectHorizontalDragGestures { change, _ -> onSeek(change.position.x / size.width) } },
    ) {
        val bar = 3.dp.toPx()
        val gap = 2.5.dp.toPx()
        val count = ((size.width + gap) / (bar + gap)).toInt().coerceAtLeast(1)
        val step = size.width / count
        var h = seed.hashCode()
        for (i in 0 until count) {
            h = h * 1103515245 + 12345
            val level = when {
                // Each bar the loudest of the stretches of the recording it covers, so a short pause between words still shows.
                levels != null && levels.isNotEmpty() -> (i * levels.size / count until ((i + 1) * levels.size / count).coerceAtLeast(i * levels.size / count + 1))
                    .maxOf { levels[it.coerceAtMost(levels.size - 1)] }
                flat -> 0.18f
                // A loose speech shape: louder in the middle of phrases, never flat.
                else -> 0.22f + 0.78f * (((h ushr 16) and 0x7fff) / 32767f) * (0.55f + 0.45f * kotlin.math.sin(i * 0.45f).let { it * it })
            }
            val height = size.height * level
            val x = i * step + (step - bar) / 2
            drawRoundRect(
                if ((i + 0.5f) / count <= progress) played else rest,
                Offset(x, (size.height - height) / 2), Size(bar, height), CornerRadius(bar / 2),
            )
        }
    }
}

/**
 * The transcript, with the words already heard in full ink and the rest a step quieter while it plays, so the eye can
 * follow the voice. Before it plays, it reads as ordinary text.
 */
@Composable
fun Transcript(text: String, p: Playback, style: TextStyle, colour: Color, modifier: Modifier = Modifier, maxLines: Int = Int.MAX_VALUE) {
    val shown: AnnotatedString = if (!p.started) AnnotatedString(text) else buildAnnotatedString {
        var cut = (p.progress * text.length).toInt().coerceIn(0, text.length)
        while (cut < text.length && !text[cut].isWhitespace()) cut++
        withStyle(SpanStyle(color = colour)) { append(text.substring(0, cut)) }
        withStyle(SpanStyle(color = colour.copy(alpha = 0.45f))) { append(text.substring(cut)) }
    }
    Text(shown, style = style, color = colour, maxLines = maxLines, overflow = androidx.compose.ui.text.style.TextOverflow.Ellipsis, modifier = modifier)
}

/** How a recording is read to play it: from the server through [files], once; null with no files (a preview), where its playhead moves alone. */
fun recordingOf(media: com.natvlabs.messagelink.model.Picture?, files: (suspend (com.natvlabs.messagelink.model.Picture) -> Recording?)?): (suspend () -> Recording?)? {
    files ?: return null
    // A message from the server with no recording named in it: playing says so rather than moving a silent playhead.
    media ?: return { throw NoRecording() }
    return { files(media) }
}

private class NoRecording : Exception()

// A recording handed to Android's readers: by its path, or from memory.
internal fun Recording.into(player: MediaPlayer) = when (this) { is Recording.OnPhone -> player.setDataSource(file.path); is Recording.InMemory -> player.setDataSource(BytesSource(bytes)) }
internal fun Recording.into(retriever: MediaMetadataRetriever) = when (this) { is Recording.OnPhone -> retriever.setDataSource(file.path); is Recording.InMemory -> retriever.setDataSource(BytesSource(bytes)) }
internal fun Recording.into(extractor: android.media.MediaExtractor) = when (this) { is Recording.OnPhone -> extractor.setDataSource(file.path); is Recording.InMemory -> extractor.setDataSource(BytesSource(bytes)) }

private class BytesSource(private val bytes: ByteArray) : android.media.MediaDataSource() {
    override fun getSize() = bytes.size.toLong()
    override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
        if (size == 0) return 0
        if (position >= bytes.size) return -1
        val count = minOf(size.toLong(), bytes.size - position).toInt()
        System.arraycopy(bytes, position.toInt(), buffer, offset, count)
        return count
    }
    override fun close() {}
}

private const val NO_RECORDING = "This voicemail's recording isn't available."
private const val NOT_READ = "Couldn't load the recording. Try again."
