#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using ModularAudience.Audio.Processing.DTOs;

namespace ModularAudience.Audio.Processing
{
    public static partial class AudioVisualizerProcessor
    {
        // =====================================================================
        // Advanced visualizer modes (6..18). Every mode is compatible with
        // every VisualizerShape / VisualizerColorTheme / background layer.
        // =====================================================================

        private static void RenderAdvancedMode(
            VisualizerConfig config,
            float[] interleaved,
            int channels,
            int sampleRate,
            int width,
            int height,
            long startSample,
            long endSample,
            double timeSeconds,
            byte[] dst,
            VisualizerState state,
            IEnumerable<TimedOverlayString>? overlayStrings)
        {
            switch (config.Mode)
            {
                case VisualizerMode.SpectrumCurve:
                    RenderSpectrumCurve(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst, state);
                    break;
                case VisualizerMode.Spectrogram:
                    RenderSpectrogram(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst);
                    break;
                case VisualizerMode.OscilloscopeXY:
                    RenderOscilloscope(config, interleaved, channels, startSample, endSample, width, height, dst);
                    break;
                case VisualizerMode.CircularSpectrum:
                    RenderCircularSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst, state);
                    break;
                case VisualizerMode.ParticleField:
                    RenderParticleField(config, interleaved, channels, startSample, endSample, width, height, dst, state, timeSeconds);
                    break;
                case VisualizerMode.SpiralWave:
                    RenderSpiralWave(config, interleaved, channels, startSample, endSample, width, height, dst, timeSeconds);
                    break;
                case VisualizerMode.WaterfallBars:
                    RenderWaterfallBars(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst);
                    break;
                case VisualizerMode.MirrorWave:
                    RenderMirrorWave(config, interleaved, channels, startSample, endSample, width, height, dst);
                    break;
                case VisualizerMode.EnvelopeHistory:
                    RenderEnvelopeHistory(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst, state);
                    break;
                case VisualizerMode.BeatGrid:
                    RenderBeatGrid(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst, state);
                    break;
                case VisualizerMode.Tunnel:
                    RenderTunnel(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst, timeSeconds);
                    break;
                case VisualizerMode.VinylGroove:
                    RenderVinylGroove(config, interleaved, channels, startSample, endSample, width, height, dst, timeSeconds);
                    break;
                case VisualizerMode.Starburst:
                    RenderStarburst(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst, state);
                    break;
                case VisualizerMode.MatrixRain:
                    RenderMatrixRain(config, interleaved, channels, sampleRate, startSample, endSample, width, height, dst);
                    break;
            }

            RenderOverlayStrings(dst, width, height, overlayStrings, startSample / (double) Math.Max(1, sampleRate));
        }

        // ---------------------------------------------------------------------
        // Individual modes
        // ---------------------------------------------------------------------

        private static void RenderSpectrumCurve(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst, VisualizerState state)
        {
            var opt = config.Options;
            int points = Math.Clamp(opt.Steps > 0 ? opt.Steps : width, 16, Math.Max(16, width));
            float[] spectrum = ComputeSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, points, state, "curve");

            int prevX = 0;
            int prevY = height - 2;
            for (int i = 0; i < points; i++)
            {
                int x = (int) Math.Round(i * (width - 1) / (double) Math.Max(1, points - 1));
                int y = height - 2 - (int) Math.Round(spectrum[i] * (height - 4));
                if (i > 0)
                {
                    DrawStyledLine(dst, width, height, prevX, prevY, x, y, config, i / (float) points);
                }
                prevX = x;
                prevY = y;
            }

