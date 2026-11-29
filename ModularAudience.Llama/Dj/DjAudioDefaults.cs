using System;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// User-controlled defaults for audio windows sent to the DJ model. The model is always told
/// these values. When <see cref="LockUserSettings"/> is on, model-side quality requests are
/// reported back as overridden instead of being applied silently.
/// </summary>
public sealed record DjAudioDefaults
{
    /// <summary>Default target sample rate in Hz. 48k/44.1k/22.15k are offered in the UI.</summary>
    public int SampleRate { get; init; } = 22150;

    /// <summary>Default downmix to mono. Halves the payload and is usually enough for beat work.</summary>
    public bool Mono { get; init; } = true;

    /// <summary>When false, the source sample rate is kept (no downsampling) unless the model overrides it.</summary>
    public bool Downsample { get; init; } = true;

    /// <summary>Client-side parallel resampling/downmix stage. Exposed so the UI can show it.</summary>
    public bool ParallelDownmix { get; init; } = true;

    /// <summary>User override wins over per-call sample_rate/mono/channels from the model.</summary>
    public bool LockUserSettings { get; init; } = true;

    public int FixRate(int rate) => Math.Clamp(rate <= 0 ? SampleRate : rate, MinRate, MaxRate);

    public int EffectiveRate(int nativeRate) =>
        FixRate(Downsample ? SampleRate : (nativeRate > 0 ? nativeRate : SampleRate));

    public static int ClampStatic(double rate) =>
        rate <= 0 ? 16000 : (int)Math.Round(Math.Clamp(rate, MinRate, MaxRate));

    public const int MinRate = 8000;
    public const int MaxRate = 48000;

    /// <summary>Short, model-facing description of the current audio transport settings.</summary>
    public string Describe()
    {
        string quality = Downsample ? $"{SampleRate} Hz" : "native sample rate";
        string lockText = LockUserSettings
            ? "USER LOCK IS ON: your sample_rate/mono/channels requests are reported as overridden, not applied. " +
              "If you need different quality, ask the user to change the DJ chat audio settings - do not repeat the same listen call."
            : "You may override per listen call with sample_rate 8000-48000 and mono/channels; if a request is slow, ask for a lower rate and mono.";
        return $"AUDIO WINDOWS: user setting = {quality}, {(Mono ? "mono" : "stereo")}; " +
               $"resampling/downmix runs client-side in parallel. {lockText}";
    }
}
