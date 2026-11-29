using ModularAudience.Audio;
using ModularAudience.Llama.Dj;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ModularAudience.Forms.Modules.Dj;

/// <summary>
/// Builds compact PCM16 WAV windows for the audio-capable LLM. Sample rate and channel count
/// are model-controlled; extraction, mono downmix and resampling run in parallel across CPU cores
/// so a lower-resolution request is fast and produces denser, cheaper payloads.
/// </summary>
internal static class DjAudioWindow
{
    internal const int DefaultSampleRate = 16000;
    internal const int MinSampleRate = 8000;
    internal const int MaxSampleRate = 48000;

    internal static int ClampSampleRate(double? value)
    {
        if (value is null or <= 0) return DefaultSampleRate;
        int rate = (int)Math.Round(value.Value, MidpointRounding.AwayFromZero);
        return Math.Clamp(rate, MinSampleRate, MaxSampleRate);
    }

    /// <summary>Encodes a rendered in-memory buffer (e.g. VocalSynth output) for model-facing preview.</summary>
    internal static Task<byte[]> CreateWavAsync(float[] data, int channels, int sourceRate,
        double durationSeconds, bool mono, int targetRate, CancellationToken ct = default,
        DjTimingStations? stations = null)
    {
        int sourceChannels = Math.Clamp(channels, 1, 2);
        if (data.Length == 0 || sourceRate <= 0) return Task.FromResult(Array.Empty<byte>());
        int frames = Math.Min(data.Length / sourceChannels,
            Math.Max(1, (int)Math.Ceiling(Math.Clamp(durationSeconds, 0.1, 30) * sourceRate)));
        stations?.Mark("audio_window_selected", $"{frames} frames");
        return EncodeParallelAsync(data, 0, frames, sourceChannels, sourceRate, mono,
            ClampSampleRate(targetRate), ct, stations);
    }

    internal static Task<byte[]> CreateWavAsync(AudioObj audio, double startSeconds, double durationSeconds,
        bool mono, int targetSampleRate, CancellationToken ct = default, DjTimingStations? stations = null)
    {
        float[] data = audio.Data ?? [];
        int channels = Math.Max(1, audio.Channels);
        int sampleRate = Math.Max(1, audio.SampleRate);
        int totalFrames = data.Length / channels;
        if (totalFrames == 0 || sampleRate <= 0) return Task.FromResult(Array.Empty<byte>());

        double maxStart = Math.Max(0, totalFrames / (double)sampleRate - 0.25);
        int startFrame = (int)Math.Clamp(startSeconds, 0, maxStart) * sampleRate;
        int frames = (int)Math.Clamp(durationSeconds, 0.1, 30) * sampleRate;
        frames = Math.Min(frames, totalFrames - startFrame);
        if (frames <= 0) return Task.FromResult(Array.Empty<byte>());

        stations?.Mark("audio_window_selected", $"{frames} frames @ {sampleRate}Hz");
        return EncodeParallelAsync(data, startFrame, frames, channels, sampleRate, mono, targetSampleRate, ct, stations);
    }

    internal static async Task<byte[]> CreateMixWavAsync(IEnumerable<AudioObj> tracks, double durationSeconds,
        bool mono, int targetSampleRate, CancellationToken ct = default, DjTimingStations? stations = null)
    {
        AudioObj[] sourceTracks = tracks
            .Where(a => a != null && !a.IsDisposed && a.Data != null && a.Data.Length > 0 && a.SampleRate > 0)
            .ToArray();
        if (sourceTracks.Length == 0) return Array.Empty<byte>();

        int mixRate = sourceTracks.Max(a => a.SampleRate);
        int mixFrames = (int)Math.Clamp(durationSeconds, 0.1, 20) * mixRate;
        float gain = 1f / sourceTracks.Length;

        // Each source track is extracted + resampled independently, in parallel.
        Task<float[]>[] extractions = sourceTracks.Select(a => Task.Run(async () =>
        {
            int channels = Math.Max(1, a.Channels);
            int available = a.Data.Length / channels;
            int frames = Math.Min(mixFrames, available);
            float[] monoSamples = await ToMonoParallelAsync(a.Data, 0, frames, channels, ct).ConfigureAwait(false);
            return await ResampleParallelAsync(monoSamples, a.SampleRate, targetSampleRate, ct).ConfigureAwait(false);
        }, ct)).ToArray();

        float[][] streams = await Task.WhenAll(extractions).ConfigureAwait(false);
        stations?.Mark("mix_extract_resample", $"{streams.Length} stream(s) -> {targetSampleRate}Hz");
        int outFrames = streams.Length == 0 ? 0 : streams.Max(s => s.Length);
        if (outFrames == 0) return Array.Empty<byte>();

        // Sum the parallel streams in parallel chunks as well.
        int chunk = ChunkSize(outFrames);
        var sums = new float[outFrames];
        Task[] sumsTasks = Enumerable.Range(0, (outFrames + chunk - 1) / chunk).Select(part => Task.Run(() =>
        {
            int from = part * chunk;
            int to = Math.Min(outFrames, from + chunk);
            for (int i = from; i < to; i++)
            {
                float value = 0;
                foreach (float[] stream in streams)
                    if (i < stream.Length) value += stream[i];
                sums[i] = value * gain;
            }
        }, ct)).ToArray();
        await Task.WhenAll(sumsTasks).ConfigureAwait(false);
        stations?.Mark("mix_sum", $"{outFrames} frames");

        var pcm = new byte[outFrames * sizeof(short)];
        await FillMonoPcmParallelAsync(sums, pcm, 0, outFrames, ct).ConfigureAwait(false);
        stations?.Mark("mix_pcm_encode", $"{pcm.Length} bytes");
        byte[] wav = BuildWav(pcm, 1, targetSampleRate);
        stations?.Mark("mix_wav_write", $"{wav.Length} bytes");
        return wav;
    }

