using ModularAudience.Audio;
using System.Text;

namespace ModularAudience.Forms.Helpers
{
    /// <summary>
    /// Encodes a region of an AudioObj as a compact PCM16 WAV payload for the
    /// OpenAI-compatible input_audio block (same pattern as DjAudioWindow.BuildWav).
    /// </summary>
    internal static class AskLlmWavHelper
    {
        /// <summary>
        /// Extracts [regionStartSample, regionEndSample) from the audio (per-channel samples,
        /// 0-based from the audio start), converts to 16-bit PCM and wraps it in a RIFF/WAVE header.
        /// </summary>
        internal static byte[] Create(AudioObj audio, long regionStartSample, long regionEndSample)
        {
            int channels = Math.Max(1, audio.Channels);
            int sampleRate = Math.Max(1, audio.SampleRate);
            long totalSamples = audio.Data?.LongLength ?? 0L;

            regionStartSample = Math.Clamp(regionStartSample, 0L, totalSamples);
            regionEndSample = Math.Clamp(regionEndSample, regionStartSample, totalSamples);
            regionStartSample -= regionStartSample % channels;
            if (regionEndSample > regionStartSample)
            {
                regionEndSample -= (regionEndSample - regionStartSample) % channels;
            }

            int sampleCount = (int)(regionEndSample - regionStartSample);
            if (sampleCount <= 0 || audio.Data == null)
            {
                throw new InvalidOperationException("The audio region to analyze is empty.");
            }

            var pcm = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                float value = Math.Clamp(audio.Data[regionStartSample + i], -1.0f, 1.0f);
                pcm[i] = (short)(value * short.MaxValue);
            }

            byte[] pcmBytes = new byte[pcm.Length * sizeof(short)];
            Buffer.BlockCopy(pcm, 0, pcmBytes, 0, pcmBytes.Length);
            return BuildWav(pcmBytes, channels, sampleRate);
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
}