            // subtle mirrored reflection
            if (opt.BarsMirror)
            {
                prevX = 0;
                prevY = 2;
                for (int i = 0; i < points; i++)
                {
                    int x = (int) Math.Round(i * (width - 1) / (double) Math.Max(1, points - 1));
                    int y = 2 + (int) Math.Round(spectrum[i] * (height / 3f));
                    if (i > 0)
                    {
                        DrawStyledLine(dst, width, height, prevX, prevY, x, y, config, 1f - i / (float) points);
                    }
                    prevX = x;
                    prevY = y;
                }
            }
        }

        private static void RenderSpectrogram(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst)
        {
            var opt = config.Options;
            int rows = Math.Clamp(opt.Steps, 16, Math.Max(16, height / 2));
            int bands = Math.Clamp(opt.SpectrumBarCount, 8, 256);
            int fft = ClampPow2(opt.FftSize, 256, 2048);
            int hop = Math.Max(1, (int) ((endSample - startSample) / (double) rows));

            for (int row = 0; row < rows; row++)
            {
                long rowStart = Math.Max(0, startSample - (rows - 1 - row) * hop);
                long rowEnd = Math.Min(interleaved.LongLength / Math.Max(1, channels), rowStart + fft);
                if (rowEnd <= rowStart)
                {
                    continue;
                }

                float[] magnitudes = ComputeWindowSpectrum(config, interleaved, channels, rowStart, rowEnd, fft);
                int y = height - 1 - (int) Math.Round(row * (height - 1) / (double) rows);

                for (int x = 0; x < width; x++)
                {
                    float u = x / (float) width;
                    int bin = Math.Clamp((int) Math.Floor(Math.Pow(u, 1.8) * (magnitudes.Length - 1)), 0, magnitudes.Length - 1);
                    float db = 20f * (float) Math.Log10(magnitudes[bin] + 1e-9);
                    float v = Math.Clamp((db - opt.SpectrumMinDb) / (opt.SpectrumMaxDb - opt.SpectrumMinDb), 0f, 1f);
                    var c = Palette(v, opt, u);
                    BlendPixel(dst, width, height, x, y, c.b, c.g, c.r, 255);
                    if (y + 1 < height)
                    {
                        BlendPixel(dst, width, height, x, y + 1, c.b, c.g, c.r, 200);
                    }
                }
            }
        }

        private static void RenderOscilloscope(
            VisualizerConfig config, float[] interleaved, int channels,
            long startSample, long endSample, int width, int height, byte[] dst)
        {
            var opt = config.Options;
            int count = Math.Clamp(opt.Steps * 4, 128, 4096);
            float[] xs = CollectMono(interleaved, channels, startSample, endSample, count, opt, channel: 0);
            float[] ys = channels > 1
                ? CollectMono(interleaved, channels, startSample, endSample, count, opt, channel: 1)
                : CollectMono(interleaved, channels, startSample, endSample, count, opt, channel: 0, delay: count / 4);

            int prevX = width / 2, prevY = height / 2;
            for (int i = 0; i < count; i++)
            {
                int x = Math.Clamp((int) Math.Round(width / 2f + xs[i] * width * 0.46f), 0, width - 1);
                int y = Math.Clamp((int) Math.Round(height / 2f - ys[i] * height * 0.46f), 0, height - 1);
                if (i > 0)
                {
                    DrawStyledLine(dst, width, height, prevX, prevY, x, y, config, i / (float) count);
                }
                prevX = x;
                prevY = y;
            }
        }

        private static void RenderCircularSpectrum(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst, VisualizerState state)
        {
            var opt = config.Options;
            int bars = Math.Clamp(opt.SpectrumBarCount, 16, 256);
            float[] spectrum = ComputeSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, bars, state, "circular");

            int cx = width / 2, cy = height / 2;
            float minDim = Math.Min(width, height);
            float inner = Math.Clamp(opt.RadialInnerRadius, 0.02f, 0.8f) * minDim / 2f;
            float outer = Math.Clamp(opt.RadialOuterRadius, 0.05f, 0.95f) * minDim / 2f;
            float rotation = opt.RadialRotation + opt.Rotation + (float) (startSample / (double) sampleRate * opt.RotationSpeed);

            for (int i = 0; i < bars; i++)
            {
                double angle = rotation + i * Math.PI * 2.0 / bars;
                float len = inner + spectrum[i] * (outer - inner);
                int x0 = cx + (int) Math.Round(Math.Cos(angle) * inner);
                int y0 = cy + (int) Math.Round(Math.Sin(angle) * inner);
                int x1 = cx + (int) Math.Round(Math.Cos(angle) * len);
                int y1 = cy + (int) Math.Round(Math.Sin(angle) * len);
                DrawStyledLine(dst, width, height, x0, y0, x1, y1, config, i / (float) bars);
            }
        }

        private static void RenderParticleField(
            VisualizerConfig config, float[] interleaved, int channels,
            long startSample, long endSample, int width, int height,
            byte[] dst, VisualizerState state, double timeSeconds)
        {
            var opt = config.Options;
            int count = Math.Clamp(opt.Steps, 32, 1024);
            float rms = ComputeRms(interleaved, channels, startSample, endSample, opt);

            state.ParticlesX ??= new float[count];
            state.ParticlesY ??= new float[count];
            state.ParticlesVX ??= new float[count];
            state.ParticlesVY ??= new float[count];

            if (!state.ParticleInitialized || state.ParticlesX.Length != count)
            {
                state.ParticlesX = new float[count];
                state.ParticlesY = new float[count];
                state.ParticlesVX = new float[count];
                state.ParticlesVY = new float[count];
                for (int i = 0; i < count; i++)
                {
                    ResetParticle(state, i, width, height, rms);
                }
                state.ParticleInitialized = true;
            }

            float cx = width / 2f, cy = height / 2f;
            for (int i = 0; i < count; i++)
            {
                state.ParticlesX[i] += state.ParticlesVX[i] * (0.5f + rms * 2.5f);
                state.ParticlesY[i] += state.ParticlesVY[i] * (0.5f + rms * 2.5f);

                float dx = state.ParticlesX[i] - cx;
                float dy = state.ParticlesY[i] - cy;
                if (dx * dx + dy * dy > (width * width + height * height) || rms > 0.75f)
                {
                    ResetParticle(state, i, width, height, rms);
                }

                var c = Palette(i / (float) count, opt, i / (float) count);
                int x = Math.Clamp((int) Math.Round(state.ParticlesX[i]), 0, width - 1);
                int y = Math.Clamp((int) Math.Round(state.ParticlesY[i]), 0, height - 1);
                DrawStyledDot(dst, width, height, x, y, Math.Max(1, opt.LineThickness), config, c);
            }
            _ = timeSeconds;
        }

        private static void ResetParticle(VisualizerState state, int i, int width, int height, float rms)
        {
            double angle = (i * 2.399963 + rms * 13.0) % (Math.PI * 2.0);
            float speed = 0.6f + (i % 17) / 17f * 2.2f;
            state.ParticlesX![i] = width / 2f;
            state.ParticlesY![i] = height / 2f;
            state.ParticlesVX![i] = (float) Math.Cos(angle) * speed;
            state.ParticlesVY![i] = (float) Math.Sin(angle) * speed;
        }

        private static void RenderSpiralWave(
            VisualizerConfig config, float[] interleaved, int channels,
            long startSample, long endSample, int width, int height, byte[] dst, double timeSeconds)
        {
            var opt = config.Options;
            int steps = Math.Clamp(opt.Steps, 64, 2048);
            float[] samples = CollectMono(interleaved, channels, startSample, endSample, steps, opt);
            int cx = width / 2, cy = height / 2;
            float maxR = Math.Min(width, height) * 0.46f;
            float rotation = opt.Rotation + (float) (timeSeconds * opt.RotationSpeed);

            int prevX = cx, prevY = cy;
            for (int i = 0; i < steps; i++)
            {
                float u = i / (float) (steps - 1);
                float angle = rotation + u * (float) (Math.PI * 12.0);
                float r = u * maxR * (1f + samples[i] * 0.25f * opt.Intensity);
                int x = Math.Clamp(cx + (int) Math.Round(Math.Cos(angle) * r), 0, width - 1);
                int y = Math.Clamp(cy + (int) Math.Round(Math.Sin(angle) * r), 0, height - 1);
                if (i > 0)
                {
                    DrawStyledLine(dst, width, height, prevX, prevY, x, y, config, u);
                }
                prevX = x;
                prevY = y;
            }
        }

        private static void RenderWaterfallBars(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst)
        {
            var opt = config.Options;
            int bands = Math.Clamp(opt.SpectrumBarCount, 16, 128);
            int rows = Math.Clamp(opt.Steps / 2, 8, 32);
            int fft = ClampPow2(opt.FftSize, 256, 1024);
            int hop = Math.Max(1, (int) ((endSample - startSample) / (double) rows));

            for (int row = rows - 1; row >= 0; row--)
            {
                long rowStart = Math.Max(0, endSample - row * hop - fft);
                long rowEnd = Math.Min(interleaved.LongLength / Math.Max(1, channels), rowStart + fft);
                if (rowEnd <= rowStart)
                {
                    continue;
                }

                float[] mag = ComputeWindowSpectrum(config, interleaved, channels, rowStart, rowEnd, fft);
                float depth = row / (float) rows;
                int baseY = height - 1 - (int) (depth * height * 0.45f);
                int rowH = Math.Max(1, (int) (height * 0.06f * (1f - depth * 0.6f)));

                for (int b = 0; b < bands; b++)
                {
                    int bin = Math.Clamp((int) Math.Floor(Math.Pow(b / (float) bands, 2.0) * (mag.Length - 1)), 0, mag.Length - 1);
                    float db = 20f * (float) Math.Log10(mag[bin] + 1e-9);
                    float v = Math.Clamp((db - opt.SpectrumMinDb) / (opt.SpectrumMaxDb - opt.SpectrumMinDb), 0f, 1f);
                    int x = (int) Math.Round(b * width / (float) bands + depth * width * 0.06f);
                    int bw = Math.Max(1, (int) (width / (float) bands - 1));
                    int bh = Math.Max(1, (int) (v * rowH));
                    DrawStyledBar(dst, width, height, x, baseY - bh, x + bw - 1, baseY, config, b / (float) bands);
                }
            }
        }

        private static void RenderMirrorWave(
            VisualizerConfig config, float[] interleaved, int channels,
            long startSample, long endSample, int width, int height, byte[] dst)
        {
            var opt = config.Options;
            int points = Math.Clamp(opt.Steps, 32, Math.Max(32, width));
            float[] samples = CollectMono(interleaved, channels, startSample, endSample, points, opt);
            int cy = height / 2;

            for (int quadrant = 0; quadrant < 4; quadrant++)
            {
                int prevX = width / 2, prevY = cy;
                for (int i = 0; i < points; i++)
                {
                    int x = (int) Math.Round(width / 2f + (quadrant % 2 == 0 ? 1 : -1) * i * width / 2f / points);
                    int y = (int) Math.Round(cy + (quadrant < 2 ? -1 : 1) * samples[i] * height * 0.45f * opt.Intensity);
                    x = Math.Clamp(x, 0, width - 1);
                    y = Math.Clamp(y, 0, height - 1);
                    if (i > 0)
                    {
                        DrawStyledLine(dst, width, height, prevX, prevY, x, y, config, i / (float) points);
                    }
                    prevX = x;
                    prevY = y;
                }
            }
        }

        private static void RenderEnvelopeHistory(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst, VisualizerState state)
        {
            var opt = config.Options;
            int count = Math.Clamp(opt.Steps, 32, Math.Max(32, width));
            state.EnvelopeHistory ??= new float[count];
            if (state.EnvelopeHistory.Length != count)
            {
                state.EnvelopeHistory = new float[count];
            }

            int hop = Math.Max(1, (int) ((endSample - startSample) / (double) count));
            for (int i = 0; i < count; i++)
            {
                long a = Math.Max(0, startSample - (count - 1 - i) * hop);
                long b = Math.Min(interleaved.LongLength / Math.Max(1, channels), a + hop);
                float rms = b > a ? ComputeRms(interleaved, channels, a, b, opt) : 0f;
                state.EnvelopeHistory[i] = Lerp(state.EnvelopeHistory[i], rms, Math.Clamp(opt.Attack, 0.01f, 1f));
            }

            int prevX = 0;
            int prevY = height - 2;
            for (int i = 0; i < count; i++)
            {
                int x = (int) Math.Round(i * (width - 1) / (float) Math.Max(1, count - 1));
                int y = height - 2 - (int) Math.Round(state.EnvelopeHistory[i] * (height - 4));
                DrawStyledLine(dst, width, height, prevX, prevY, x, y, config, i / (float) count);
                DrawStyledBar(dst, width, height, x, y, x, height - 2, config, i / (float) count);
                prevX = x;
                prevY = y;
            }
        }

        private static void RenderBeatGrid(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst, VisualizerState state)
        {
            var opt = config.Options;
            int cols = Math.Clamp(opt.Steps, 4, 64);
            int rows = Math.Max(2, cols / 2);
            int bands = Math.Clamp(opt.SpectrumBarCount, 8, 256);
            float[] spectrum = ComputeSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, bands, state, "grid");

            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    float band = spectrum[(col + row) % bands];
                    float pulse = Math.Clamp(band * (1f - row / (float) rows) * opt.Intensity, 0f, 1f);
                    if (pulse < 0.06f)
                    {
                        continue;
                    }

                    int cellW = width / cols;
                    int cellH = height / rows;
                    int cx = col * cellW + cellW / 2;
                    int cy = row * cellH + cellH / 2;
                    int size = Math.Max(1, (int) (Math.Min(cellW, cellH) * 0.45f));
                    int x0 = cx - (int) (size * pulse);
                    int y0 = cy - (int) (size * pulse);
                    int x1 = cx + (int) (size * pulse);
                    int y1 = cy + (int) (size * pulse);
                    DrawStyledBar(dst, width, height, x0, y0, x1, y1, config, (col + row) / (float) (cols + rows));
                }
            }
        }

        private static void RenderTunnel(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst, double timeSeconds)
        {
            var opt = config.Options;
            int bands = Math.Clamp(opt.SpectrumBarCount, 8, 128);
            float[] spectrum = ComputeSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, bands, state: null, stateKey: "tunnel");
            int layers = Math.Clamp(opt.Steps / 2, 8, 64);
            int cx = width / 2, cy = height / 2;
            float rotation = opt.Rotation + (float) (timeSeconds * opt.RotationSpeed);

            for (int layer = layers - 1; layer >= 0; layer--)
            {
                float t = layer / (float) layers;
                float r = (1f - t) * Math.Min(width, height) * 0.48f;
                float energy = spectrum[layer % bands];
                r *= 1f + energy * 0.18f;
                var c = Palette(t, opt, t);
                int x0 = cx - (int) r, x1 = cx + (int) r;
                int y0 = cy - (int) r, y1 = cy + (int) r;

                if (config.Shape == VisualizerShape.Dots)
                {
                    const int dots = 24;
                    for (int d = 0; d < dots; d++)
                    {
                        double a = rotation + d * Math.PI * 2.0 / dots;
                        int x = Math.Clamp(cx + (int) Math.Round(Math.Cos(a) * r), 0, width - 1);
                        int y = Math.Clamp(cy + (int) Math.Round(Math.Sin(a) * r), 0, height - 1);
                        BlendPixel(dst, width, height, x, y, c.b, c.g, c.r, c.a);
                    }
                }
                else
                {
                    DrawStyledLine(dst, width, height, x0, y0, x1, y0, config, t);
                    DrawStyledLine(dst, width, height, x1, y0, x1, y1, config, t);
                    DrawStyledLine(dst, width, height, x1, y1, x0, y1, config, t);
                    DrawStyledLine(dst, width, height, x0, y1, x0, y0, config, t);
                }
            }
        }

        private static void RenderVinylGroove(
            VisualizerConfig config, float[] interleaved, int channels,
            long startSample, long endSample, int width, int height, byte[] dst, double timeSeconds)
        {
            var opt = config.Options;
            int grooves = Math.Clamp(opt.RadialSteps / 8, 24, 128);
            float[] samples = CollectMono(interleaved, channels, startSample, endSample, grooves, opt);
            int cx = width / 2, cy = height / 2;
            float maxR = Math.Min(width, height) * 0.46f;
            float rotation = opt.Rotation + (float) (timeSeconds * Math.Max(0.1f, opt.RotationSpeed));

            for (int groove = 0; groove < grooves; groove++)
            {
                float r = maxR * (0.25f + 0.75f * groove / (float) grooves);
                float wobble = samples[groove] * 3f * opt.Intensity;
                var c = Palette(groove / (float) grooves, opt, groove / (float) grooves);
                int segments = 96;
                for (int s = 0; s < segments; s++)
                {
                    double a = rotation + s * Math.PI * 2.0 / segments;
                    float rr = r + (float) Math.Sin(a * 7 + groove) * wobble;
                    int x = Math.Clamp(cx + (int) Math.Round(Math.Cos(a) * rr), 0, width - 1);
                    int y = Math.Clamp(cy + (int) Math.Round(Math.Sin(a) * rr), 0, height - 1);
                    if (config.Shape == VisualizerShape.Dots)
                    {
                        if (s % 3 == 0)
                        {
                            DrawStyledDot(dst, width, height, x, y, 1, config, c);
                        }
                    }
                    else
                    {
                        BlendPixel(dst, width, height, x, y, c.b, c.g, c.r, c.a);
                    }
                }
            }
        }

        private static void RenderStarburst(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst, VisualizerState state)
        {
            var opt = config.Options;
            int rays = Math.Clamp(opt.Steps, 16, 512);
            float[] spectrum = ComputeSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, rays, state, "burst");
            int cx = width / 2, cy = height / 2;
            float rotation = opt.Rotation + opt.RadialRotation;

            for (int i = 0; i < rays; i++)
            {
                double a = rotation + i * Math.PI * 2.0 / rays;
                float r = Math.Min(width, height) * 0.48f * spectrum[i] * opt.Intensity;
                int x1 = Math.Clamp(cx + (int) Math.Round(Math.Cos(a) * r), 0, width - 1);
                int y1 = Math.Clamp(cy + (int) Math.Round(Math.Sin(a) * r), 0, height - 1);
                DrawStyledLine(dst, width, height, cx, cy, x1, y1, config, i / (float) rays);
            }
        }

        private static void RenderMatrixRain(
            VisualizerConfig config, float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int width, int height, byte[] dst)
        {
            var opt = config.Options;
            int cols = Math.Clamp(opt.BarCount, 8, 256);
            float[] spectrum = ComputeSpectrum(config, interleaved, channels, sampleRate, startSample, endSample, cols, state: null, stateKey: "rain");
            double t = startSample / (double) Math.Max(1, sampleRate);

            for (int col = 0; col < cols; col++)
            {
                float energy = spectrum[col];
                float speed = 20f + energy * 400f;
                int x = (int) Math.Round(col * (width - 1) / (float) Math.Max(1, cols - 1));
                int head = (int) Math.Round((t * speed + col * 137.5f) % (height + 40)) - 20;
                int trail = Math.Max(1, (int) (8 + energy * height * 0.35f));

                for (int k = 0; k < trail; k++)
                {
                    int y = head - k;
                    if (y < 0 || y >= height)
                    {
                        continue;
                    }

                    float fade = 1f - k / (float) trail;
                    var c = Palette(fade, opt, col / (float) cols);
                    int size = Math.Max(1, opt.LineThickness);
                    if (config.Shape == VisualizerShape.Dots || k % 2 == 0)
                    {
                        DrawStyledDot(dst, width, height, x, y, size, config, c);
                    }
                    else
                    {
                        BlendPixel(dst, width, height, x, y, c.b, c.g, c.r, c.a);
                    }
                }
            }
        }

        // ---------------------------------------------------------------------
        // Audio analysis helpers
        // ---------------------------------------------------------------------

        private static float MonoSample(float[] interleaved, int channels, long sample, int channel = -1)
        {
            long baseIdx = sample * Math.Max(1, channels);
            if (baseIdx < 0 || baseIdx >= interleaved.LongLength)
            {
                return 0f;
            }

            if (channel >= 0 && channel < channels)
            {
                return Math.Clamp(interleaved[baseIdx + Math.Min(channel, channels - 1)], -1f, 1f);
            }

            float sum = 0f;
            int count = 0;
            for (int c = 0; c < channels; c++)
            {
                long idx = baseIdx + c;
                if (idx >= 0 && idx < interleaved.LongLength)
                {
                    sum += interleaved[idx];
                    count++;
                }
            }

            return count > 0 ? Math.Clamp(sum / count, -1f, 1f) : 0f;
        }

        private static float[] CollectMono(
            float[] interleaved, int channels, long startSample, long endSample,
            int count, VisualizerOptions opt, int channel = -1, int delay = 0)
        {
            var result = new float[count];
            long total = Math.Max(1, endSample - startSample);
            float gain = Math.Max(0f, opt.Amplification) * Math.Clamp(opt.Sensitivity, 0f, 1f) * opt.Intensity;

            for (int i = 0; i < count; i++)
            {
                long s = startSample + (long) (i * total / (double) count);
                long delayed = Math.Max(0, s - delay);
                result[i] = Math.Clamp(MonoSample(interleaved, channels, delayed, channel) * gain, -1f, 1f);
            }

            return result;
        }

        private static float ComputeRms(
            float[] interleaved, int channels, long startSample, long endSample, VisualizerOptions opt)
        {
            double sum = 0;
            long count = 0;
            float gain = Math.Max(0f, opt.Amplification) * Math.Clamp(opt.Sensitivity, 0f, 1f);
            for (long s = startSample; s < endSample; s += 2)
            {
                float v = MonoSample(interleaved, channels, s) * gain;
                sum += v * v;
                count++;
            }

            return count > 0 ? Math.Clamp((float) Math.Sqrt(sum / count), 0f, 1f) : 0f;
        }

        private static float[] ComputeSpectrum(
            VisualizerConfig config,
            float[] interleaved, int channels, int sampleRate,
            long startSample, long endSample, int bands,
            VisualizerState? state, string stateKey)
        {
            var opt = config.Options;
            int fft = ClampPow2(opt.FftSize, 256, 8192);
            long frameSamples = Math.Max(1, endSample - startSample);
            long center = startSample + frameSamples / 2;
            long winStart = Math.Max(0, center - fft / 2);
            long available = interleaved.LongLength / Math.Max(1, channels);
            winStart = Math.Min(winStart, Math.Max(0, available - fft));

            float[] mag = ComputeWindowSpectrum(config, interleaved, channels, winStart, winStart + fft, fft);
            var result = new float[bands];

            for (int bi = 0; bi < bands; bi++)
            {
                int b0 = (int) Math.Floor(Math.Pow(bi / (double) bands, 2.2) * (mag.Length - 1));
                int b1 = (int) Math.Floor(Math.Pow((bi + 1) / (double) bands, 2.2) * (mag.Length - 1));
                if (b1 <= b0)
                {
                    b1 = b0 + 1;
                }

                b0 = Math.Clamp(b0, 0, mag.Length - 1);
                b1 = Math.Clamp(b1, 1, mag.Length);

                double sum = 0;
                for (int k = b0; k < b1; k++)
                {
                    sum += mag[k];
                }

                double db = 20.0 * Math.Log10(sum / Math.Max(1, b1 - b0) + 1e-9);
                float v = (float) Math.Clamp(
                    (db - opt.SpectrumMinDb) / Math.Max(1e-3, opt.SpectrumMaxDb - opt.SpectrumMinDb), 0f, 1f);

                result[bi] = v;
            }

            float[]? smooth = null;
            if (state is not null)
            {
                switch (stateKey)
                {
                    case "circular": smooth = state.SmoothSpectrum; break;
                    case "grid": smooth = state.BeatHistory; break;
                    case "burst": smooth = state.SmoothBars; break;
                    default: smooth = state.SmoothCurve; break;
                }

                if (smooth is null || smooth.Length != bands)
                {
                    smooth = new float[bands];
                    if (stateKey == "circular") state.SmoothSpectrum = smooth;
                    else if (stateKey == "grid") state.BeatHistory = smooth;
                    else if (stateKey == "burst") state.SmoothBars = smooth;
                    else state.SmoothCurve = smooth;
                }

                float sm = Math.Clamp(opt.SpectrumSmoothing, 0.001f, 0.999f);
                for (int i = 0; i < bands; i++)
                {
                    smooth[i] = Lerp(smooth[i], result[i], sm);
                    result[i] = smooth[i];
                }
            }

            return result;
        }

        private static float[] ComputeWindowSpectrum(
            VisualizerConfig config, float[] interleaved, int channels,
            long startSample, long endSample, int fft)
        {
            float[] window = ArrayPool<float>.Shared.Rent(fft);
            try
            {
                for (int i = 0; i < fft; i++)
                {
                    long s = startSample + i;
                    float v = s < endSample
                        ? MonoSample(interleaved, channels, s)
                        : 0f;
                    float hann = 0.5f - 0.5f * (float) Math.Cos(2.0 * Math.PI * i / Math.Max(1, fft - 1));
                    window[i] = Math.Clamp(v * config.Options.Amplification * Math.Clamp(config.Options.Sensitivity, 0f, 1f), -1f, 1f) * hann;
                }

                return ComputeFftMagnitudes(window, fft);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(window);
            }
        }

        // ---------------------------------------------------------------------
        // Shape / color aware drawing helpers
        // ---------------------------------------------------------------------

        private static (byte b, byte g, byte r, byte a) Palette(float t, VisualizerOptions opt, float spatial)
        {
            t = Math.Clamp(t, 0f, 1f);
            if (opt.GradientEnabled || opt.Theme == VisualizerColorTheme.Rainbow)
            {
                float h = opt.Theme == VisualizerColorTheme.Rainbow
                    ? Math.Clamp(spatial, 0f, 1f)
                    : t;
                var rgb = HsvToRgb(h * 360f, 0.9f, 1f);
                return (rgb.b, rgb.g, rgb.r, 255);
            }

            return (
                (byte) Lerp(opt.WaveB, opt.AccentB, t),
                (byte) Lerp(opt.WaveG, opt.AccentG, t),
                (byte) Lerp(opt.WaveR, opt.AccentR, t),
                255);
        }

        private static (byte b, byte g, byte r) HsvToRgb(float h, float s, float v)
        {
            h = ((h % 360f) + 360f) % 360f / 60f;
            int i = (int) h;
            float f = h - i;
            float p = v * (1f - s);
            float q = v * (1f - s * f);
            float t = v * (1f - s * (1f - f));
            (float r, float g, float b) = i switch
            {
                0 => (v, t, p),
                1 => (q, v, p),
                2 => (p, v, t),
                3 => (p, q, v),
                4 => (t, p, v),
                _ => (v, p, q)
            };
            return ((byte) (b * 255), (byte) (g * 255), (byte) (r * 255));
        }

        private static void BlendPixel(byte[] dst, int width, int height, int x, int y, byte b, byte g, byte r, byte a)
        {
            if (x < 0 || x >= width || y < 0 || y >= height)
            {
                return;
            }

            int idx = (y * width + x) * 4;
            float alpha = a / 255f;
            if (alpha >= 0.999f)
            {
                dst[idx] = b;
                dst[idx + 1] = g;
                dst[idx + 2] = r;
                dst[idx + 3] = 255;
                return;
            }

            dst[idx] = (byte) (dst[idx] + (b - dst[idx]) * alpha);
            dst[idx + 1] = (byte) (dst[idx + 1] + (g - dst[idx + 1]) * alpha);
            dst[idx + 2] = (byte) (dst[idx + 2] + (r - dst[idx + 2]) * alpha);
            dst[idx + 3] = 255;
        }

        private static void BlendRect(
            byte[] dst, int width, int height, int x0, int y0, int x1, int y1,
            byte b, byte g, byte r, byte a)
        {
            if (x0 > x1) (x0, x1) = (x1, x0);
            if (y0 > y1) (y0, y1) = (y1, y0);
            x0 = Math.Clamp(x0, 0, width - 1);
            x1 = Math.Clamp(x1, 0, width - 1);
            y0 = Math.Clamp(y0, 0, height - 1);
            y1 = Math.Clamp(y1, 0, height - 1);

            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    BlendPixel(dst, width, height, x, y, b, g, r, a);
                }
            }
        }

        private static void DrawStyledBar(
            byte[] dst, int width, int height, int x0, int y0, int x1, int y1,
            VisualizerConfig config, float t)
        {
            var opt = config.Options;
            var c = Palette(t, opt, t);

            switch (config.Shape)
            {
                case VisualizerShape.Outline:
                    BlendRect(dst, width, height, x0, y0, x1, y0, c.b, c.g, c.r, c.a);
                    BlendRect(dst, width, height, x0, y1, x1, y1, c.b, c.g, c.r, c.a);
                    BlendRect(dst, width, height, x0, y0, x0, y1, c.b, c.g, c.r, c.a);
                    BlendRect(dst, width, height, x1, y0, x1, y1, c.b, c.g, c.r, c.a);
                    break;

                case VisualizerShape.Dots:
                    for (int y = y0; y <= y1; y += 4)
                    {
                        BlendPixel(dst, width, height, (x0 + x1) / 2, y, c.b, c.g, c.r, c.a);
                    }
                    break;

                case VisualizerShape.Blocks:
                    for (int y = y0; y <= y1; y += 5)
                    {
                        BlendRect(dst, width, height, x0, y, x1, Math.Min(y1, y + 2), c.b, c.g, c.r, c.a);
                    }
                    break;

                case VisualizerShape.Rounded:
                    BlendRect(dst, width, height, x0 + 1, y0, x1 - 1, y1, c.b, c.g, c.r, c.a);
                    BlendRect(dst, width, height, x0, y0 + 1, x1, y1 - 1, c.b, c.g, c.r, c.a);
                    break;

                case VisualizerShape.Gradient:
                    int span = Math.Max(1, y1 - y0);
                    for (int y = y0; y <= y1; y++)
                    {
                        var col = Palette((y - y0) / (float) span, opt, t);
                        BlendRect(dst, width, height, x0, y, x1, y, col.b, col.g, col.r, col.a);
                    }
                    break;

                case VisualizerShape.Neon:
                {
                    var halo = Palette(t * 0.5f, opt, t);
                    int glow = Math.Max(1, (int) opt.Glow);
                    for (int g = glow; g >= 1; g--)
                    {
                        byte a = (byte) Math.Clamp(255 / (g + 1), 20, 200);
                        BlendRect(dst, width, height, x0 - g, y0 - g, x1 + g, y1 + g, halo.b, halo.g, halo.r, a);
                    }
                    var core = Palette(1f, opt, t);
                    BlendRect(dst, width, height, x0, y0, x1, y1, core.b, core.g, core.r, 255);
                    break;
                }

                case VisualizerShape.Wireframe:
                    BlendRect(dst, width, height, x0, y0, x1, y0, c.b, c.g, c.r, c.a);
                    BlendRect(dst, width, height, x0, y1, x1, y1, c.b, c.g, c.r, c.a);
                    for (int y = y0 + 2; y < y1; y += 4)
                    {
                        BlendPixel(dst, width, height, x0, y, c.b, c.g, c.r, c.a);
                        BlendPixel(dst, width, height, x1, y, c.b, c.g, c.r, c.a);
                    }
                    break;

                default:
                    BlendRect(dst, width, height, x0, y0, x1, y1, c.b, c.g, c.r, c.a);
                    break;
            }
        }

        private static void DrawStyledDot(
            byte[] dst, int width, int height, int x, int y,
            int size, VisualizerConfig config, (byte b, byte g, byte r, byte a) color)
        {
            int radius = Math.Max(0, size / 2);
            if (config.Shape == VisualizerShape.Neon)
            {
                int glow = Math.Max(1, (int) config.Options.Glow);
                for (int g = glow; g >= 1; g--)
                {
                    byte a = (byte) Math.Clamp(180 / (g + 1), 15, 160);
                    BlendRect(dst, width, height, x - g - radius, y - g - radius, x + g + radius, y + g + radius,
                        color.b, color.g, color.r, a);
                }
            }

            BlendRect(dst, width, height, x - radius, y - radius, x + radius, y + radius,
                color.b, color.g, color.r, color.a);
        }

        private static void DrawStyledLine(
            byte[] dst, int width, int height, int x0, int y0, int x1, int y1,
            VisualizerConfig config, float t)
        {
            var opt = config.Options;
            var c = Palette(t, opt, t);
            int thickness = Math.Max(1, opt.LineThickness);

            int dx = Math.Abs(x1 - x0);
            int dy = Math.Abs(y1 - y0);
            int sx = x0 < x1 ? 1 : -1;
            int sy = y0 < y1 ? 1 : -1;
            int err = dx - dy;
            int x = x0, y = y0;
            int step = 0;

            while (true)
            {
                if (config.Shape != VisualizerShape.Dots || step % 3 == 0)
                {
                    if (config.Shape == VisualizerShape.Neon && opt.Glow > 0f)
                    {
                        int g = Math.Max(1, (int) opt.Glow);
                        var halo = Palette(t * 0.5f, opt, t);
                        BlendRect(dst, width, height, x - g, y - g, x + g, y + g, halo.b, halo.g, halo.r, 90);
                    }

                    DrawStyledDot(dst, width, height, x, y, thickness, config, c);
                }

                if (x == x1 && y == y1)
                {
                    break;
                }

                int e2 = err * 2;
                if (e2 > -dy)
                {
                    err -= dy;
                    x += sx;
                }
                if (e2 < dx)
                {
                    err += dx;
                    y += sy;
                }
                step++;
            }
        }
    }
}
