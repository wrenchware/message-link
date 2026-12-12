package com.natvlabs.messagelink.ui.voicemail

import android.media.AudioFormat
import android.media.MediaCodec
import android.media.MediaExtractor
import android.media.MediaFormat
import com.natvlabs.messagelink.model.Recording
import java.nio.ByteOrder

/**
 * A recording's waveform, decoded from the copy on the phone: the loudness of each of [BARS] equal stretches of it, as the PC's AudioAttachment
 * measures one (RmsLevels): root mean square, scaled so the loudest is 1 and the quietest drawn at 0.12. Null when the file can't be decoded.
 */
object WaveformReader {
    const val BARS = 96
    private const val QUIETEST = 0.12f
    private const val WAIT_US = 10_000L

    fun levels(recording: Recording): FloatArray? = runCatching { decode(recording) }.getOrNull()

    private fun decode(recording: Recording): FloatArray? {
        val extractor = MediaExtractor()
        var codec: MediaCodec? = null
        try {
            recording.into(extractor)
            val track = (0 until extractor.trackCount).firstOrNull { extractor.getTrackFormat(it).getString(MediaFormat.KEY_MIME)?.startsWith("audio/") == true }
                ?: return null
            val format = extractor.getTrackFormat(track)
            extractor.selectTrack(track)
            val durationUs = if (format.containsKey(MediaFormat.KEY_DURATION)) format.getLong(MediaFormat.KEY_DURATION) else 0L
            if (durationUs <= 0) return null
            codec = MediaCodec.createDecoderByType(format.getString(MediaFormat.KEY_MIME)!!)
            codec.configure(format, null, null, 0)
            codec.start()
            val sums = DoubleArray(BARS)
            val counts = LongArray(BARS)
            val info = MediaCodec.BufferInfo()
            var inputDone = false
            var floats = false
            var idle = 0
            var rate = if (format.containsKey(MediaFormat.KEY_SAMPLE_RATE)) format.getInteger(MediaFormat.KEY_SAMPLE_RATE).coerceAtLeast(1) else 8000
            var channels = if (format.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) format.getInteger(MediaFormat.KEY_CHANNEL_COUNT).coerceAtLeast(1) else 1
            while (true) {
                if (!inputDone) {
                    val index = codec.dequeueInputBuffer(WAIT_US)
                    if (index >= 0) {
                        val buffer = codec.getInputBuffer(index)!!
                        val size = extractor.readSampleData(buffer, 0)
                        if (size < 0) { codec.queueInputBuffer(index, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM); inputDone = true }
                        else { codec.queueInputBuffer(index, 0, size, extractor.sampleTime, 0); extractor.advance() }
                    }
                }
                val out = codec.dequeueOutputBuffer(info, WAIT_US)
                // A decoder that never says it has finished is given up on, about two seconds after its last input, rather than waited for forever.
                if (out == MediaCodec.INFO_TRY_AGAIN_LATER) { if (inputDone && ++idle > 200) break } else idle = 0
                if (out == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    val made = codec.outputFormat
                    floats = made.containsKey(MediaFormat.KEY_PCM_ENCODING) && made.getInteger(MediaFormat.KEY_PCM_ENCODING) == AudioFormat.ENCODING_PCM_FLOAT
                    rate = made.getInteger(MediaFormat.KEY_SAMPLE_RATE).coerceAtLeast(1)
                    channels = made.getInteger(MediaFormat.KEY_CHANNEL_COUNT).coerceAtLeast(1)
                } else if (out >= 0) {
                    // Each sample falls in the bar its own time does (a buffer can hold a second or more of a WAV), counted from the buffer's start.
                    val buffer = codec.getOutputBuffer(out)!!.order(ByteOrder.nativeOrder())
                    buffer.position(info.offset)
                    buffer.limit(info.offset + info.size)
                    val start = info.presentationTimeUs
                    fun add(index: Int, value: Double) {
                        val at = start + (index / channels) * 1_000_000L / rate
                        val bar = (at * BARS / durationUs).toInt().coerceIn(0, BARS - 1)
                        sums[bar] += value * value
                        counts[bar]++
                    }
                    if (floats) {
                        val samples = buffer.asFloatBuffer()
                        var index = 0
                        while (samples.hasRemaining()) add(index++, samples.get().toDouble())
                    } else {
                        val samples = buffer.asShortBuffer()
                        var index = 0
                        while (samples.hasRemaining()) add(index++, samples.get() / 32768.0)
                    }
                    codec.releaseOutputBuffer(out, false)
                    if (info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) break
                }
            }
            if (counts.all { it == 0L }) return null
            // A stretch no buffer started in takes its neighbour's loudness rather than reading as silence.
            val rms = FloatArray(BARS) { if (counts[it] > 0) kotlin.math.sqrt(sums[it] / counts[it]).toFloat() else -1f }
            for (i in rms.indices) if (rms[i] < 0) rms[i] = rms.getOrNull(i - 1)?.takeIf { it >= 0 } ?: rms.firstOrNull { it >= 0 } ?: 0f
            val peak = rms.maxOrNull() ?: 0f
            return if (peak <= 0f) FloatArray(BARS) { 0.18f } else FloatArray(BARS) { (rms[it] / peak).coerceIn(QUIETEST, 1f) }
        } finally {
            runCatching { codec?.stop() }
            runCatching { codec?.release() }
            extractor.release()
        }
    }
}
