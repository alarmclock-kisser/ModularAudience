using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ModularAudience.Audio.Processing;

/// <summary>
/// Public, DJ-oriented queue operations. They reuse the engine's existing prepared-track
/// cache and protected-head rules, so an external agent can start, preload and reorder
/// tracks without duplicating playback logic.
/// </summary>
public sealed partial class PlaylistEngine
{
    /// <summary>
    /// Starts a specific queued/prepared track now. The track is moved into the next slot;
    /// if playback is active the current track is skipped first.
    /// </summary>
    public bool PlayTrackNow(string originalPath, double startSeconds = 0)
    {
        if (string.IsNullOrWhiteSpace(originalPath) || this._disposed) return false;

        bool isCurrent;
        bool wasPlaying;
        bool wasPaused;
        lock (this._lock)
        {
            isCurrent = QueuePathsEqual(originalPath, this.OriginalCurrentPath) ||
                        QueuePathsEqual(originalPath, this.CurrentPath);
            wasPlaying = this.IsPlaying;
            wasPaused = this.IsPaused;
        }

        if (!this.IsTrackSourceAvailable(originalPath)) return false;

        if (isCurrent)
        {
            if (wasPaused) this.Play();
            if (startSeconds > 0) this.ScheduleSeek(originalPath, startSeconds);
            return true;
        }

        lock (this._lock)
        {
            int head = this.GetProtectedHeadCountLocked();
            for (int i = this.FilePaths.Count - 1; i >= head; i--)
            {
                if (QueuePathsEqual(this.FilePaths[i], originalPath)) this.FilePaths.RemoveAt(i);
            }
        }

        // Stops active audio, inserts the requested track after the protected head and skips.
        this.StopCurrentAndInsert(originalPath);
        if (wasPaused || !wasPlaying) this.Play();
        if (startSeconds > 0) this.ScheduleSeek(originalPath, startSeconds);
        this.NotifyQueueChanged("DJ: play track now");
        return true;
    }

    /// <summary>Waits briefly until the requested track becomes active, then seeks it.</summary>
    private void ScheduleSeek(string originalPath, double seconds)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < 120; attempt++)
                {
                    if (this._disposed) return;
                    await Task.Delay(100).ConfigureAwait(false);

                    AudioObj? audio;
                    bool matched;
                    lock (this._lock)
                    {
                        matched = QueuePathsEqual(originalPath, this.OriginalCurrentPath);
                        audio = matched ? this._primaryAudioObj : null;
                    }
                    if (!matched) continue;

                    if (audio != null && audio.Data != null)
                    {
                        audio.Seek(seconds);
                    }
                    else
                    {
                        lock (this._lock)
                        {
                            if (this._reader != null) this._reader.CurrentTime = TimeSpan.FromSeconds(seconds);
                        }
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                LogDebug($"[PlaylistEngine.Dj] seek failed: {ex.Message}");
            }
        });
    }

    /// <summary>Prepares a track into the cache so it can start without preprocessing delay.</summary>
    public async Task<bool> PreloadTrackAsync(string originalPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(originalPath) || !this.IsTrackSourceAvailable(originalPath)) return false;
        PreparedPlaylistTrack? prepared = await this.PrepareTrackAsync(originalPath, cancellationToken).ConfigureAwait(false);
        return prepared != null;
    }

    /// <summary>Moves a track into the next-play slot without starting it.</summary>
    public bool SetNextTrack(string originalPath)
    {
        if (string.IsNullOrWhiteSpace(originalPath) || this._disposed) return false;
        lock (this._lock)
        {
            int head = this.GetProtectedHeadCountLocked();
            for (int i = this.FilePaths.Count - 1; i >= head; i--)
            {
                if (QueuePathsEqual(this.FilePaths[i], originalPath)) this.FilePaths.RemoveAt(i);
            }
            this.FilePaths.Insert(head, originalPath);
            this.InvalidateQueuedPreparedStartLocked();
        }
        TrackChanged?.Invoke();
        return true;
    }

    /// <summary>Replaces the upcoming queue order. The protected current track is left untouched.</summary>
    public int ReorderQueue(IEnumerable<string> orderedPaths)
    {
        if (orderedPaths == null || this._disposed) return 0;
        List<string> wanted = orderedPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        lock (this._lock)
        {
            int head = this.GetProtectedHeadCountLocked();
            if (head > 0) wanted.RemoveAll(p => QueuePathsEqual(p, this.FilePaths[0]));
            while (this.FilePaths.Count > head) this.FilePaths.RemoveAt(this.FilePaths.Count - 1);
            this.FilePaths.AddRange(wanted);
            this.InvalidateQueuedPreparedStartLocked();
        }
        TrackChanged?.Invoke();
        return wanted.Count;
    }
}
