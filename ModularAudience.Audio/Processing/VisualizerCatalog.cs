#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;

namespace ModularAudience.Audio.Processing
{
    /// <summary>
    /// All available visualizer algorithms. The first five values are kept stable
    /// for backwards compatibility with settings persisted by older versions.
    /// </summary>
    public enum VisualizerMode
    {
        Waveform = 0,
        Bars = 1,
        PeakMeter = 2,
        RadialWave = 3,
        SpectrumBars = 4,

        SpectrumCurve = 5,
        Spectrogram = 6,
        OscilloscopeXY = 7,
        CircularSpectrum = 8,
        ParticleField = 9,
        SpiralWave = 10,
        WaterfallBars = 11,
        MirrorWave = 12,
        EnvelopeHistory = 13,
        BeatGrid = 14,
        Tunnel = 15,
        VinylGroove = 16,
        Starburst = 17,
        MatrixRain = 18
    }

    /// <summary>
    /// Shape sub-type. Combinable with every mode and every color theme.
    /// </summary>
    public enum VisualizerShape
    {
        Solid,
        Outline,
        Dots,
        Blocks,
        Rounded,
        Gradient,
        Neon,
        Wireframe
    }

    /// <summary>
    /// Color sub-type. Combinable with every mode and every shape.
    /// </summary>
    public enum VisualizerColorTheme
    {
        Custom,
        ClassicGreen,
        Vaporwave,
        SunsetFire,
        IceBlue,
        Cyberpunk,
        NeonMagenta,
        Gold,
        Monochrome,
        Rainbow,
        Aurora,
        BloodRed,
        LimeAcid,
        Ocean,
        Candy,
        Terminal,
        Sunrise
    }

    public enum VisualizerBackgroundKind
    {
        Solid,
        Image,
        Video
    }

    public enum VisualizerBackgroundFit
    {
        Cover,
        Stretch,
        Contain,
        Tile
    }

    /// <summary>
    /// All visualizer parameters in one normalized record. Presets only provide
    /// defaults; the UI applies overrides via <c>with</c> on top of them.
    /// </summary>
    public sealed record VisualizerOptions
    {
        // General
        public float Amplification { get; init; } = 1.0f;
        public bool DrawCenterLine { get; init; } = true;
        public int CenterLineAlpha { get; init; } = 40;
        public int BackgroundAlpha { get; init; } = 255;

        // Colors (BGRA components)
        public byte WaveR { get; init; } = 0;
        public byte WaveG { get; init; } = 255;
        public byte WaveB { get; init; } = 0;
        public byte WaveA { get; init; } = 255;
        public byte AccentR { get; init; } = 0;
        public byte AccentG { get; init; } = 180;
        public byte AccentB { get; init; } = 255;
        public byte AccentA { get; init; } = 255;
        public byte BackgroundR { get; init; } = 0;
        public byte BackgroundG { get; init; } = 0;
        public byte BackgroundB { get; init; } = 0;

        // Thickness / smoothing
        public int LineThickness { get; init; } = 1;
        public float Attack { get; init; } = 0.65f;
        public float Release { get; init; } = 0.08f;
        public float Sensitivity { get; init; } = 1.0f;
        public float Glow { get; init; } = 0f;

        // Bars (RMS/peak)
        public int BarCount { get; init; } = 64;
        public float BarSpacingPx { get; init; } = 2f;
        public float BarMinHeightPx { get; init; } = 1f;
        public bool BarsUseRms { get; init; } = true;
        public bool BarsMirror { get; init; } = true;

        // Peak meter
        public bool PeakHold { get; init; } = true;
        public float PeakHoldSeconds { get; init; } = 0.35f;
        public int PeakLineThickness { get; init; } = 1;

        // Radial
        public float RadialInnerRadius { get; init; } = 0.20f;
        public float RadialOuterRadius { get; init; } = 0.46f;
        public int RadialSteps { get; init; } = 256;
        public float RadialRotation { get; init; } = 0.0f;

        // Spectrum (simple FFT)
        public int FftSize { get; init; } = 1024;
        public int SpectrumBarCount { get; init; } = 64;
        public float SpectrumSmoothing { get; init; } = 0.55f;
        public float SpectrumMinDb { get; init; } = -70f;
        public float SpectrumMaxDb { get; init; } = -10f;

