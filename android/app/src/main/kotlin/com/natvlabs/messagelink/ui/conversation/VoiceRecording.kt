package com.natvlabs.messagelink.ui.conversation

import android.content.Context
import android.media.MediaRecorder
import android.os.SystemClock
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.OutgoingFile
import kotlinx.coroutines.delay
import java.io.File

/**
 * The microphone, recorded as the PC records a voice message (VoiceNoteRules): AAC in an MP4 container, which Google Messages and both Meta services
 * take as audio, mono at 96 kbps, at most five minutes. The file is the app's own and goes as soon as it is read or set aside: nothing is sent from here,
 * a finished recording is only handed back to wait beside the composer until Send.
 */
class VoiceRecorder(private val context: Context) {
    private var recorder: MediaRecorder? = null
    private var file: File? = null
    private var started = 0L

    val recording get() = recorder != null
    val elapsedMs get() = if (recorder == null) 0L else SystemClock.elapsedRealtime() - started

    /** Starts; false when the microphone could not be opened. [onLimit] is called when five minutes are reached, to stop there. */
    fun start(onLimit: () -> Unit): Boolean {
        cancel()
        val target = File(context.cacheDir, "recording.m4a").apply { delete() }
        val made = MediaRecorder(context)
        return try {
            made.setAudioSource(MediaRecorder.AudioSource.MIC)
            made.setOutputFormat(MediaRecorder.OutputFormat.MPEG_4)
            made.setAudioEncoder(MediaRecorder.AudioEncoder.AAC)
            made.setAudioChannels(1)
            made.setAudioSamplingRate(44_100)
            made.setAudioEncodingBitRate(96_000)
            made.setMaxDuration(LIMIT_MS.toInt())
            made.setOnInfoListener { _, what, _ -> if (what == MediaRecorder.MEDIA_RECORDER_INFO_MAX_DURATION_REACHED) onLimit() }
            made.setOutputFile(target)
            made.prepare()
            made.start()
            recorder = made
            file = target
            started = SystemClock.elapsedRealtime()
            true
        } catch (e: Exception) {
            made.release()
            target.delete()
            false
        }
    }

    /** The loudest moment since last asked, 0 to 1. */
    fun level(): Float = runCatching { (recorder?.maxAmplitude ?: 0) / 32767f }.getOrDefault(0f)

    /** Stops and hands the recording back; null when it was too short or could not be finished (nothing is kept either way). */
    fun stop(): Result<OutgoingFile?> {
        val made = recorder ?: return Result.success(null)
        val seconds = elapsedMs / 1000.0
        recorder = null
        val finished = runCatching { made.stop() }.isSuccess
        made.release()
        val target = file
        file = null
        return try {
            // Too short first: a tap stops a recorder that has written nothing yet, and that is not a failure to finish.
            if (seconds < 1.0) Result.success(null)
            else if (!finished || target == null) Result.failure(IllegalStateException(COULD_NOT_FINISH))
            else Result.success(OutgoingFile(FILE_NAME, MIME_TYPE, target.readBytes(), voiceSeconds = seconds.coerceAtMost(LIMIT_MS / 1000.0)))
        } finally {
            target?.delete()
        }
    }

    /** Stops without keeping anything. */
    fun cancel() {
        recorder?.let { made -> runCatching { made.stop() }; made.release() }
        recorder = null
        file?.delete()
        file = null
    }

    companion object {
        const val LIMIT_MS = 5 * 60 * 1000L
        const val FILE_NAME = "Voice message.m4a"
        const val MIME_TYPE = "audio/mp4"
        const val TOO_SHORT = "That recording was too short to send."
        const val COULD_NOT_FINISH = "Message Link couldn't finish the recording. Nothing was kept."
        const val COULD_NOT_START = "Message Link couldn't start recording. Check the microphone and try again."
        const val NO_PERMISSION = "Message Link needs the microphone to record a voice message. You can allow it in the phone's Settings."
        const val LIMIT_REACHED = "Recordings stop at 5 minutes. This one is ready to send."
        const val STOPPED_AWAY = "The recording stopped when you left Message Link. Nothing was kept."
    }
}

/** While recording, in the field's place: a pulsing red dot, the time, and the last few seconds' loudness as bars that move in from the right. */
@Composable
fun RecordingField(recorder: VoiceRecorder, modifier: Modifier = Modifier) {
    var elapsed by remember { mutableLongStateOf(0L) }
    val levels = remember { mutableStateListOf<Float>() }
    LaunchedEffect(recorder) {
        while (true) {
            elapsed = recorder.elapsedMs
            levels.add(recorder.level())
            if (levels.size > 60) levels.removeAt(0)
            delay(80)
        }
    }
    val pulse by rememberInfiniteTransition(label = "recording").animateFloat(1f, 0.25f, infiniteRepeatable(tween(700), RepeatMode.Reverse), label = "dot")
    val bar = MaterialTheme.colorScheme.primary
    Row(verticalAlignment = Alignment.CenterVertically, modifier = modifier.fillMaxWidth().padding(horizontal = 16.dp)) {
        Box(Modifier.size(10.dp).alpha(pulse).background(Color(0xFFE5484D), CircleShape))
        Spacer(Modifier.width(10.dp))
        val seconds = (elapsed / 1000).toInt()
        Text("%d:%02d".format(seconds / 60, seconds % 60), style = MaterialTheme.typography.bodyLarge.copy(fontFeatureSettings = "tnum"))
        Spacer(Modifier.width(12.dp))
        Canvas(Modifier.weight(1f).height(28.dp)) {
            val width = 3.dp.toPx()
            val gap = 2.dp.toPx()
            val count = (size.width / (width + gap)).toInt()
            val shown = levels.takeLast(count)
            shown.forEachIndexed { i, level ->
                val height = size.height * (0.12f + 0.88f * level.coerceIn(0f, 1f))
                val x = size.width - (shown.size - i) * (width + gap)
                drawRoundRect(bar, Offset(x, (size.height - height) / 2), Size(width, height), CornerRadius(width / 2))
            }
        }
    }
}
