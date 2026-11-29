using ModularAudience.Audio;
using ModularAudience.Audio.Processing;
using ModularAudience.Audio.Processors_V3;
using ModularAudience.Forms.Modules.Dialogs;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ModularAudience.Forms
{
    /// <summary>
    /// Bridge between the LLM DJ agent and WindowMain's playlist/syncer internals.
    /// Keeps all WinForms/engine coupling in one small partial so the agent itself stays testable.
    /// </summary>
    public partial class WindowMain
    {
        private sealed record DjStretchOverride(PlaylistStretchSettings Settings, float? InitialBpm);

        /// <summary>DJ-controlled import target BPM policy. Tag BPM wins; scanned BPM is the fallback.</summary>
        internal sealed record DjImportTargetPolicy(
            float TargetBpm,
            bool PreferTagBpm,
            bool ScanFallback,
            int Threads,
            bool Channeled,
            int ChunkSize,
            float Overlap,
            bool Offload,
            int ReleaseDelayMs,
            int ReleaseStepMs,
            int ReleaseOffsetMs)
        {
            public PlaylistStretchSettings ToStretchSettings() => new(
                TargetBpm, 0f, ChunkSize, Overlap, Threads,
                UseV2: false, AutoChunking: false, Offload, Channeled,
                Trim: false, Fixed: false);
        }

        private readonly Dictionary<string, DjStretchOverride> _djStretchOverrides = new(StringComparer.OrdinalIgnoreCase);
        private DjImportTargetPolicy? _djImportTarget;

        internal PlaylistEngine PlaylistEngineForDj => this._playlist;

        internal static string GetDjTrackKey(AudioObj audio) =>
            !string.IsNullOrWhiteSpace(audio.FilePath) ? audio.FilePath : $"ram://{audio.Id}";

        internal IReadOnlyList<AudioObj> GetDjLoadableTracks()
        {
            return CollectionViews
                .Where(v => v != null && !v.IsDisposed && !v.Disposing)
                .SelectMany(v => v.AudioC.Audios)
                .Concat(this._playlist.GetQueuedAudioReferences())
                .Concat(this.GetActivePlaylistAudios())
                .Where(a => a != null && !a.IsDisposed)
                .DistinctBy(a => a.Id)
                .ToArray();
        }

        internal void SetDjStretchOverride(string trackKey, PlaylistStretchSettings settings, float? initialBpm)
        {
            this._djStretchOverrides[trackKey] = new DjStretchOverride(settings, initialBpm);
        }

        internal void ClearDjStretchOverride(string trackKey) => this._djStretchOverrides.Remove(trackKey);

        internal void SetDjImportTarget(DjImportTargetPolicy policy)
        {
            this._djImportTarget = policy;
            this._importStretchSettings = policy.ToStretchSettings();
            // Deliberately do NOT set _playlistStretchSettings: the import target applies to
            // imported/manually stretched tracks only. On-the-fly varispeed (v) stays independent.
        }

        internal DjImportTargetPolicy? GetDjImportTarget() => this._djImportTarget;

        internal void SetDjStretchForTrack(string trackKey, PlaylistStretchSettings settings, float? initialBpm) =>
            this.SetDjStretchOverride(trackKey, settings, initialBpm);

        internal bool TryGetDjStretchOverride(string trackKey, out PlaylistStretchSettings? settings, out float? initialBpm)
        {
            if (this._djStretchOverrides.TryGetValue(trackKey, out DjStretchOverride? value))
            {
                settings = value.Settings;
                initialBpm = value.InitialBpm;
                return true;
            }
            settings = null;
            initialBpm = null;
            return false;
        }

        internal (bool Nudging, bool Pausing, int ControlledTracks) GetDjSyncState() =>
            (this._nudgingActive, this._pausingActive, this._nudgingActive || this._pausingActive
                ? this.CollectActiveSyncTracks(includePaused: true).Count
                : 0);

        internal void DjSetSyncer(string mode, bool enabled, IReadOnlyList<AudioObj> tracks, double maxNudgeFactor)
        {
            List<AudioObj> targets = tracks.Count > 0
                ? tracks.Where(a => a.PlayerPlaying || a.Paused).DistinctBy(a => a.Id).ToList()
                : this.CollectActiveSyncTracks(includePaused: true);

            if (string.Equals(mode, "pausing", StringComparison.OrdinalIgnoreCase))
            {
                this.StopPausingSyncer();
                if (!enabled) return;
                if (targets.Count < 2) return;
                this._pausingCts = new System.Threading.CancellationTokenSource();
                this._pausingSyncer = new PausingPlaybackSyncer(targets, this._pausingCts.Token, frequency: 0.1, grain: 10);
                this._pausingActive = true;
            }
            else
            {
                this.StopSyncer();
                if (!enabled) return;
                if (targets.Count < 2) return;
                this._syncerCts = new System.Threading.CancellationTokenSource();
                this._syncer = new NudgingPlaybackSyncer(targets, this._syncerCts.Token,
                    checkInterval: 0.1, maxNudgeFactor: Math.Clamp(maxNudgeFactor, 0.001, 0.2));
                this._nudgingActive = true;
            }
        }

        internal static void DjSetCrossfade(double seconds) =>
            CrossfadeDurationSeconds = Math.Clamp(seconds, 0, 30);

        internal static void DjSetCountdown(bool enabled) => PlaylistCountdownEnabled = enabled;

        internal static void DjLog(string message)
        {
            try { LogManager.Log($"[LLM-DJ] {message}"); }
            catch { Console.WriteLine($"[LLM-DJ] {message}"); }
        }

        private void playlistMenu_AddLlmDj_Click(object? sender, EventArgs e)
        {
            new LlmDjDialog().Show();
        }
    }
}