        // Style sub-types
        public VisualizerShape Shape { get; init; } = VisualizerShape.Solid;
        public VisualizerColorTheme Theme { get; init; } = VisualizerColorTheme.ClassicGreen;
        public bool GradientEnabled { get; init; } = false;
        public int Steps { get; init; } = 64;
        public float Rotation { get; init; } = 0f;
        public float RotationSpeed { get; init; } = 0f;
        public float Intensity { get; init; } = 1f;

        // Background layer (image / mp4)
        public VisualizerBackgroundKind BackgroundKind { get; init; } = VisualizerBackgroundKind.Solid;
        public VisualizerBackgroundFit BackgroundFit { get; init; } = VisualizerBackgroundFit.Cover;
        public string? BackgroundPath { get; init; } = null;
        public float BackgroundDim { get; init; } = 0.35f;
        public float BackgroundOpacity { get; init; } = 1f;
        public double BackgroundStartSeconds { get; init; } = 0.0;
        public bool BackgroundLoop { get; init; } = true;

        // Legacy constructor compatibility (used by older call sites/tests).
        public VisualizerOptions(
            float Amplification = 1.0f,
            bool DrawCenterLine = true,
            int CenterLineAlpha = 40,
            int BackgroundAlpha = 255,
            byte WaveR = 0, byte WaveG = 255, byte WaveB = 0, byte WaveA = 255,
            byte AccentR = 0, byte AccentG = 180, byte AccentB = 255, byte AccentA = 255,
            int LineThickness = 1,
            float Attack = 0.65f,
            float Release = 0.08f,
            int BarCount = 64,
            float BarSpacingPx = 2f,
            float BarMinHeightPx = 1f,
            bool BarsUseRms = true,
            bool BarsMirror = true,
            bool PeakHold = true,
            float PeakHoldSeconds = 0.35f,
            int PeakLineThickness = 1,
            float RadialInnerRadius = 0.20f,
            float RadialOuterRadius = 0.46f,
            int RadialSteps = 256,
            float RadialRotation = 0.0f,
            int FftSize = 1024,
            int SpectrumBarCount = 64,
            float SpectrumSmoothing = 0.55f,
            float SpectrumMinDb = -70f,
            float SpectrumMaxDb = -10f)
        {
            this.Amplification = Amplification;
            this.DrawCenterLine = DrawCenterLine;
            this.CenterLineAlpha = CenterLineAlpha;
            this.BackgroundAlpha = BackgroundAlpha;
            this.WaveR = WaveR;
            this.WaveG = WaveG;
            this.WaveB = WaveB;
            this.WaveA = WaveA;
            this.AccentR = AccentR;
            this.AccentG = AccentG;
            this.AccentB = AccentB;
            this.AccentA = AccentA;
            this.LineThickness = LineThickness;
            this.Attack = Attack;
            this.Release = Release;
            this.BarCount = BarCount;
            this.BarSpacingPx = BarSpacingPx;
            this.BarMinHeightPx = BarMinHeightPx;
            this.BarsUseRms = BarsUseRms;
            this.BarsMirror = BarsMirror;
            this.PeakHold = PeakHold;
            this.PeakHoldSeconds = PeakHoldSeconds;
            this.PeakLineThickness = PeakLineThickness;
            this.RadialInnerRadius = RadialInnerRadius;
            this.RadialOuterRadius = RadialOuterRadius;
            this.RadialSteps = RadialSteps;
            this.RadialRotation = RadialRotation;
            this.FftSize = FftSize;
            this.SpectrumBarCount = SpectrumBarCount;
            this.SpectrumSmoothing = SpectrumSmoothing;
            this.SpectrumMinDb = SpectrumMinDb;
            this.SpectrumMaxDb = SpectrumMaxDb;
            this.Theme = VisualizerColorTheme.ClassicGreen;
        }
    }

