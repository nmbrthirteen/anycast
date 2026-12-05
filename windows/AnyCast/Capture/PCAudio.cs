using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AnyCast;

// Captures what the PC is playing. WASAPI loopback taps the mix before the endpoint's volume and mute,
// which is what lets PCAudio.Mute silence the speakers while the TV still gets the sound.
sealed class LoopbackAudio : IDisposable
{
    private readonly WasapiLoopbackCapture capture = new();
    private readonly Action<float[]> onSamples;
    private readonly int channels;
    private readonly double step;
    private readonly bool isFloat;
    private double position;
    private (float Left, float Right) previous;

    public LoopbackAudio(int sampleRate, Action<float[]> onSamples)
    {
        this.onSamples = onSamples;
        var format = capture.WaveFormat;
        channels = format.Channels;
        isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
        step = format.SampleRate / (double)sampleRate;
        Log.Write($"loopback audio {format.SampleRate} Hz, {channels} channels, {format.BitsPerSample} bit {(isFloat ? "float" : "pcm")}");
        capture.DataAvailable += (_, e) => Convert(e.Buffer, e.BytesRecorded);
        capture.RecordingStopped += (_, e) => { if (e.Exception is not null) Log.Write($"loopback audio stopped: {e.Exception.Message}"); };
        capture.StartRecording();
    }

    // Stereo at the encoder's rate, resampled linearly when the device runs at another rate (often 44.1 kHz).
    private void Convert(byte[] buffer, int count)
    {
        var bytesPerSample = isFloat ? 4 : 2;
        var frames = count / (bytesPerSample * channels);
        if (frames == 0) return;
        var left = new float[frames];
        var right = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            var offset = i * channels * bytesPerSample;
            left[i] = Sample(buffer, offset);
            right[i] = channels > 1 ? Sample(buffer, offset + bytesPerSample) : left[i];
        }
        if (step == 1)
        {
            var interleaved = new float[frames * 2];
            for (var i = 0; i < frames; i++) (interleaved[i * 2], interleaved[i * 2 + 1]) = (left[i], right[i]);
            onSamples(interleaved);
            return;
        }
        var output = new List<float>((int)(frames / step * 2) + 4);
        while (position < frames)
        {
            var index = (int)position;
            var fraction = (float)(position - index);
            var (l0, r0) = index == 0 ? previous : (left[index - 1], right[index - 1]);
            output.Add(l0 + (left[index] - l0) * fraction);
            output.Add(r0 + (right[index] - r0) * fraction);
            position += step;
        }
        position -= frames;
        previous = (left[^1], right[^1]);
        onSamples([.. output]);
    }

    private float Sample(byte[] buffer, int offset) =>
        isFloat ? BitConverter.ToSingle(buffer, offset) : BitConverter.ToInt16(buffer, offset) / 32768f;

    public void Dispose()
    {
        try { capture.StopRecording(); } catch (Exception) { }
        capture.Dispose();
    }
}

static class PCAudio
{
    private const string MutedKey = "mutedByAnyCast";
    private static bool muted;

    // A crash or force quit skips Restore, so the next launch unmutes what AnyCast muted.
    public static void RestoreAfterCrash()
    {
        if (muted || !Store.Get(MutedKey, false)) return;
        SetMute(false);
        Store.Set(MutedKey, false);
    }

    public static void Mute()
    {
        if (muted) return;
        try
        {
            using var device = DefaultOutput();
            if (device.AudioEndpointVolume.Mute) return;
            device.AudioEndpointVolume.Mute = true;
            muted = true;
            Store.Set(MutedKey, true);
        }
        catch (Exception error) { Log.Write($"couldn't mute: {error.Message}"); }
    }

    public static void Restore()
    {
        if (!muted) return;
        SetMute(false);
        muted = false;
        Store.Set(MutedKey, false);
    }

    private static void SetMute(bool mute)
    {
        try
        {
            using var device = DefaultOutput();
            device.AudioEndpointVolume.Mute = mute;
        }
        catch (Exception error) { Log.Write($"couldn't change mute: {error.Message}"); }
    }

    private static MMDevice DefaultOutput()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }
}
