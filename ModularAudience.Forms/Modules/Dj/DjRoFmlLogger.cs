using ModularAudience.Shared;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace ModularAudience.Forms.Modules.Dj;

/// <summary>
/// Dedicated RoFML logger for the LLM DJ. Keeps max 4 rolling files and max 4 dense
/// aggregated artifacts. Everything lands in a stable AppData folder so it can be found
/// and evaluated immediately after a session.
/// </summary>
internal sealed class DjRoFmlLogger : IDisposable
{
    private const int MaxArtifacts = 4;
    private readonly RollingFileMemoryLogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModularAudience", "LlmDj", "RoFML");

    public static string LatestPath => Path.Combine(LogDirectory, "LATEST.txt");

    public DjRoFmlLogger()
    {
        Directory.CreateDirectory(LogDirectory);
        var options = new RollingFileMemoryLoggerOptions
        {
            MaxLogEntries = 65536,
            UseRingBuffer = true,
            LogDirectory = LogDirectory,
            CreateLogFile = true,
            MaxLogFiles = 4,
            MaxRepositoryLogFiles = MaxArtifacts,
            Silent = true,
            EchoToConsole = false,
            LogTimestampFormat = "yyyy-MM-dd HH:mm:ss.fff",
            FileTimestampFormat = "yyyy-MM-dd_HH-mm-ss",
            LogFileBaseName = "llm-dj",
            LogFileExtension = ".txt",
            SaveToRepository = true
        };
        this._logger = new RollingFileMemoryLogger(options, onShutdown: () => this.Snapshot("shutdown"),
            exitCancellationToken: this._cts.Token);
        this._logger.ConfigureSaveToRepository(true, LogDirectory, MaxArtifacts, () => this.Snapshot("shutdown"));
        this._logger.StartBackgroundWriter(this._cts.Token);
        this.Write("SESSION", $"DJ RoFML logger started. Directory={LogDirectory}");
    }

    public void Write(string tag, string message)
    {
        if (this._disposed) return;
        try
        {
            string clean = message.Replace('\r', ' ').Replace('\n', ' ');
            this._logger.Log($"[{tag}] {clean}");
        }
        catch { }
    }

    public string Snapshot(string reason)
    {
        if (this._disposed) return LatestPath;
        try
        {
            this.Write("SNAPSHOT", reason);
            string path = this._logger.SaveToRepository(LogDirectory, forceSave: true);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                File.Copy(path, LatestPath, true);
                this.Prune();
                return LatestPath;
            }
        }
        catch { }
        return LatestPath;
    }

    public string[] Artifacts()
    {
        try
        {
            return Directory.GetFiles(LogDirectory, "*.txt")
                .OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
        }
        catch { return []; }
    }

    public void OpenInExplorer()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", LogDirectory)
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void Prune()
    {
        try
        {
            Directory.GetFiles(LogDirectory, "llm-dj*.txt")
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(MaxArtifacts)
                .ToList().ForEach(f => { try { File.Delete(f); } catch { } });
            Directory.GetFiles(LogDirectory, "log_*.txt")
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(4)
                .ToList().ForEach(f => { try { File.Delete(f); } catch { } });
        }
        catch { }
    }

    public void Dispose()
    {
        if (this._disposed) return;
        this.Snapshot("dispose");
        this._disposed = true;
        try { this._cts.Cancel(); } catch { }
        try { this._cts.Dispose(); } catch { }
    }
}