    private static Task<byte[]> EncodeParallelAsync(float[] samples, int startFrame, int frames,
        int sourceChannels, int sourceRate, bool mono, int targetRate, CancellationToken ct,
        DjTimingStations? stations = null)
    {
        int outChannels = mono ? 1 : Math.Min(2, sourceChannels);
        int outFrames = sourceRate == targetRate
            ? frames
            : Math.Max(1, (int)Math.Round(frames * (targetRate / (double)sourceRate)));
        var pcm = new byte[outFrames * outChannels * sizeof(short)];

        int chunk = ChunkSize(outFrames);
        Task[] tasks = Enumerable.Range(0, (outFrames + chunk - 1) / chunk).Select(part => Task.Run(() =>
        {
            int from = part * chunk;
            int to = Math.Min(outFrames, from + chunk);
            int write = from * outChannels * sizeof(short);
            for (int outFrame = from; outFrame < to; outFrame++)
            {
                double sourcePosition = sourceRate == targetRate
                    ? outFrame
                    : outFrame * (sourceRate / (double)targetRate);
                int i0 = Math.Clamp((int)sourcePosition, 0, frames - 1);
                int i1 = Math.Clamp(i0 + 1, 0, frames - 1);
                double fraction = sourcePosition - i0;
                int base0 = (startFrame + i0) * sourceChannels;
                int base1 = (startFrame + i1) * sourceChannels;

                if (mono)
                {
                    double a = 0, b = 0;
                    for (int ch = 0; ch < sourceChannels; ch++)
                    {
                        a += samples[base0 + ch];
                        b += samples[base1 + ch];
                    }
                    WritePcmSample(pcm, ref write, (a + (b - a) * fraction) / sourceChannels);
                }
                else
                {
                    for (int ch = 0; ch < outChannels; ch++)
                    {
                        int src = Math.Min(ch, sourceChannels - 1);
                        double a = samples[base0 + src];
                        double b = samples[base1 + src];
                        WritePcmSample(pcm, ref write, a + (b - a) * fraction);
                    }
                }
            }
        }, ct)).ToArray();

        return Task.WhenAll(tasks).ContinueWith(_ =>
        {
            stations?.Mark("resample_pcm_encode", $"{outFrames} frames -> {targetRate}Hz {(mono ? "mono" : "stereo")}");
            byte[] wav = BuildWav(pcm, outChannels, targetRate);
            stations?.Mark("wav_write", $"{wav.Length} bytes");
            return wav;
        }, ct);
    }

    private static async Task<float[]> ToMonoParallelAsync(float[] data, int startFrame, int frames,
        int channels, CancellationToken ct)
    {
        var mono = new float[frames];
        int chunk = ChunkSize(frames);
        Task[] tasks = Enumerable.Range(0, (frames + chunk - 1) / chunk).Select(part => Task.Run(() =>
        {
            int from = part * chunk;
            int to = Math.Min(frames, from + chunk);
            for (int frame = from; frame < to; frame++)
            {
                int index = (startFrame + frame) * channels;
                double sum = 0;
                for (int ch = 0; ch < channels; ch++) sum += data[index + ch];
                mono[frame] = (float)(sum / channels);
            }
        }, ct)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return mono;
    }

    private static async Task<float[]> ResampleParallelAsync(float[] source, int sourceRate,
        int targetRate, CancellationToken ct)
    {
        if (sourceRate == targetRate) return source;
        int outFrames = Math.Max(1, (int)Math.Round(source.Length * (targetRate / (double)sourceRate)));
        var output = new float[outFrames];
        int chunk = ChunkSize(outFrames);
        Task[] tasks = Enumerable.Range(0, (outFrames + chunk - 1) / chunk).Select(part => Task.Run(() =>
        {
            int from = part * chunk;
            int to = Math.Min(outFrames, from + chunk);
            for (int outFrame = from; outFrame < to; outFrame++)
            {
                double position = outFrame * (sourceRate / (double)targetRate);
                int i0 = Math.Clamp((int)position, 0, source.Length - 1);
                int i1 = Math.Clamp(i0 + 1, 0, source.Length - 1);
                double fraction = position - i0;
                output[outFrame] = source[i0] + (source[i1] - source[i0]) * (float)fraction;
            }
        }, ct)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return output;
    }

    private static async Task FillMonoPcmParallelAsync(float[] samples, byte[] pcm, int start, int frames,
        CancellationToken ct)
    {
        int chunk = ChunkSize(frames);
        Task[] tasks = Enumerable.Range(0, (frames + chunk - 1) / chunk).Select(part => Task.Run(() =>
        {
            int from = start + part * chunk;
            int to = Math.Min(start + frames, from + chunk);
            int write = from * sizeof(short);
            for (int i = from; i < to; i++) WritePcmSample(pcm, ref write, samples[i]);
        }, ct)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static int ChunkSize(int frames) =>
        Math.Max(2048, (int)Math.Ceiling(frames / (double)Math.Max(1, Environment.ProcessorCount * 2)));

    private static void WritePcmSample(byte[] pcm, ref int write, double value)
    {
        short s = (short)Math.Clamp(Math.Round(value * short.MaxValue), short.MinValue, short.MaxValue);
        pcm[write++] = (byte)(s & 0xFF);
        pcm[write++] = (byte)((s >> 8) & 0xFF);
    }

    private static byte[] BuildWav(byte[] pcm, int channels, int sampleRate)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + pcm.Length);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * sizeof(short));
        writer.Write((short)(channels * sizeof(short)));
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }
}
