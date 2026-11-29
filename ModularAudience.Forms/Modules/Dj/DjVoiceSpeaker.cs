using ModularAudience.Audio;
using ModularAudience.Audio.Vocal;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace ModularAudience.Forms.Modules.Dj;

/// <summary>Small cached render used for model-facing audio previews.</summary>
internal sealed record DjVoicePreview(float[] Data, int SampleRate, int Channels);

/// <summary>
/// Playback for DJ speech. Renders VocalSynth into an isolated WaveOut so playlist decks,
/// syncers and fades are untouched. Calls are serialized; a later call replaces the current one.
/// </summary>
internal sealed class DjVoiceSpeaker : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _previewGate = new();
    private DjVoicePreview? _lastPreview;
    private WaveOut? _output;
    private CancellationTokenSource? _active;
    private bool _disposed;

    public DjVoicePreview? LastPreview
    {
        get { lock (this._previewGate) return this._lastPreview; }
    }

    /// <summary>Renders without playing so the model can hear a proposed line before/after playback.</summary>
    public async Task<DjVoicePreview> RenderPreviewAsync(VocalSynthSettings settings, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(this._disposed, this);
        AudioObj rendered = await Task.Run(
            () => VocalSynth.Render(settings, ct), ct).ConfigureAwait(false);
        var preview = new DjVoicePreview(
            (float[])(rendered.Data ?? []).Clone(),
            Math.Max(8000, rendered.SampleRate),
            Math.Clamp(rendered.Channels, 1, 2));
        lock (this._previewGate) this._lastPreview = preview;
        return preview;
    }

    public async Task SpeakAsync(VocalSynthSettings settings, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(this._disposed, this);
        await this._gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            this.StopCurrent();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            this._active = linked;
            settings.Text = settings.Text.Trim();
            AudioObj rendered = await Task.Run(
                () => VocalSynth.Render(settings, linked.Token), linked.Token).ConfigureAwait(false);
            lock (this._previewGate)
            {
                this._lastPreview = new DjVoicePreview(
                    (float[])(rendered.Data ?? []).Clone(),
                    Math.Max(8000, rendered.SampleRate),
                    Math.Clamp(rendered.Channels, 1, 2));
            }
            float[] data = rendered.Data ?? [];
            if (data.Length == 0 || linked.IsCancellationRequested) return;

            var provider = new SampleToWaveProvider(
                new SampleData(data, Math.Max(8000, rendered.SampleRate), Math.Clamp(rendered.Channels, 1, 2)));
            var output = new WaveOut { BufferMilliseconds = 60, NumberOfBuffers = 3 };
            this._output = output;
            output.Init(provider);
            output.Play();

            while (output.PlaybackState == PlaybackState.Playing && !linked.IsCancellationRequested)
            {
                await Task.Delay(50, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            this.StopCurrent();
            this._gate.Release();
        }
    }

    public void Stop()
    {
        this.StopCurrent();
    }

    private void StopCurrent()
    {
        try { this._active?.Cancel(); } catch (ObjectDisposedException) { }
        this._active = null;
        WaveOut? output = this._output;
        this._output = null;
        if (output == null) return;
        try
        {
            output.Stop();
            output.Dispose();
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        if (this._disposed) return;
        this._disposed = true;
        this.Stop();
        // Intentionally keep the semaphore alive: a render/playback task may still be in its
        // finally block and Release() would throw during app shutdown.
    }
}