    /// <summary>
    /// One ready-to-render configuration. This is the only object the renderer
    /// consumes: no separate mode/options/preset contradictions anymore.
    /// </summary>
    public sealed record VisualizerConfig
    {
        public VisualizerPreset Preset { get; init; } = VisualizerPreset.Default;
        public VisualizerMode Mode { get; init; } = VisualizerMode.Waveform;
        public VisualizerShape Shape { get; init; } = VisualizerShape.Solid;
        public VisualizerColorTheme Theme { get; init; } = VisualizerColorTheme.ClassicGreen;
        public VisualizerOptions Options { get; init; } = new();

        public static VisualizerConfig Create(
            VisualizerPreset? preset = null,
            VisualizerMode? mode = null,
            VisualizerShape? shape = null,
            VisualizerColorTheme? theme = null,
            VisualizerOptions? optionOverrides = null)
        {
            return VisualizerCatalog.CreateConfig(preset, mode, shape, theme, optionOverrides);
        }

        public VisualizerConfig With(
            VisualizerMode? mode = null,
            VisualizerShape? shape = null,
            VisualizerColorTheme? theme = null,
            Func<VisualizerOptions, VisualizerOptions>? options = null)
        {
            var opts = options is null ? this.Options : options(this.Options);
            return new VisualizerConfig
            {
                Preset = this.Preset,
                Mode = mode ?? this.Mode,
                Shape = shape ?? this.Shape,
                Theme = theme ?? this.Theme,
                Options = opts with { Shape = shape ?? this.Shape, Theme = theme ?? this.Theme }
            };
        }
    }

    public enum VisualizerPreset
    {
        Default = 0,
        Waveform_Default = 1,
        Bars_Punchy = 2,
        Spectrum_Smooth = 3,
        Radial_Vaporwave = 4,
        PeakMeter_Broadcast = 5,
        SpectrumCurve_Neon = 6,
        Spectrogram_Rainbow = 7,
        Oscilloscope_XY = 8,
        CircularSpectrum_Aurora = 9,
        ParticleField_Starburst = 10,
        SpiralWave_Hypnotic = 11,
        WaterfallBars_Perspective = 12,
        MirrorWave_Kaleidoscope = 13,
        EnvelopeHistory_Retro = 14,
        BeatGrid_Pulse = 15,
        Tunnel_Cyberpunk = 16,
        VinylGroove_Classic = 17,
        Starburst_Sunrise = 18,
        MatrixRain_Terminal = 19
    }

    public sealed record VisualizerPresetInfo(
        VisualizerPreset Preset,
        string DisplayName,
        VisualizerMode Mode,
        VisualizerShape Shape,
        VisualizerColorTheme Theme,
        VisualizerOptions Options)
    {
        public override string ToString() => this.DisplayName;
    }

    public sealed record VisualizerThemeInfo(
        VisualizerColorTheme Theme,
        string DisplayName,
        Color Primary,
        Color Secondary,
        Color Accent,
        Color Background)
    {
        public override string ToString() => this.DisplayName;
    }

