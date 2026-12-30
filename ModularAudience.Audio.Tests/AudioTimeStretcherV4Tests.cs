using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModularAudience.Audio;
using ModularAudience.Audio.Processors_V4;

namespace ModularAudience.Audio.Tests
{
    // Regression tests for the IndexOutOfRangeException reported from
    // AudioTimeStretcher.CorrelateProfile during TimeStretchAudioAsync.
    [TestClass]
    public sealed class AudioTimeStretcherV4Tests
    {
        private static AudioObj CreateAudio(float[] data, int channels, int sampleRate = 44100)
        {
            return new AudioObj
            {
                Name = "V4StretchRegression",
                Data = data,
                SampleRate = sampleRate,
                Channels = channels,
                BitDepth = 32,
                Length = data.Length,
                // Guard against division by zero when the test intentionally
                // supplies broken channel metadata (Channels = 0).
                Duration = TimeSpan.FromSeconds(data.Length / (double)(sampleRate * Math.Max(1, channels)))
            };
        }

        [TestMethod]
        public async Task StretchWithDefaultParametersProducesFiniteAudioOfTargetLength()
        {
            const int sampleRate = 44100;
            float[] mono = AudioTestData.Tone(sampleRate, 500, 440, 1, 1);
            using AudioObj audio = CreateAudio(mono, channels: 1);

            AudioObj stretched = await AudioTimeStretcher.TimeStretchAudioAsync(
                audio, 1.25, new TimeStretchParams(), progress: null);

            Assert.AreEqual((int)Math.Round(mono.Length * 1.25), stretched.Data.Length);
            Assert.IsTrue(stretched.Data.All(float.IsFinite));
        }

        [TestMethod]
        public async Task StretchStereoWithDefaultParametersDoesNotThrow()
        {
            const int sampleRate = 44100;
            float[] mono = AudioTestData.Tone(sampleRate, 500, 440, 1, 1);
            float[] stereo = AudioTestData.Stereo(mono, oppositePhase: false);
            using AudioObj audio = CreateAudio(stereo, channels: 2);

            AudioObj stretched = await AudioTimeStretcher.TimeStretchAudioAsync(
                audio, 0.8, new TimeStretchParams(), progress: null);

            // 0.8 factor: ~0.8 * frames rounded, both channels interleaved
            int expectedFrames = (int)Math.Round((stereo.Length / 2.0) * 0.8);
            Assert.AreEqual(expectedFrames * 2, stretched.Data.Length);
            Assert.IsTrue(stretched.Data.All(float.IsFinite));
        }

        [TestMethod]
        public async Task StretchFallsBackToMonoWhenChannelMetadataIsZero()
        {
            // The original crash scenario class: windowed reads indexed past the buffer end
            // because the frame count did not match the actual data layout.
            const int sampleRate = 44100;
            float[] mono = AudioTestData.Tone(sampleRate, 300, 220, 1, 1);
            using AudioObj audio = CreateAudio(mono, channels: 0); // broken metadata

            AudioObj stretched = await AudioTimeStretcher.TimeStretchAudioAsync(
                audio, 1.5, new TimeStretchParams(), progress: null);

            Assert.IsTrue(stretched.Data.Length > 0);
            Assert.IsTrue(stretched.Data.All(float.IsFinite));
        }

        [TestMethod]
        public async Task StretchFactorOneReturnsCloneWithoutProcessing()
        {
            const int sampleRate = 44100;
            float[] mono = AudioTestData.Tone(sampleRate, 200, 330, 1, 1);
            using AudioObj audio = CreateAudio(mono, channels: 1);

            AudioObj copy = await AudioTimeStretcher.TimeStretchAudioAsync(
                audio, 1.0, new TimeStretchParams(), progress: null);

            Assert.AreEqual(audio.Data.Length, copy.Data.Length);
            CollectionAssert.AreEqual(audio.Data, copy.Data);
        }
    }
}