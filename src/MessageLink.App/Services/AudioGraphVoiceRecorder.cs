using System.Runtime.InteropServices;
using MessageLink.Presentation.Services;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using Windows.Storage;
using WinRT;

namespace MessageLink.App.Services;

// The default microphone through an AudioGraph: one input node feeding a file node, which encodes AAC into the .m4a it
// is given, and a frame node the level meter reads. An unpackaged app has no manifest capability to declare; Windows
// answers from Settings > Privacy & security > Microphone ("Let desktop apps access your microphone") and refuses the
// input node with AccessDenied when either switch there is off. That refusal is reported, never worked around, and no
// setting is touched from here.
internal sealed class AudioGraphVoiceRecorder : IVoiceRecorder
{
    private AudioGraph? graph;
    private AudioDeviceInputNode? input;
    private AudioFileOutputNode? output;
    private AudioFrameOutputNode? meter;
    private int peakBits;
    private volatile bool failed;
    private bool disposed;
    // How the start went, for app.log: a fixed word and a status name.
    public string StartDetail { get; private set; } = "";

    public bool HasFailed => failed;

    public async Task<VoiceRecorderStart> StartAsync(string path, CancellationToken cancellationToken = default)
    {
        var created = await AudioGraph.CreateAsync(new AudioGraphSettings(AudioRenderCategory.Media)).AsTask(cancellationToken);
        if (created.Status != AudioGraphCreationStatus.Success)
        {
            // The graph keeps time by an output device; a PC with none cannot run one.
            StartDetail = "graph_" + created.Status;
            return VoiceRecorderStart.Failed;
        }
        graph = created.Graph;
        if (disposed) { Release(); return VoiceRecorderStart.Failed; }
        graph.UnrecoverableErrorOccurred += Graph_UnrecoverableErrorOccurred;

        CreateAudioDeviceInputNodeResult device;
        try { device = await graph.CreateDeviceInputNodeAsync(MediaCategory.Other).AsTask(cancellationToken); }
        catch (UnauthorizedAccessException) { StartDetail = "input_denied"; return VoiceRecorderStart.AccessDenied; }
        input = device.DeviceInputNode;
        if (disposed) { Release(); return VoiceRecorderStart.Failed; }
        if (device.Status != AudioDeviceNodeCreationStatus.Success || input is null)
        {
            StartDetail = "input_" + device.Status;
            return device.Status switch
            {
                AudioDeviceNodeCreationStatus.AccessDenied => VoiceRecorderStart.AccessDenied,
                AudioDeviceNodeCreationStatus.DeviceNotAvailable => VoiceRecorderStart.NoMicrophone,
                _ => VoiceRecorderStart.Failed,
            };
        }

        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(cancellationToken);
        if (disposed) { Release(); return VoiceRecorderStart.Failed; }
        // Mono AAC at 96 kbps, the lowest rate Windows' AAC encoder offers, at whichever of its two sample rates the graph
        // runs nearer; a voice needs no more. Should the encoder refuse that, its own default M4A profile is used instead.
        var rate = graph.EncodingProperties.SampleRate == 44100 ? 44100u : 48000u;
        var profile = MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low);
        profile.Audio = AudioEncodingProperties.CreateAac(rate, 1, 96000);
        var fileNode = await graph.CreateFileOutputNodeAsync(file, profile).AsTask(cancellationToken);
        if (fileNode.Status != AudioFileNodeCreationStatus.Success && !disposed)
            fileNode = await graph.CreateFileOutputNodeAsync(file, MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Low)).AsTask(cancellationToken);
        output = fileNode.FileOutputNode;
        if (disposed) { Release(); return VoiceRecorderStart.Failed; }
        if (fileNode.Status != AudioFileNodeCreationStatus.Success || output is null)
        {
            StartDetail = "file_" + fileNode.Status;
            return VoiceRecorderStart.Failed;
        }
        meter = graph.CreateFrameOutputNode();
        input.AddOutgoingConnection(output);
        input.AddOutgoingConnection(meter);
        graph.QuantumStarted += Graph_QuantumStarted;
        graph.Start();
        StartDetail = "started";
        return VoiceRecorderStart.Started;
    }

    public double TakeLevel() => BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref peakBits, 0));

    public async Task<bool> StopAsync()
    {
        if (graph is not { } running || output is not { } file || disposed) return false;
        running.QuantumStarted -= Graph_QuantumStarted;
        running.Stop();
        var result = await file.FinalizeAsync();
        return result == Windows.Media.Transcoding.TranscodeFailureReason.None && !failed && !disposed;
    }

    // The audio thread, every quantum (about 10 ms): the loudest sample it carried, kept until the meter reads it.
    private void Graph_QuantumStarted(AudioGraph sender, object args)
    {
        try
        {
            if (meter is not { } node) return;
            using var frame = node.GetFrame();
            using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out _);
            // The graph's own format: 32-bit floats, however many channels.
            var count = (int)(buffer.Length / sizeof(float));
            if (data == IntPtr.Zero || count <= 0) return;
            var samples = System.Buffers.ArrayPool<float>.Shared.Rent(count);
            try
            {
                Marshal.Copy(data, samples, 0, count);
                var peak = 0f;
                for (var i = 0; i < count; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
                int seen, next;
                do
                {
                    seen = Volatile.Read(ref peakBits);
                    if (BitConverter.Int32BitsToSingle(seen) >= peak) return;
                    next = BitConverter.SingleToInt32Bits(peak);
                }
                while (Interlocked.CompareExchange(ref peakBits, next, seen) != seen);
            }
            finally { System.Buffers.ArrayPool<float>.Shared.Return(samples); }
        }
        catch (Exception) { /* A frame the meter could not read leaves the bar where it was; the recording goes on. */ }
    }

    // The microphone unplugged or the audio service restarted: the graph cannot go on, and what it wrote is not kept.
    private void Graph_UnrecoverableErrorOccurred(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) => failed = true;

    // Stops without finishing the file, synchronously. A start still under way sees the flag after its next step and
    // lets go of whatever it made by then.
    public void Dispose()
    {
        disposed = true;
        Release();
    }

    private void Release()
    {
        var running = graph;
        graph = null;
        if (running is not null)
        {
            running.QuantumStarted -= Graph_QuantumStarted;
            running.UnrecoverableErrorOccurred -= Graph_UnrecoverableErrorOccurred;
            try { running.Stop(); } catch (Exception) { }
        }
        // The nodes first, so the file node lets go of the file before the caller deletes it.
        foreach (var node in new IDisposable?[] { meter, output, input })
            try { node?.Dispose(); } catch (Exception) { }
        meter = null; output = null; input = null;
        try { running?.Dispose(); } catch (Exception) { }
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMemoryBufferByteAccess
    {
        void GetBuffer(out IntPtr buffer, out uint capacity);
    }
}