    /// <summary>
    /// Central catalog. Presets, themes and shapes are orthogonal: any of them
    /// can be combined with any other one.
    /// </summary>
    public static class VisualizerCatalog
    {
        private static readonly IReadOnlyDictionary<VisualizerColorTheme, VisualizerThemeInfo> Themes =
            new Dictionary<VisualizerColorTheme, VisualizerThemeInfo>
            {
                [VisualizerColorTheme.Custom] = new(VisualizerColorTheme.Custom, "Custom", Color.Lime, Color.DeepSkyBlue, Color.White, Color.Black),
                [VisualizerColorTheme.ClassicGreen] = new(VisualizerColorTheme.ClassicGreen, "Classic Green", Color.Lime, Color.FromArgb(0, 160, 80), Color.White, Color.Black),
                [VisualizerColorTheme.Vaporwave] = new(VisualizerColorTheme.Vaporwave, "Vaporwave", Color.FromArgb(255, 80, 160), Color.FromArgb(120, 80, 255), Color.FromArgb(80, 240, 255), Color.FromArgb(18, 6, 38)),
                [VisualizerColorTheme.SunsetFire] = new(VisualizerColorTheme.SunsetFire, "Sunset Fire", Color.FromArgb(255, 210, 60), Color.FromArgb(255, 70, 40), Color.FromArgb(255, 140, 0), Color.FromArgb(24, 8, 8)),
                [VisualizerColorTheme.IceBlue] = new(VisualizerColorTheme.IceBlue, "Ice Blue", Color.FromArgb(120, 220, 255), Color.FromArgb(40, 100, 220), Color.White, Color.FromArgb(4, 12, 28)),
                [VisualizerColorTheme.Cyberpunk] = new(VisualizerColorTheme.Cyberpunk, "Cyberpunk", Color.FromArgb(0, 255, 200), Color.FromArgb(255, 0, 140), Color.FromArgb(255, 240, 60), Color.FromArgb(8, 4, 20)),
                [VisualizerColorTheme.NeonMagenta] = new(VisualizerColorTheme.NeonMagenta, "Neon Magenta", Color.FromArgb(255, 60, 200), Color.FromArgb(140, 40, 255), Color.FromArgb(255, 200, 240), Color.FromArgb(16, 4, 24)),
                [VisualizerColorTheme.Gold] = new(VisualizerColorTheme.Gold, "Gold", Color.FromArgb(255, 200, 60), Color.FromArgb(190, 120, 20), Color.FromArgb(255, 245, 200), Color.FromArgb(20, 14, 4)),
                [VisualizerColorTheme.Monochrome] = new(VisualizerColorTheme.Monochrome, "Monochrome", Color.White, Color.FromArgb(130, 130, 130), Color.White, Color.Black),
                [VisualizerColorTheme.Rainbow] = new(VisualizerColorTheme.Rainbow, "Rainbow", Color.Red, Color.Lime, Color.Aqua, Color.Black),
                [VisualizerColorTheme.Aurora] = new(VisualizerColorTheme.Aurora, "Aurora", Color.FromArgb(80, 255, 180), Color.FromArgb(80, 140, 255), Color.FromArgb(210, 255, 240), Color.FromArgb(4, 16, 20)),
                [VisualizerColorTheme.BloodRed] = new(VisualizerColorTheme.BloodRed, "Blood Red", Color.FromArgb(255, 50, 40), Color.FromArgb(140, 0, 20), Color.FromArgb(255, 190, 160), Color.FromArgb(20, 2, 4)),
                [VisualizerColorTheme.LimeAcid] = new(VisualizerColorTheme.LimeAcid, "Lime Acid", Color.FromArgb(200, 255, 0), Color.FromArgb(60, 200, 0), Color.White, Color.FromArgb(8, 16, 0)),
                [VisualizerColorTheme.Ocean] = new(VisualizerColorTheme.Ocean, "Ocean", Color.FromArgb(60, 220, 220), Color.FromArgb(20, 80, 180), Color.FromArgb(200, 255, 255), Color.FromArgb(2, 12, 30)),
                [VisualizerColorTheme.Candy] = new(VisualizerColorTheme.Candy, "Candy", Color.FromArgb(255, 150, 200), Color.FromArgb(150, 200, 255), Color.White, Color.FromArgb(28, 12, 32)),
                [VisualizerColorTheme.Terminal] = new(VisualizerColorTheme.Terminal, "Terminal", Color.FromArgb(120, 255, 120), Color.FromArgb(40, 140, 60), Color.FromArgb(200, 255, 200), Color.Black),
                [VisualizerColorTheme.Sunrise] = new(VisualizerColorTheme.Sunrise, "Sunrise", Color.FromArgb(255, 170, 80), Color.FromArgb(255, 80, 140), Color.FromArgb(255, 240, 180), Color.FromArgb(24, 10, 24))
            };

        private static readonly IReadOnlyDictionary<VisualizerPreset, VisualizerPresetInfo> Presets =
            BuildPresets();

        private static Dictionary<VisualizerPreset, VisualizerPresetInfo> BuildPresets()
        {
            var map = new Dictionary<VisualizerPreset, VisualizerPresetInfo>();

            void Add(VisualizerPreset preset, string name, VisualizerMode mode, VisualizerShape shape,
                VisualizerColorTheme theme, Func<VisualizerOptions, VisualizerOptions>? tweak = null)
            {
                var opts = ApplyTheme(new VisualizerOptions(), theme);
                opts = opts with
                {
                    Shape = shape,
                    Theme = theme,
                    GradientEnabled = shape == VisualizerShape.Gradient || theme == VisualizerColorTheme.Rainbow,
                    Glow = shape == VisualizerShape.Neon ? 1.6f : (shape == VisualizerShape.Outline ? 0.4f : 0f)
                };
                if (tweak is not null)
                {
                    opts = tweak(opts);
                }

                map[preset] = new VisualizerPresetInfo(preset, name, mode, shape, theme, opts);
            }

            Add(VisualizerPreset.Default, "Default (Waveform)", VisualizerMode.Waveform, VisualizerShape.Solid, VisualizerColorTheme.ClassicGreen);
            Add(VisualizerPreset.Waveform_Default, "Waveform - Classic", VisualizerMode.Waveform, VisualizerShape.Solid, VisualizerColorTheme.ClassicGreen);
            Add(VisualizerPreset.Bars_Punchy, "Bars - Punchy", VisualizerMode.Bars, VisualizerShape.Blocks, VisualizerColorTheme.SunsetFire,
                o => o with { BarsUseRms = false, Attack = 0.9f, Release = 0.12f, Intensity = 1.2f });
            Add(VisualizerPreset.Spectrum_Smooth, "Spectrum - Smooth", VisualizerMode.SpectrumBars, VisualizerShape.Gradient, VisualizerColorTheme.IceBlue,
                o => o with { SpectrumBarCount = 96, SpectrumSmoothing = 0.75f });
            Add(VisualizerPreset.Radial_Vaporwave, "Radial - Vaporwave", VisualizerMode.RadialWave, VisualizerShape.Neon, VisualizerColorTheme.Vaporwave,
                o => o with { RadialSteps = 512, RadialInnerRadius = 0.25f, RadialOuterRadius = 0.48f });
            Add(VisualizerPreset.PeakMeter_Broadcast, "Peak Meter - Broadcast", VisualizerMode.PeakMeter, VisualizerShape.Solid, VisualizerColorTheme.ClassicGreen,
                o => o with { PeakHold = true, PeakHoldSeconds = 0.5f, PeakLineThickness = 2 });

            Add(VisualizerPreset.SpectrumCurve_Neon, "Spectrum Curve - Neon", VisualizerMode.SpectrumCurve, VisualizerShape.Neon, VisualizerColorTheme.NeonMagenta,
                o => o with { FftSize = 2048, SpectrumSmoothing = 0.7f, LineThickness = 3 });
            Add(VisualizerPreset.Spectrogram_Rainbow, "Spectrogram - Rainbow", VisualizerMode.Spectrogram, VisualizerShape.Gradient, VisualizerColorTheme.Rainbow,
                o => o with { FftSize = 512, SpectrumBarCount = 64, GradientEnabled = true });
            Add(VisualizerPreset.Oscilloscope_XY, "Oscilloscope - XY", VisualizerMode.OscilloscopeXY, VisualizerShape.Wireframe, VisualizerColorTheme.IceBlue,
                o => o with { LineThickness = 2, DrawCenterLine = false });
            Add(VisualizerPreset.CircularSpectrum_Aurora, "Circular Spectrum - Aurora", VisualizerMode.CircularSpectrum, VisualizerShape.Gradient, VisualizerColorTheme.Aurora,
                o => o with { SpectrumBarCount = 96, RadialInnerRadius = 0.18f, RadialOuterRadius = 0.44f });
            Add(VisualizerPreset.ParticleField_Starburst, "Particle Field - Starburst", VisualizerMode.ParticleField, VisualizerShape.Dots, VisualizerColorTheme.Gold,
                o => o with { Steps = 180, Intensity = 1.3f, DrawCenterLine = false });
            Add(VisualizerPreset.SpiralWave_Hypnotic, "Spiral Wave - Hypnotic", VisualizerMode.SpiralWave, VisualizerShape.Neon, VisualizerColorTheme.Vaporwave,
                o => o with { Steps = 320, RotationSpeed = 0.25f, DrawCenterLine = false });
            Add(VisualizerPreset.WaterfallBars_Perspective, "Waterfall Bars - Perspective", VisualizerMode.WaterfallBars, VisualizerShape.Blocks, VisualizerColorTheme.Ocean,
                o => o with { BarCount = 48, SpectrumBarCount = 48, DrawCenterLine = false });
            Add(VisualizerPreset.MirrorWave_Kaleidoscope, "Mirror Wave - Kaleidoscope", VisualizerMode.MirrorWave, VisualizerShape.Rounded, VisualizerColorTheme.Candy,
                o => o with { LineThickness = 3, DrawCenterLine = false });
            Add(VisualizerPreset.EnvelopeHistory_Retro, "Envelope History - Retro", VisualizerMode.EnvelopeHistory, VisualizerShape.Outline, VisualizerColorTheme.Terminal,
                o => o with { Steps = 96, Glow = 0.5f });
            Add(VisualizerPreset.BeatGrid_Pulse, "Beat Grid - Pulse", VisualizerMode.BeatGrid, VisualizerShape.Dots, VisualizerColorTheme.Cyberpunk,
                o => o with { Steps = 16, Intensity = 1.4f, DrawCenterLine = false });
            Add(VisualizerPreset.Tunnel_Cyberpunk, "Tunnel - Cyberpunk", VisualizerMode.Tunnel, VisualizerShape.Wireframe, VisualizerColorTheme.Cyberpunk,
                o => o with { Steps = 48, RotationSpeed = 0.4f, DrawCenterLine = false });
            Add(VisualizerPreset.VinylGroove_Classic, "Vinyl Groove - Classic", VisualizerMode.VinylGroove, VisualizerShape.Outline, VisualizerColorTheme.Monochrome,
                o => o with { RadialSteps = 512, RadialInnerRadius = 0.14f, RadialOuterRadius = 0.47f, DrawCenterLine = false });
            Add(VisualizerPreset.Starburst_Sunrise, "Starburst - Sunrise", VisualizerMode.Starburst, VisualizerShape.Gradient, VisualizerColorTheme.Sunrise,
                o => o with { Steps = 72, Intensity = 1.25f, DrawCenterLine = false });
            Add(VisualizerPreset.MatrixRain_Terminal, "Matrix Rain - Terminal", VisualizerMode.MatrixRain, VisualizerShape.Dots, VisualizerColorTheme.Terminal,
                o => o with { BarCount = 48, DrawCenterLine = false });

            return map;
        }

        public static VisualizerOptions ApplyTheme(VisualizerOptions options, VisualizerColorTheme theme)
        {
            var info = GetThemeInfo(theme);
            return options with
            {
                Theme = theme,
                WaveR = info.Primary.R, WaveG = info.Primary.G, WaveB = info.Primary.B, WaveA = 255,
                AccentR = info.Secondary.R, AccentG = info.Secondary.G, AccentB = info.Secondary.B, AccentA = 255,
                BackgroundR = info.Background.R, BackgroundG = info.Background.G, BackgroundB = info.Background.B,
                GradientEnabled = options.GradientEnabled || theme == VisualizerColorTheme.Rainbow,
                Shape = options.Shape == VisualizerShape.Solid && theme == VisualizerColorTheme.Rainbow
                    ? VisualizerShape.Gradient
                    : options.Shape
            };
        }

        public static VisualizerThemeInfo GetThemeInfo(VisualizerColorTheme theme)
            => Themes.TryGetValue(theme, out var info) ? info : Themes[VisualizerColorTheme.Custom];

        public static VisualizerPresetInfo GetPresetInfo(VisualizerPreset preset)
            => Presets.TryGetValue(preset, out var info) ? info : Presets[VisualizerPreset.Default];

        public static BindingList<VisualizerPreset> GetVisualizerPresets()
            => new(Enum.GetValues(typeof(VisualizerPreset)).Cast<VisualizerPreset>().ToList());

        public static BindingList<VisualizerMode> GetVisualizerModes()
            => new(Enum.GetValues(typeof(VisualizerMode)).Cast<VisualizerMode>().ToList());

        public static BindingList<VisualizerShape> GetVisualizerShapes()
            => new(Enum.GetValues(typeof(VisualizerShape)).Cast<VisualizerShape>().ToList());

        public static BindingList<VisualizerColorTheme> GetVisualizerColorThemes()
            => new(Enum.GetValues(typeof(VisualizerColorTheme)).Cast<VisualizerColorTheme>().ToList());

        public static IReadOnlyList<VisualizerPresetInfo> GetPresetInfos()
            => Presets.Values.OrderBy(p => (int) p.Preset).ToArray();

        public static IReadOnlyList<VisualizerThemeInfo> GetThemeInfos()
            => Themes.Values.OrderBy(t => (int) t.Theme).ToArray();

        public static VisualizerOptions GetOptionsForPreset(VisualizerPreset preset)
            => GetPresetInfo(preset).Options;

        public static VisualizerMode GetModeForPreset(VisualizerPreset preset)
            => GetPresetInfo(preset).Mode;

        public static VisualizerShape GetShapeForPreset(VisualizerPreset preset)
            => GetPresetInfo(preset).Shape;

        public static VisualizerColorTheme GetThemeForPreset(VisualizerPreset preset)
            => GetPresetInfo(preset).Theme;

        /// <summary>
        /// Normalizes preset + overrides into one config. Priority:
        /// explicit option overrides &gt; explicit mode/shape/theme &gt; preset defaults.
        /// </summary>
        public static VisualizerConfig CreateConfig(
            VisualizerPreset? preset = null,
            VisualizerMode? mode = null,
            VisualizerShape? shape = null,
            VisualizerColorTheme? theme = null,
            VisualizerOptions? optionOverrides = null)
        {
            var p = preset ?? VisualizerPreset.Default;
            var info = GetPresetInfo(p);

            // A different mode/shape/theme than the preset's defaults must not
            // silently keep stale preset flags: colors follow the selected theme,
            // shape flags follow the selected shape.
            var opts = info.Options;
            var effectiveShape = shape ?? info.Shape;
            var effectiveTheme = theme ?? info.Theme;

            opts = opts with
            {
                Shape = effectiveShape,
                Theme = effectiveTheme,
                GradientEnabled = effectiveShape == VisualizerShape.Gradient
                    || (effectiveTheme == VisualizerColorTheme.Rainbow && opts.GradientEnabled),
                Glow = effectiveShape == VisualizerShape.Neon
                    ? Math.Max(1.4f, opts.Glow)
                    : effectiveShape == VisualizerShape.Outline
                        ? Math.Min(0.5f, opts.Glow)
                        : (effectiveShape == VisualizerShape.Solid ? 0f : opts.Glow)
            };

            if (theme is not null && theme != info.Theme)
            {
                opts = ApplyTheme(opts, effectiveTheme);
            }

            if (optionOverrides is not null)
            {
                opts = optionOverrides with
                {
                    Shape = opts.Shape,
                    Theme = opts.Theme,
                    GradientEnabled = opts.GradientEnabled,
                    Glow = opts.Glow
                };
            }

            return new VisualizerConfig
            {
                Preset = p,
                Mode = mode ?? info.Mode,
                Shape = effectiveShape,
                Theme = effectiveTheme,
                Options = opts
            };
        }

        /// <summary>
        /// Maps the legacy UI controls (graph color, back color, thickness,
        /// threshold) into the normalized options instead of ignoring them.
        /// </summary>
        public static VisualizerOptions ApplyLegacyUiOverrides(
            VisualizerOptions opts,
            Color? graphColor = null,
            Color? backColor = null,
            int? thickness = null,
            float? threshold = null)
        {
            if (graphColor.HasValue)
            {
                var c = graphColor.Value;
                opts = opts with
                {
                    Theme = VisualizerColorTheme.Custom,
                    WaveR = c.R, WaveG = c.G, WaveB = c.B, WaveA = c.A,
                    AccentR = c.R, AccentG = c.G, AccentB = c.B, AccentA = c.A
                };
            }

            if (backColor.HasValue)
            {
                var c = backColor.Value;
                opts = opts with
                {
                    BackgroundR = c.R, BackgroundG = c.G, BackgroundB = c.B,
                    BackgroundAlpha = c.A
                };
            }

            if (thickness.HasValue)
            {
                int t = Math.Clamp(thickness.Value, 1, 64);
                opts = opts with { LineThickness = t, PeakLineThickness = t };
            }

            if (threshold.HasValue)
            {
                // Old renderer: sensitivity = 1 - threshold.
                opts = opts with { Sensitivity = Math.Clamp(1f - threshold.Value, 0f, 1f) };
            }

            return opts;
        }
    }
}
