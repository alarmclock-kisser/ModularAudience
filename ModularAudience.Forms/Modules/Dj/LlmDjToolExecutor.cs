using ModularAudience.Audio;
using ModularAudience.Audio.Effects;
using ModularAudience.Audio.Processing;
using ModularAudience.Audio.Processors_V1;
using ModularAudience.Audio.Processors_V2;
using ModularAudience.Audio.Processors_V3;
using ModularAudience.Audio.Vocal;
using ModularAudience.Llama.Dj;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ModularAudience.Forms.Modules.Dj;

/// <summary>
/// Executes LLM DJ tool calls against the live playlist, playback engine, syncers and DSP.
/// All engine access goes through WindowMain's internal bridge; no WinForms control is touched.
/// </summary>
public sealed class LlmDjToolExecutor : IDisposable
{
    private readonly WindowMain _main;
    private readonly DjChatClient _llm;
    private readonly Action<string, string> _log;
    private readonly Action<string, IReadOnlyList<string>> _showCallbar;
    private readonly Dictionary<string, AudioObj> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _timedJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly DjVoiceSpeaker _voice = new();
    private readonly AsyncLocal<DjTimingStations?> _currentStations = new();

    private DjTimingStations? Stations => this._currentStations.Value;
    private readonly object _previewGate = new();
    private DjAudioPreview? _lastPreview;
    private bool _disposed;

    /// <summary>One cached short WAV so the model can ask for audio feedback without re-extracting.</summary>
    private sealed record DjAudioPreview(
        byte[] Wav, string Kind, string Source, int Rate, int Channels, double Seconds, DateTime FinishedUtc);

    /// <summary>Emits JSON execution reports (ms timings) for scheduled q operations.</summary>
    public event Action<string>? ExecutionReport;

    /// <summary>UI-controlled defaults; per-call model arguments take precedence.</summary>
    public DjAudioDefaults AudioDefaults { get; set; } = new();

    /// <summary>In-process MCP-style tool registry shared with the DJ settings dialog.</summary>
    public DjMcpRegistry Mcp { get; set; } = DjMcpRegistry.Instance;

    public LlmDjToolExecutor(
        WindowMain main,
        DjChatClient llm,
        Action<string, string> log,
        Action<string, IReadOnlyList<string>> showCallbar)
    {
        this._main = main;
        this._llm = llm;
        this._log = log;
        this._showCallbar = showCallbar;
    }

    public async Task<string> ExecuteAsync(DjToolCall call, CancellationToken cancellationToken = default)
    {
        if (this._disposed) return Fail("DJ is stopped.");
        var clock = Stopwatch.StartNew();
        string toolName = DjToolCatalog.Resolve(call.Name).ToLowerInvariant();
        var stations = new DjTimingStations();
        stations.Mark("dispatch", toolName);
        this._currentStations.Value = stations;
        try
        {
            string result = toolName switch
            {
                "q" => await this.BulkAsync(call, cancellationToken).ConfigureAwait(false),
                "mcp" => await this.McpAsync(call, cancellationToken).ConfigureAwait(false),
                "agent_feedback" => this.AgentFeedback(call),
                "help" => this.DescribeTool(new DjToolCall
                {
                    Id = call.Id,
                    Name = "describe_tool",
                    ArgumentsJson = new JsonObject
                    {
                        ["tool_name"] = call.Arguments.TryGetPropertyValue("what", out var what) && what != null
                            ? what.ToJsonString().Trim('"')
                            : "q"
                    }.ToJsonString()
                }),
                "describe_tool" => this.DescribeTool(call),
                "comment" => this.Comment(call),
                "speak" => await this.SpeakAsync(call, cancellationToken).ConfigureAwait(false),
                "preview_voice" => await this.PreviewVoiceAsync(call, cancellationToken).ConfigureAwait(false),
                "preview_last" => await this.PreviewLastAsync(call, cancellationToken).ConfigureAwait(false),
                "preview_mix" => await this.PreviewMixAsync(call, cancellationToken).ConfigureAwait(false),
                "show_callbar" => this.Callbar(call),
                "get_playback_state" => this.GetPlaybackState(),
                "list_playlist_tracks" => this.ListTracks(call),
                "get_track_info" => this.GetTrackInfo(call, cancellationToken),
                "get_active_decks" => this.GetActiveDecks(),
                "get_sync_status" => this.GetSyncStatus(),
                "get_track_analysis" => this.GetTrackInfo(call, cancellationToken),
                "listen_to_track" => await this.ListenToTrackAsync(call, cancellationToken).ConfigureAwait(false),
                "listen_to_mix" => await this.ListenToMixAsync(call, cancellationToken).ConfigureAwait(false),
                "analyze_track_elements" => await this.AnalyzeElementsAsync(call, cancellationToken).ConfigureAwait(false),
                "assess_harmonic_compatibility" => await this.AssessHarmonyAsync(call, cancellationToken).ConfigureAwait(false),
                "evaluate_ensemble_sync" => await this.EvaluateSyncAsync(call, cancellationToken).ConfigureAwait(false),
                "suggest_mix_in_point" => await this.SuggestMixInAsync(call, cancellationToken).ConfigureAwait(false),
                "generate_break_pattern" => await this.GenerateBreakPatternAsync(call, cancellationToken).ConfigureAwait(false),
                "play_track" => this.PlayTrack(call),
                "pause_track" => await this.PauseTrackAsync(call, pause: true).ConfigureAwait(false),
                "resume_track" => await this.PauseTrackAsync(call, pause: false).ConfigureAwait(false),
                "stop_track" => await this.StopTrackAsync(call).ConfigureAwait(false),
                "toggle_track_pause" => this.TogglePause(call),
                "seek_track" => this.SeekTrack(call, cancellationToken),
                "set_track_volume" => this.SetVolume(call),
                "set_loop" => this.SetLoop(call),
                "nudge_track" => this.NudgeTrack(call),
                "varispeed_track" => this.VarispeedTrack(call),
                "sync_tracks" => await this.SyncTracksAsync(call, cancellationToken).ConfigureAwait(false),
                "set_syncer" => this.SetSyncer(call),
                "set_crossfade" => this.SetCrossfade(call),
                "set_countdown" => this.SetCountdown(call),
                "reorder_queue" => this.ReorderQueue(call),
                "set_next_track" => this.SetNextTrack(call),
                "enqueue_track" => this.EnqueueTrack(call),
                "schedule_play" => this.SchedulePlay(call),
                "preload_track" => await this.PreloadTrackAsync(call, cancellationToken).ConfigureAwait(false),
                "stretch_track" => await this.StretchTrackAsync(call, cancellationToken).ConfigureAwait(false),
                "set_import_target_bpm" => await this.SetImportTargetBpmAsync(call, cancellationToken).ConfigureAwait(false),
                "load_and_release" => await this.LoadAndReleaseAsync(call, cancellationToken).ConfigureAwait(false),
                "pitch_shift_track" => await this.PitchShiftAsync(call, cancellationToken).ConfigureAwait(false),
                "apply_effect" => await this.ApplyEffectAsync(call, cancellationToken).ConfigureAwait(false),
                "apply_effect_parameters" => this.EffectParameters(call),
                "scan_bpm" => await this.ScanBpmAsync(call, cancellationToken).ConfigureAwait(false),
                "scan_key" => await this.ScanKeyAsync(call, cancellationToken).ConfigureAwait(false),
                "normalize_track" => await this.NormalizeAsync(call, cancellationToken).ConfigureAwait(false),
                "fade_track" => await this.FadeAsync(call, cancellationToken).ConfigureAwait(false),
                _ => Fail($"Unknown tool '{call.Name}'. Call describe_tool to see available tools.")
            };
            stations.Mark("execute", toolName);
            string final = WithTiming(result, toolName, clock, scheduled: toolName == "q");
            stations.Mark("wrap");
            final = DjTimingStations.Attach(final, stations);
            if (toolName == "stretch_track") this.EmitDirectReport(toolName, final, clock.Elapsed.TotalMilliseconds);
            return final;
        }
        catch (OperationCanceledException)
        {
            stations.Mark("cancelled", toolName);
            return DjTimingStations.Attach(
                WithTiming(Fail("Tool call cancelled."), toolName, clock, scheduled: false), stations);
        }
        catch (Exception ex)
        {
            string message = $"Tool {call.Name} failed: {ex.Message}";
            this._log("warning", message);
            stations.Mark("failed", toolName);
            return DjTimingStations.Attach(
                WithTiming(Fail(message), toolName, clock, scheduled: false), stations);
        }
    }

    private static string WithTiming(string json, string toolName, Stopwatch clock, bool scheduled)
    {
        clock.Stop();
        try
        {
            JsonObject result = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
            result["tool"] = toolName;
            result["timing_ms"] = Math.Round(clock.Elapsed.TotalMilliseconds, 2);
            result["finished_utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (scheduled) result["scheduled"] = true;
            return result.ToJsonString();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>Persists a model-generated question/report/suggestion for Copilot review.</summary>
    private string AgentFeedback(DjToolCall call)
    {
        string kind = call.GetString("kind", "report").Trim().ToLowerInvariant();
        if (kind is not ("ask" or "report" or "suggest")) kind = "report";
        string message = call.GetString("message").Trim();
        if (message.Length == 0) return Fail("agent_feedback needs 'message'.");

        double? timing = null;
        if (call.Has("timing_ms")) timing = call.GetDouble("timing_ms", 0);
        var entry = new DjFeedbackEntry(
            DateTimeOffset.UtcNow,
            kind,
            message,
            string.IsNullOrWhiteSpace(call.GetString("tool")) ? null : call.GetString("tool").Trim(),
            string.IsNullOrWhiteSpace(call.GetString("context")) ? null : call.GetString("context").Trim(),
            string.IsNullOrWhiteSpace(call.GetString("suggestion")) ? null : call.GetString("suggestion").Trim(),
            timing);
        DjAgentFeedbackLog.Append(entry);
        DjAgentFeedbackLog.WriteMarkdown();
        this._log("info", $"agent feedback [{kind}]: {message[..Math.Min(180, message.Length)]}");
        WindowMain.DjLog($"FEEDBACK {kind.ToUpperInvariant()}: {message}");
        return Ok($"Logged {kind} feedback for Copilot export.", new JsonObject
        {
            ["kind"] = kind,
            ["message"] = message,
            ["jsonl"] = DjAgentFeedbackLog.JsonlPath,
            ["markdown"] = DjAgentFeedbackLog.MarkdownPath
        });
    }

    /// <summary>Dynamic MCP-style dispatch: list/schemas on demand, then execute one enabled tool.</summary>
    private async Task<string> McpAsync(DjToolCall call, CancellationToken ct)
    {
        string op = call.GetString("op", "list").Trim().ToLowerInvariant();
        switch (op)
        {
            case "list":
            {
                JsonObject list = this.Mcp.List(call.GetString("filter", ""), call.GetInt("limit", 60));
                return Ok($"MCP registry: {list["count"]} enabled tool(s).", list);
            }
            case "schema":
            {
                JsonObject? schema = this.Mcp.Schema(call.GetString("name"));
                return schema == null
                    ? Fail("Tool is unknown or disabled. Call mcp(op='list') first.")
                    : Ok("Schema returned.", new JsonObject { ["schema"] = schema });
            }
            case "call":
            {
                string requested = call.GetString("name");
                string canonical = DjToolCatalog.Resolve(requested);
                if (string.IsNullOrEmpty(canonical) || canonical.Equals("mcp", StringComparison.OrdinalIgnoreCase))
                    return Fail("mcp(op='call') cannot call itself.");
                if (!this.Mcp.IsEnabled(canonical))
                    return Fail($"Tool '{requested}' is disabled or unknown. Call mcp(op='list') first.");

                JsonObject args = new();
                bool parsedArgs = false;
                if (call.Arguments["arguments"] is JsonObject provided)
                {
                    args = (JsonObject)provided.DeepClone();
                    parsedArgs = true;
                }
                else
                {
                    string raw = call.GetString("arguments");
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        try
                        {
                            if (JsonNode.Parse(raw) is JsonObject parsedObject)
                            {
                                args = parsedObject;
                                parsedArgs = true;
                            }
                        }
                        catch (JsonException) { }
                    }
                }
                if (!parsedArgs)
                {
                    foreach (KeyValuePair<string, JsonNode?> kv in call.Arguments)
                        if (kv.Key is not ("op" or "name" or "filter" or "arguments")) args[kv.Key] = kv.Value?.DeepClone();
                }
                var inner = new DjToolCall
                {
                    Id = call.Id,
                    Name = canonical,
                    ArgumentsJson = args.ToJsonString()
                };
                this._log("info", $"mcp → {canonical} {args.ToJsonString()}");
                return await this.ExecuteAsync(inner, ct).ConfigureAwait(false);
            }
            default:
                return Fail("mcp op must be list, schema or call.");
        }
    }

    /// <summary>Hands exact tool timings back to the DJ agent the same way q reports work.</summary>
    private void EmitDirectReport(string tool, string result, double timingMs)
    {
        try
        {
            var parsed = JsonNode.Parse(result) as JsonObject;
            var report = new JsonObject
            {
                ["kind"] = "execution_report",
                ["source"] = tool,
                ["op"] = tool,
                ["planned_in_ms"] = 0,
                ["started_in_ms"] = 0,
                ["timing_ms"] = Math.Round(timingMs, 2),
                ["ok"] = parsed?["ok"]?.GetValue<bool>() ?? false,
                ["result"] = ClipForReport(result),
                ["timings"] = parsed?["timings"]?.DeepClone() ?? new JsonObject()
            };
            this.ExecutionReport?.Invoke(report.ToJsonString());
        }
        catch { }
    }

    private static string ClipForReport(string value) => value.Length > 1400 ? value[..1400] + "…" : value;

    // ── Helpers ───────────────────────────────────────────────────────────────
    private static string Ok(string message, JsonObject? data = null)
    {
        var result = new JsonObject { ["ok"] = true, ["message"] = message };
        if (data != null) result["data"] = data;
        return result.ToJsonString();
    }

    private static string Fail(string message, JsonObject? data = null)
    {
        var result = new JsonObject { ["ok"] = false, ["error"] = message };
        if (data != null) result["data"] = data;
        return result.ToJsonString();
    }

    private static JsonObject Number(string name, double value) => new() { [name] = value };
    private static JsonObject Text(string name, string value) => new() { [name] = value };

    private static double? TryNumber(JsonNode? node)
    {
        if (node == null) return null;
        try { return node.GetValue<double>(); }
        catch
        {
            string raw = node.ToJsonString().Trim().Trim('"');
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                ? value
                : null;
        }
    }

    // ── Compact bulk command protocol ────────────────────────────────────────
    private async Task<string> BulkAsync(DjToolCall call, CancellationToken ct)
    {
        string seq = call.GetString("seq");
        if (seq.Trim() == "?" || seq.Trim().Equals("help", StringComparison.OrdinalIgnoreCase))
            return Ok("Compact Q grammar.", new JsonObject { ["grammar"] = DjToolCatalog.CompactGrammar });
        if (string.IsNullOrWhiteSpace(seq) && call.Arguments["ops"] is JsonArray rawOps) seq = SequenceFromOps(rawOps);
        if (string.IsNullOrWhiteSpace(seq))
            return Fail("q needs 'seq' (compact commands) or 'ops' (array of short objects).");

        (List<DjCompactOp> ops, List<string> errors) = DjCompactCommandParser.Parse(seq);
        if (ops.Count == 0)
            return Fail("No valid compact ops. " + string.Join(" | ", errors));

        int baseDelay = Math.Clamp(call.GetInt("at_ms", 0), 0, 600000);
        bool parallel = call.GetBool("parallel", true);
        var qClock = Stopwatch.StartNew();
        var plan = new JsonArray();
        int cursor = 0;
        int scheduled = 0;

        foreach (DjCompactOp op in ops)
        {
            if (!ValidateCompactOp(op, out string error)) { errors.Add(error); continue; }

            int start = baseDelay + Math.Max(0, op.DelayMs) + (parallel ? 0 : cursor);
            if (op.Kind == DjCompactOpKind.Wait)
            {
                cursor += Math.Max(0, (int)op.Value1);
                continue;
            }

            DjCompactOp captured = op;
            int plannedStart = start;
            this.Schedule("q-" + op.Kind, TimeSpan.FromMilliseconds(plannedStart),
                () => this.RunTimedCompactOpAsync(captured, plannedStart, qClock, ct), ct);
            plan.Add(new JsonObject
            {
                ["op"] = CompactOpName(op.Kind),
                ["track"] = op.Track,
                ["in_ms"] = start,
                ["raw"] = op.Raw
            });
            scheduled++;
            if (!parallel) cursor += CompactDurationMs(op);
        }

        var errorArray = new JsonArray();
        foreach (string error in errors) errorArray.Add(error);
        return Ok($"Queued {scheduled} DJ op(s) from one q call.",
            new JsonObject
            {
                ["scheduled"] = scheduled,
                ["parallel"] = parallel,
                ["plan"] = plan,
                ["errors"] = errorArray
            });
    }

    private async Task<string> RunTimedCompactOpAsync(
        DjCompactOp op, int plannedStartMs, Stopwatch qClock, CancellationToken ct)
    {
        int startedMs = (int)Math.Round(qClock.Elapsed.TotalMilliseconds);
        var stations = new DjTimingStations();
        stations.Mark("planned", $"+{plannedStartMs}ms");
        stations.Mark("started", $"{CompactOpName(op.Kind)} {op.Track}");
        var sw = Stopwatch.StartNew();
        string result;
        try
        {
            result = await this.ExecuteCompactOpAsync(op, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = Fail($"Scheduled {op.Kind} failed: {ex.Message}");
        }
        finally
        {
            sw.Stop();
        }
        stations.Mark("op_execute", CompactOpName(op.Kind));

        bool ok = false;
        try { ok = (JsonNode.Parse(result) as JsonObject)?["ok"]?.GetValue<bool>() ?? false; }
        catch (JsonException) { }

        var report = new JsonObject
        {
            ["kind"] = "execution_report",
            ["source"] = "q",
            ["op"] = CompactOpName(op.Kind),
            ["track"] = op.Track,
            ["raw"] = op.Raw,
            ["planned_in_ms"] = plannedStartMs,
            ["started_in_ms"] = startedMs,
            ["timing_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            ["ok"] = ok,
            ["result"] = result,
            ["timings"] = stations.ToJson()
        };
        try { this.ExecutionReport?.Invoke(report.ToJsonString()); }
        catch { }
        WindowMain.DjLog($"EXEC {CompactOpName(op.Kind)} {op.Track} planned={plannedStartMs}ms " +
                         $"started={startedMs}ms took={sw.ElapsedMilliseconds}ms ok={ok}");
        return result;
    }

    private static string SequenceFromOps(JsonArray rawOps)
    {
        var lines = new List<string>();
        foreach (JsonNode? node in rawOps)
        {
            if (node is not JsonObject item) continue;
            string op = NodeString(item, "op") ?? NodeString(item, "kind") ?? NodeString(item, "t") ?? "";
            string track = NodeString(item, "t") ?? NodeString(item, "track") ?? NodeString(item, "id") ?? "";
            int ms = NodeInt(item, "ms") ?? NodeInt(item, "hold_ms") ?? NodeInt(item, "duration_ms") ?? 0;
            string value = NodeString(item, "v") ?? NodeString(item, "value") ?? NodeString(item, "ms") ?? "";
            if (op.Length == 0) continue;
            string line = track.Length > 0 ? $"{op} {track}" : op;
            if (value.Length > 0) line += " " + value;
            else if (ms > 0) line += " " + ms.ToString(CultureInfo.InvariantCulture);
            lines.Add(line);
        }
        return string.Join("; ", lines);
    }

    private static string? NodeString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out JsonNode? node) && node != null
            ? NodeText(node)
            : null;

    private static int? NodeInt(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out JsonNode? node) && node != null && TryNumber(node) is double number
            ? (int)Math.Round(number, MidpointRounding.AwayFromZero)
            : null;

    private bool ValidateCompactOp(DjCompactOp op, out string error)
    {
        error = "";
        if (op.Kind is DjCompactOpKind.Hold or DjCompactOpKind.Pause or DjCompactOpKind.Resume or
            DjCompactOpKind.Stop or DjCompactOpKind.Play or DjCompactOpKind.SchedulePlay or
            DjCompactOpKind.Nudge or DjCompactOpKind.Varispeed or DjCompactOpKind.Volume or
            DjCompactOpKind.Seek or DjCompactOpKind.Next or DjCompactOpKind.Preload or DjCompactOpKind.Listen)
        {
            if (this.ResolveTrack(op.Track, op.Raw) == null && this.ResolveTrackByKeyOnly(op.Track) == null)
            {
                error = $"Track '{op.Track}' not found. Call l (list) first.";
                return false;
            }
        }
        if (op.Kind == DjCompactOpKind.Sync)
        {
            if (this.ResolveTrack(op.Track, op.Raw) == null)
            {
                error = $"Sync master '{op.Track}' not found.";
                return false;
            }
            if (op.TargetList.Count(t => this.ResolveTrack(t) != null) == 0)
            {
                error = "No valid sync targets.";
                return false;
            }
        }
        return true;
    }

    private async Task<string> ExecuteCompactOpAsync(DjCompactOp op, CancellationToken ct)
    {
        // Canonicalize once so fuzzy names, tN refs and paths with spaces survive every downstream tool.
        string track = this.ResolveTrack(op.Track, op.Raw)?.Key ?? op.Track;
        switch (op.Kind)
        {
            case DjCompactOpKind.Hold:
                return await this.HoldAsync(track, op.Value2, ct).ConfigureAwait(false);

            case DjCompactOpKind.Pause:
                return await this.PauseTrackAsync(Call("pause_track", Text("track_id", track)), true).ConfigureAwait(false);
            case DjCompactOpKind.Resume:
                return await this.PauseTrackAsync(Call("resume_track", Text("track_id", track)), false).ConfigureAwait(false);
            case DjCompactOpKind.Stop:
                return await this.StopTrackAsync(Call("stop_track", Text("track_id", track))).ConfigureAwait(false);
            case DjCompactOpKind.Play:
            case DjCompactOpKind.SchedulePlay:
                return this.PlayTrack(Call("play_track", Text("track_id", track), Number("at_seconds", op.Value1)));
            case DjCompactOpKind.Nudge:
                return this.NudgeTrack(Call("nudge_track", Text("track_id", track),
                    Number("percent", op.Value1), Number("duration_ms", op.Value2)));
            case DjCompactOpKind.Varispeed:
                return this.VarispeedTrack(Call("varispeed_track", Text("track_id", track),
                    Number("speed_factor", op.Value1), Number("hold_ms", op.Value2)));
            case DjCompactOpKind.Volume:
                return this.SetVolume(Call("set_track_volume", Text("track_id", track),
                    Number("volume", op.Value1), Number("fade_ms", op.Value2)));
            case DjCompactOpKind.Seek:
                return this.SeekTrack(Call("seek_track", Text("track_id", track),
                    Number("position", op.Value1), Text("unit", op.Text)), ct);
            case DjCompactOpKind.Sync:
            {
                var targets = new JsonArray();
                foreach (string target in op.TargetList)
                    targets.Add(this.ResolveTrack(target, op.Raw)?.Key ?? target);
                return await this.SyncTracksAsync(Call("sync_tracks",
                    Text("master_track_id", track),
                    new JsonObject { ["target_track_ids"] = targets },
                    Text("mode", string.IsNullOrEmpty(op.Text) ? "nudge" : op.Text),
                    Number("duration_ms", op.Value1)), ct).ConfigureAwait(false);
            }
            case DjCompactOpKind.Next:
                return this.SetNextTrack(Call("set_next_track", Text("track_id", track)));
            case DjCompactOpKind.Preload:
                return await this.PreloadTrackAsync(Call("preload_track", Text("track_id", track)), ct).ConfigureAwait(false);
            case DjCompactOpKind.Reorder:
            {
                var ids = new JsonArray();
                foreach (string id in op.TargetList)
                {
                    TrackRef? refTrack = this.ResolveTrack(id, op.Raw) ?? this.ResolveTrackByKeyOnly(id);
                    if (refTrack != null) ids.Add(refTrack.Key);
                }
                return this.ReorderQueue(Call("reorder_queue", new JsonObject { ["ordered_track_ids"] = ids }));
            }
            case DjCompactOpKind.Crossfade:
                return this.SetCrossfade(Call("set_crossfade", Number("seconds", op.Value1)));
            case DjCompactOpKind.Countdown:
                return this.SetCountdown(Call("set_countdown", new JsonObject { ["enabled"] = op.Value1 > 0 }));
            case DjCompactOpKind.Comment:
                this._log("info", op.Text);
                WindowMain.DjLog(op.Text);
                return Ok("Commented.");
            case DjCompactOpKind.State:
                return this.GetPlaybackState();
            case DjCompactOpKind.List:
                return this.ListTracks(Call("list_playlist_tracks", new JsonObject()));
            case DjCompactOpKind.Wait:
                return Ok($"Waited {(int)op.Value1} ms.");
            case DjCompactOpKind.Listen:
            {
                var args = new JsonObject
                {
                    ["track_id"] = track,
                    ["start_seconds"] = op.Value1,
                    ["duration_seconds"] = op.Value2,
                    ["question"] = op.Text,
                    ["mono"] = op.Value4 > 0
                };
                if (op.Value3 >= 8000 && op.Value3 <= 48000) args["sample_rate"] = op.Value3;
                return await this.ListenToTrackAsync(Call("listen_to_track", args), ct).ConfigureAwait(false);
            }
            case DjCompactOpKind.Speak:
            {
                var args = new JsonObject { ["text"] = op.Text };
                foreach (string option in op.TargetList) ApplyVoiceOption(args, option);
                return await this.SpeakAsync(Call("speak", args), ct).ConfigureAwait(false);
            }
            case DjCompactOpKind.ImportTarget:
            {
                var args = new JsonObject { ["target_bpm"] = op.Value1 };
                foreach (string option in op.TargetList) ApplyImportOption(args, option);
                return await this.SetImportTargetBpmAsync(Call("set_import_target_bpm", args), ct).ConfigureAwait(false);
            }
            case DjCompactOpKind.Release:
            {
                var args = new JsonObject
                {
                    ["track_id"] = track,
                    ["release_delay_ms"] = op.Value1,
                    ["release_cycles"] = op.Value2,
                    ["release_step_ms"] = op.Value3,
                    ["release_offset_ms"] = op.Value4
                };
                foreach (string option in op.TargetList) ApplyImportOption(args, option);
                return await this.LoadAndReleaseAsync(Call("load_and_release", args), ct).ConfigureAwait(false);
            }
            case DjCompactOpKind.Stretch:
            {
                var args = new JsonObject { ["track_id"] = track, ["mode"] = string.IsNullOrEmpty(op.Text) ? "queue" : op.Text };
                if (op.Value1 > 0) args["factor"] = op.Value1;
                if (op.Value2 > 0) args["target_bpm"] = op.Value2;
                foreach (string option in op.TargetList) ApplyStretchOption(args, option);
                return await this.StretchTrackAsync(Call("stretch_track", args), ct).ConfigureAwait(false);
            }
            case DjCompactOpKind.Preview:
            {
                // Preview sources are protocol words, not track refs; use the raw op value.
                string source = string.IsNullOrEmpty(op.Track) ? "last" : op.Track.ToLowerInvariant();
                var args = new JsonObject { ["source"] = source, ["question"] = op.Text };
                if (op.Value1 > 0) args["duration_seconds"] = op.Value1;
                if (op.Value2 >= 8000 && op.Value2 <= 48000) args["sample_rate"] = op.Value2;
                args["mono"] = op.Value4 > 0;
                if (source == "mix") return await this.PreviewMixAsync(Call("preview_mix", args), ct).ConfigureAwait(false);
                return await this.PreviewLastAsync(Call("preview_last", args), ct).ConfigureAwait(false);
            }
            default:
                return Fail($"Compact op {op.Kind} is not implemented.");
        }
    }

    private async Task<string> HoldAsync(string trackId, double milliseconds, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(trackId, out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        int hold = Math.Clamp((int)Math.Round(milliseconds), 20, 4000);
        await audio.PauseAsync().ConfigureAwait(false);
        try { await Task.Delay(hold, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { await audio.PauseAsync().ConfigureAwait(false); }
        return Ok($"Held {audio.Name} for {hold} ms, then resumed.");
    }

    private static void ApplyImportOption(JsonObject args, string option)
    {
        int eq = option.IndexOf('=');
        string key = (eq > 0 ? option[..eq] : option).Trim().ToLowerInvariant();
        string value = eq > 0 ? option[(eq + 1)..].Trim().Trim('"', '\'') : "1";
        switch (key)
        {
            case "tag": args["use_tag_bpm"] = ParseVoiceBool(value); break;
            case "notag": args["use_tag_bpm"] = !ParseVoiceBool(value); break;
            case "scan": args["scan_fallback"] = ParseVoiceBool(value); break;
            case "noscan": args["scan_fallback"] = !ParseVoiceBool(value); break;
            case "threads": case "th": args["threads"] = (int)ParseVoiceNumber(value, Math.Max(1, Environment.ProcessorCount / 2)); break;
            case "chunk": case "chunk_size": args["chunk_size"] = (int)ParseVoiceNumber(value, 8192); break;
            case "overlap": args["overlap"] = ParseVoiceNumber(value, 0.5); break;
            case "offload": args["offload"] = ParseVoiceBool(value); break;
            case "delay": case "delay_ms": args["release_delay_ms"] = ParseVoiceNumber(value, 0); break;
            case "step": case "step_ms": args["release_step_ms"] = ParseVoiceNumber(value, 0); break;
            case "offset": case "offset_ms": args["release_offset_ms"] = ParseVoiceNumber(value, 0); break;
        }
    }

    private static void ApplyStretchOption(JsonObject args, string option)
    {
        int eq = option.IndexOf('=');
        string key = (eq > 0 ? option[..eq] : option).Trim().ToLowerInvariant();
        string value = eq > 0 ? option[(eq + 1)..].Trim().Trim('"', '\'') : "1";
        switch (key)
        {
            case "from": case "initial_bpm": args["initial_bpm"] = ParseVoiceNumber(value, 0); break;
            case "threads": case "th": args["threads"] = (int)ParseVoiceNumber(value, Math.Max(1, Environment.ProcessorCount / 2)); break;
            case "chunk": case "chunk_size": args["chunk_size"] = (int)ParseVoiceNumber(value, 8192); break;
            case "overlap": args["overlap"] = ParseVoiceNumber(value, 0.5); break;
            case "channeled": args["channeled"] = ParseVoiceBool(value); break;
            case "plain": args["channeled"] = !ParseVoiceBool(value); break;
            case "offload": args["offload"] = ParseVoiceBool(value); break;
            case "rms": case "rms_match": args["rms_match"] = ParseVoiceBool(value); break;
            case "normalize": args["normalize"] = ParseVoiceNumber(value, 0); break;
        }
    }

    private static void ApplyVoiceOption(JsonObject args, string option)
    {
        int eq = option.IndexOf('=');
        if (eq <= 0) return;
        string key = option[..eq].Trim().ToLowerInvariant();
        string value = option[(eq + 1)..].Trim().Trim('"', '\'');
        switch (key)
        {
            case "sp": case "speed": args["speed"] = ParseVoiceNumber(value, 1); break;
            case "voice": args["voice_name"] = value.Replace('_', ' '); break;
            case "pitch": case "base_pitch_hz": args["base_pitch_hz"] = ParseVoiceNumber(value, 195); break;
            case "lang": case "language": args["language"] = value; break;
            case "win": case "windows": case "sapi": args["use_windows_speech"] = ParseVoiceBool(value); break;
            case "sing": args["singing"] = ParseVoiceBool(value); break;
            case "rate": case "sample_rate": args["sample_rate"] = (int)ParseVoiceNumber(value, 44100); break;
            case "ch": case "channels": args["channels"] = (int)ParseVoiceNumber(value, 1); break;
            case "formant": args["formant_scale"] = ParseVoiceNumber(value, 1); break;
            case "breath": case "breathiness": args["breathiness"] = ParseVoiceNumber(value, 0.2); break;
            case "rough": case "roughness": args["roughness"] = ParseVoiceNumber(value, 0.08); break;
            case "vib": case "vibrato_cents": args["vibrato_cents"] = ParseVoiceNumber(value, 10); break;
            case "vibhz": case "vibrato_hz": args["vibrato_hz"] = ParseVoiceNumber(value, 5); break;
            case "voicing": args["voicing"] = ParseVoiceNumber(value, 0.85); break;
            case "noise": args["noise"] = ParseVoiceNumber(value, 0.5); break;
        }
    }

    private static double ParseVoiceNumber(string value, double fallback) =>
        double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            ? parsed : fallback;

    private static bool ParseVoiceBool(string value) =>
        value is "1" or "on" or "true" or "yes" or "win" ||
        (bool.TryParse(value, out bool parsed) && parsed);

    private static DjToolCall Call(string name, params JsonObject[] args)
    {
        var merged = new JsonObject();
        foreach (JsonObject arg in args)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in arg) merged[kv.Key] = kv.Value?.DeepClone();
        }
        return new DjToolCall
        {
            Id = $"q-{Guid.NewGuid():N}",
            Name = name,
            ArgumentsJson = merged.ToJsonString()
        };
    }

    private static int CompactDurationMs(DjCompactOp op) => op.Kind switch
    {
        DjCompactOpKind.Hold => Math.Max(0, (int)op.Value2),
        DjCompactOpKind.Wait => Math.Max(0, (int)op.Value1),
        DjCompactOpKind.Nudge => Math.Max(0, (int)op.Value2),
        DjCompactOpKind.Varispeed => Math.Max(0, (int)op.Value2),
        _ => 0
    };

    private static string CompactOpName(DjCompactOpKind kind) => kind switch
    {
        DjCompactOpKind.Hold => "hold",
        DjCompactOpKind.Pause => "pause",
        DjCompactOpKind.Resume => "resume",
        DjCompactOpKind.Stop => "stop",
        DjCompactOpKind.Play => "play",
        DjCompactOpKind.SchedulePlay => "schedule",
        DjCompactOpKind.Nudge => "nudge",
        DjCompactOpKind.Varispeed => "speed",
        DjCompactOpKind.Volume => "volume",
        DjCompactOpKind.Seek => "seek",
        DjCompactOpKind.Sync => "sync",
        DjCompactOpKind.Next => "next",
        DjCompactOpKind.Reorder => "order",
        DjCompactOpKind.Preload => "preload",
        DjCompactOpKind.Crossfade => "xfade",
        DjCompactOpKind.Countdown => "countdown",
        DjCompactOpKind.Comment => "comment",
        DjCompactOpKind.State => "state",
        DjCompactOpKind.List => "list",
        DjCompactOpKind.Wait => "wait",
        DjCompactOpKind.Listen => "listen",
        DjCompactOpKind.Speak => "speak",
        DjCompactOpKind.Preview => "preview",
        DjCompactOpKind.Stretch => "stretch",
        DjCompactOpKind.ImportTarget => "import_target_bpm",
        DjCompactOpKind.Release => "release",
        _ => kind.ToString().ToLowerInvariant()
    };

    private sealed class TrackRef
    {
        public string Key = "";
        public string Display = "";
        public string Path = "";
        public AudioObj? Audio;
    }

    private TrackRef? ResolveTrack(string? id, string? rawHint = "")
    {
        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(rawHint)) return null;
        PlaylistEngine engine = this._main.PlaylistEngineForDj;
        IReadOnlyList<AudioObj> all = this._main.GetDjLoadableTracks();
        PlaylistQueueSnapshot snapshot = engine.GetQueueSnapshot();

        var candidates = new List<DjTrackMatcher.Candidate>();
        var keys = new List<string>(snapshot.FilePaths);
        if (!string.IsNullOrEmpty(snapshot.OriginalCurrentPath) &&
            !keys.Any(k => k.Equals(snapshot.OriginalCurrentPath, StringComparison.OrdinalIgnoreCase)))
        {
            keys.Add(snapshot.OriginalCurrentPath!);
        }

        foreach (string key in keys)
        {
            string display = engine.GetTrackDisplayName(key) ?? Path.GetFileName(key) ?? key;
            string path = engine.GetTrackFilePath(key) ?? (File.Exists(key) ? key : "");
            candidates.Add(new DjTrackMatcher.Candidate(key, display, path));
        }

        foreach (AudioObj audio in all)
        {
            string key = WindowMain.GetDjTrackKey(audio);
            if (candidates.Any(c => c.Id.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
            candidates.Add(new DjTrackMatcher.Candidate(key, audio.Name,
                audio.FilePath ?? audio.LastExportPath ?? ""));
        }

        int? index = DjTrackMatcher.FindIndex(candidates, id);
        if (index == null && !string.IsNullOrWhiteSpace(rawHint))
            index = DjTrackMatcher.FindIndex(candidates, rawHint);
        if (index == null) return null;

        DjTrackMatcher.Candidate match = candidates[index.Value];
        return new TrackRef
        {
            Key = match.Id,
            Display = match.Name,
            Path = match.Path,
            Audio = FindLiveAudio(match.Id, match.Name, match.Path, all)
        };
    }

    private static AudioObj? FindLiveAudio(string key, string display, string path, IReadOnlyList<AudioObj> all)
    {
        AudioObj? direct = all.FirstOrDefault(a => WindowMain.GetDjTrackKey(a).Equals(key, StringComparison.OrdinalIgnoreCase));
        if (direct != null) return direct;

        if (key.StartsWith("ram://", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(key[6..], out Guid referenceId))
        {
            direct = all.FirstOrDefault(a => a.Id == referenceId);
            if (direct != null) return direct;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            direct = all.FirstOrDefault(a =>
                string.Equals(a.FilePath, path, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.LastExportPath, path, StringComparison.OrdinalIgnoreCase));
            if (direct != null) return direct;
        }

        return all.FirstOrDefault(a => a.Name.Equals(display, StringComparison.OrdinalIgnoreCase));
    }

    private AudioObj? EnsureAudio(TrackRef? track)
    {
        if (track == null) return null;
        if (track.Audio?.Data != null && track.Audio.Data.Length > 0) return track.Audio;
        if (string.IsNullOrWhiteSpace(track.Path) || !File.Exists(track.Path)) return track.Audio;

        if (!this._loaded.TryGetValue(track.Key, out AudioObj? loaded))
        {
            loaded = new AudioObj(track.Path, load: true);
            if (loaded.Data == null || loaded.Data.Length == 0)
            {
                loaded.Dispose();
                return track.Audio;
            }
            this._loaded[track.Key] = loaded;
        }
        track.Audio = loaded;
        return loaded;
    }

    private TrackRef? RequireTrack(string? id, out string error)
    {
        TrackRef? track = this.ResolveTrack(id);
        error = track == null ? $"Track '{id}' not found. Call list_playlist_tracks first." : "";
        return track;
    }

    private static double BpmOf(AudioObj audio) => audio.Bpm > 0 ? audio.Bpm : audio.ScannedBpm;

    // ── Documentation / chat ──────────────────────────────────────────────────
    private string DescribeTool(DjToolCall call)
    {
        string name = call.GetString("tool_name", call.GetString("what", "q"));
        DjToolDefinition? tool = DjToolCatalog.Find(name);
        if (tool == null) return Fail($"No tool named '{name}'.");
        var data = new JsonObject
        {
            ["name"] = tool.Name,
            ["aliases"] = new JsonArray(tool.Aliases.Select(alias => (JsonNode?)JsonValue.Create(alias)).ToArray()),
            ["description"] = tool.Description,
            ["parameters"] = tool.Parameters,
            ["example"] = new JsonObject
            {
                ["tool"] = tool.Name,
                ["arguments"] = BuildExample(tool.Parameters)
            },
            ["note"] = "Example values are illustrative. Replace placeholders with exact ids from list_playlist_tracks and omit optional parameters you do not need."
        };
        return Ok($"Documentation for {tool.Name}.", data);
    }

    private static JsonObject BuildExample(JsonObject schema)
    {
        var example = new JsonObject();
        if (schema["properties"] is not JsonObject properties) return example;

        foreach (var property in properties)
        {
            if (property.Value is not JsonObject spec) continue;
            string type = NodeText(spec["type"]);
            JsonNode? value = type switch
            {
                "string" when spec["enum"] is JsonArray enums && enums.Count > 0
                    => JsonValue.Create(NodeText(enums[0])),
                "string" => JsonValue.Create(ExampleString(property.Key)),
                "integer" => JsonValue.Create((long)Math.Ceiling(ExampleNumber(spec))),
                "number" => JsonValue.Create(ExampleNumber(spec)),
                "boolean" => JsonValue.Create(true),
                "array" => BuildExampleArray(property.Key),
                "object" => new JsonObject(),
                _ => JsonValue.Create(ExampleString(property.Key))
            };
            example[property.Key] = value;
        }
        return example;
    }

    private static JsonArray BuildExampleArray(string name)
    {
        var array = new JsonArray();
        array.Add(ExampleString(name));
        return array;
    }

    private static double ExampleNumber(JsonObject spec)
    {
        double min = 0;
        if (spec["minimum"] is JsonNode minimum && double.TryParse(minimum.ToJsonString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
        {
            min = parsed;
        }
        return min > 0 ? min : 1;
    }

    private static string ExampleString(string name) => name switch
    {
        "track_id" or "master_track_id" or "upcoming_track" or "target_track" or "track_a" or "track_b"
            => "<id from list_playlist_tracks>",
        "track_ids" or "target_track_ids" or "ordered_track_ids" => "<id from list_playlist_tracks>",
        "question" => "Where does the first downbeat land?",
        "text" => "Bringing the next track in at 124 BPM.",
        "prompt" => "Which track should play next?",
        "choices" => "Play the next track",
        "at_utc" => "2026-01-01T20:00:00Z",
        "tool_name" or "effect" => "<name from the tool catalog>",
        _ => "<value>"
    };

    private static string NodeText(JsonNode? node)
    {
        if (node == null) return "";
        try { return node.GetValue<string>(); }
        catch { return node.ToJsonString().Trim('"'); }
    }

    private string Comment(DjToolCall call)
    {
        string text = call.GetString("text");
        string level = call.GetString("level", "info");
        this._log(level, text);
        WindowMain.DjLog(text);
        return Ok("Commentary shown in the DJ chat.");
    }

    /// <summary>Builds and validates fully parameterized VocalSynth settings from a tool call.</summary>
    private static VocalSynthSettings? BuildVoiceSettings(DjToolCall call, out string error)
    {
        error = "";
        string text = call.GetString("text");
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "speak needs 'text'.";
            return null;
        }
        if (!Enum.TryParse(call.GetString("language", "English"), ignoreCase: true, out VocalLanguage language))
            language = VocalLanguage.English;

        var settings = new VocalSynthSettings
        {
            Text = text.Trim(),
            Language = language,
            UseWindowsSpeech = call.GetBool("use_windows_speech", false),
            BeepForUnsupportedSounds = call.GetBool("beep_for_unsupported_sounds", false),
            Speed = call.GetDouble("speed", 1),
            SampleRate = call.GetInt("sample_rate", 44100),
            Channels = call.GetInt("channels", 1),
            VoiceName = call.GetString("voice_name", "Adult Female"),
            BasePitchHz = call.GetDouble("base_pitch_hz", 195),
            FormantScale = call.GetDouble("formant_scale", 1),
            Breathiness = call.GetDouble("breathiness", 0.2),
            Roughness = call.GetDouble("roughness", 0.08),
            VibratoCents = call.GetDouble("vibrato_cents", 10),
            VibratoHz = call.GetDouble("vibrato_hz", 5),
            Voicing = call.GetDouble("voicing", 0.85),
            Noise = call.GetDouble("noise", 0.5),
            Singing = call.GetBool("singing", false)
        };
        try { settings.Validate(); }
        catch (Exception ex) { error = $"Invalid voice settings: {ex.Message}"; return null; }
        return settings;
    }

    /// <summary>Speaks DJ text aloud through VocalSynth on an isolated output.</summary>
    private async Task<string> SpeakAsync(DjToolCall call, CancellationToken ct)
    {
        VocalSynthSettings? settings = BuildVoiceSettings(call, out string error);
        if (settings == null) return Fail(error);
        string text = settings.Text;

        this._log("info", $"Speaking: {(text.Length > 200 ? text[..200] + "…" : text)}");
        WindowMain.DjLog("VOICE: " + text.Trim());
        var voiceClock = Stopwatch.StartNew();
        await this._voice.SpeakAsync(settings, ct).ConfigureAwait(false);
        voiceClock.Stop();
        this.Stations?.Add("voice_render_and_playback", voiceClock.Elapsed.TotalMilliseconds,
            $"{settings.SampleRate}Hz, {settings.Channels}ch");

        var data = new JsonObject
        {
            ["text"] = settings.Text,
            ["language"] = settings.Language.ToString(),
            ["voice"] = settings.VoiceName,
            ["speed"] = settings.Speed,
            ["sample_rate"] = settings.SampleRate,
            ["channels"] = settings.Channels,
            ["base_pitch_hz"] = settings.BasePitchHz,
            ["formant_scale"] = settings.FormantScale,
            ["breathiness"] = settings.Breathiness,
            ["roughness"] = settings.Roughness,
            ["vibrato_cents"] = settings.VibratoCents,
            ["vibrato_hz"] = settings.VibratoHz,
            ["voicing"] = settings.Voicing,
            ["noise"] = settings.Noise,
            ["singing"] = settings.Singing
        };
        // Cache a lightweight copy of what was actually spoken; the model can ask for it via pv last.
        DjVoicePreview? rendered = this._voice.LastPreview;
        if (rendered != null && rendered.Data.Length > 0)
        {
            var (mono, rate, _) = this.AudioOptions(Call("preview_voice", new JsonObject()), rendered.SampleRate);
            double seconds = Math.Clamp(rendered.Data.Length / (double)(rendered.SampleRate * rendered.Channels), 0.1, 8);
            byte[] wav = await DjAudioWindow.CreateWavAsync(rendered.Data, rendered.Channels,
                rendered.SampleRate, seconds, mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
            this.CachePreview(wav, "voice", settings.Text, rate, mono ? 1 : 2, seconds);
        }
        data["preview"] = PreviewInfo(this.CurrentPreview);
        return Ok($"Spoke: {text.Trim()}", data);
    }

    /// <summary>Renders a proposed voice line for model feedback without playing it.</summary>
    private async Task<string> PreviewVoiceAsync(DjToolCall call, CancellationToken ct)
    {
        DjVoicePreview? rendered;
        string source;
        if (call.Has("text"))
        {
            VocalSynthSettings? settings = BuildVoiceSettings(call, out string error);
            if (settings == null) return Fail(error);
            var renderClock = Stopwatch.StartNew();
            rendered = await this._voice.RenderPreviewAsync(settings, ct).ConfigureAwait(false);
            renderClock.Stop();
            this.Stations?.Add("voice_preview_render", renderClock.Elapsed.TotalMilliseconds);
            source = settings.Text;
        }
        else
        {
            rendered = this._voice.LastPreview;
            source = "last spoken line";
        }
        if (rendered == null || rendered.Data.Length == 0)
            return Fail("No voice preview available. Call speak or preview_voice with text first.");

        var (mono, rate, _) = this.AudioOptions(call, rendered.SampleRate);
        double seconds = Math.Clamp(call.GetDouble("duration_seconds", 8), 2, 12);
        byte[] wav = await DjAudioWindow.CreateWavAsync(rendered.Data, rendered.Channels,
            rendered.SampleRate, seconds, mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        DjAudioPreview? preview = this.CachePreview(wav, "voice", source, rate, mono ? 1 : 2, seconds);
        if (preview == null) return Fail("Voice preview render was empty.");
        string question = call.GetString("question",
            "This is the DJ voice line you produced. Does the delivery sound right? Reply with one short note.");
        return await this.AskPreviewAsync(preview, question, ct).ConfigureAwait(false);
    }

    /// <summary>Sends the cached last voice/mix/track window back to the model on request.</summary>
    private async Task<string> PreviewLastAsync(DjToolCall call, CancellationToken ct)
    {
        DjAudioPreview? preview = this.CurrentPreview;
        string wanted = call.GetString("source", "").Trim().ToLowerInvariant();
        if (preview == null) return Fail("No audio preview cached yet. Listen to a track/mix or speak first.");
        if (wanted.Length > 0 && wanted != "auto" && !preview.Kind.Equals(wanted, StringComparison.OrdinalIgnoreCase) &&
            !(wanted == "voice" && preview.Kind == "voice"))
        {
            return Fail($"Last preview is '{preview.Kind}', not '{wanted}'.", PreviewInfo(preview));
        }
        string question = call.GetString("question",
            "This is the last audio you produced/used. Give yourself one short quality check and correct it if needed.");
        return await this.AskPreviewAsync(preview, question, ct).ConfigureAwait(false);
    }

    /// <summary>Short current-mix preview cached for fast on-request feedback.</summary>
    private async Task<string> PreviewMixAsync(DjToolCall call, CancellationToken ct)
    {
        AudioObj[] active = this._main.GetDjLoadableTracks().Where(a => a.PlayerPlaying).DistinctBy(a => a.Id).ToArray();
        if (active.Length == 0) return Fail("No tracks are currently playing.");
        var (mono, rate, _) = this.AudioOptions(call, active.Max(a => a.SampleRate));
        double seconds = Math.Clamp(call.GetDouble("duration_seconds", 6), 2, 10);
        byte[] wav = await DjAudioWindow.CreateMixWavAsync(active, seconds, mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        DjAudioPreview? preview = this.CachePreview(wav, "mix", "live mix preview", rate, mono ? 1 : 2, seconds);
        if (preview == null) return Fail("Mix preview was empty.");
        string question = call.GetString("question",
            "This is the current mix preview. Is the blend and timing good? Reply with one short note.");
        return await this.AskPreviewAsync(preview, question, ct).ConfigureAwait(false);
    }

    private string Callbar(DjToolCall call)
    {
        string prompt = call.GetString("prompt");
        List<string> choices = call.Arguments["choices"] is JsonArray array
            ? array.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).Take(6).ToList()
            : [];
        this._showCallbar(prompt, choices);
        return Ok("Callbar shown.");
    }

    // ── State / info ──────────────────────────────────────────────────────────
    private string GetPlaybackState()
    {
        PlaylistQueueSnapshot s = this._main.PlaylistEngineForDj.GetQueueSnapshot();
        (bool nudging, bool pausing, int controlled) = this._main.GetDjSyncState();
        var data = new JsonObject
        {
            ["is_playing"] = s.IsPlaying,
            ["is_paused"] = s.IsPaused,
            ["current_track"] = s.OriginalCurrentPath ?? s.CurrentPath ?? "",
            ["next_track"] = s.NextPath ?? "",
            ["position_seconds"] = Math.Round(s.CurrentPosition.TotalSeconds, 3),
            ["duration_seconds"] = Math.Round(s.CurrentDuration.TotalSeconds, 3),
            ["bpm"] = s.CurrentBpm,
            ["channels"] = s.CurrentChannels,
            ["sample_rate"] = s.CurrentSampleRate,
            ["queue_length"] = s.FilePaths.Count,
            ["crossfade_seconds"] = WindowMain.CrossfadeDurationSeconds,
            ["countdown"] = WindowMain.PlaylistCountdownEnabled,
            ["nudging_syncer"] = nudging,
            ["pausing_syncer"] = pausing,
            ["syncer_tracks"] = controlled
        };
        return Ok("Playback state read.", data);
    }

    private string ListTracks(DjToolCall call)
    {
        PlaylistEngine engine = this._main.PlaylistEngineForDj;
        PlaylistQueueSnapshot s = engine.GetQueueSnapshot();
        bool includeMeta = call.GetBool("include_metadata", true);
        var tracks = new JsonArray();
        for (int i = 0; i < s.FilePaths.Count; i++)
        {
            string key = s.FilePaths[i];
            (TimeSpan duration, float bpm, int channels, int sampleRate, int bitDepth) meta =
                includeMeta ? engine.GetTrackMetadata(key) : default;
            AudioObj? live = this._main.GetDjLoadableTracks()
                .FirstOrDefault(a => WindowMain.GetDjTrackKey(a).Equals(key, StringComparison.OrdinalIgnoreCase));
            tracks.Add(new JsonObject
            {
                ["index"] = i,
                ["ref"] = DjTrackMatcher.Ref(i),
                ["id"] = key,
                ["short_id"] = key.Length <= 8 ? key : key[^8..],
                ["name"] = engine.GetTrackDisplayName(key) ?? Path.GetFileName(key),
                ["path"] = engine.GetTrackFilePath(key) ?? "",
                ["bpm"] = meta.bpm > 0 ? meta.bpm : live != null ? BpmOf(live) : 0,
                ["key"] = live?.ScannedKey ?? live?.Key ?? "",
                ["duration_seconds"] = Math.Round(meta.duration.TotalSeconds, 2),
                ["preloaded"] = engine.HasPreparedOriginalPath(key),
                ["playing"] = string.Equals(key, s.OriginalCurrentPath, StringComparison.OrdinalIgnoreCase),
                ["channels"] = meta.channels,
                ["sample_rate"] = meta.sampleRate
            });
        }
        var data = new JsonObject { ["tracks"] = tracks, ["count"] = tracks.Count };
        return Ok($"{tracks.Count} queued track(s).", data);
    }

    private string GetTrackInfo(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"Track '{track.Display}' has no loadable audio data.");

        float rms = PlaylistNormalizer.MeasureRms(audio.Data);
        double peak = Task.Run(() => AudioAmplitudeProcessor.GetPeakAmplitudeAsync(audio, Math.Max(1, Environment.ProcessorCount / 2)), ct)
            .GetAwaiter().GetResult();
        var data = new JsonObject
        {
            ["id"] = track.Key,
            ["name"] = audio.Name,
            ["path"] = audio.FilePath ?? track.Path,
            ["bpm"] = audio.Bpm,
            ["scanned_bpm"] = audio.ScannedBpm,
            ["key"] = audio.Key ?? "",
            ["scanned_key"] = audio.ScannedKey ?? "",
            ["duration_seconds"] = Math.Round(audio.Duration.TotalSeconds, 3),
            ["sample_rate"] = audio.SampleRate,
            ["channels"] = audio.Channels,
            ["stretch_factor"] = audio.StretchFactor,
            ["volume_percent"] = audio.Volume,
            ["playing"] = audio.PlayerPlaying,
            ["paused"] = audio.Paused,
            ["position_seconds"] = Math.Round(audio.CurrentTime.TotalSeconds, 3),
            ["loop_enabled"] = audio.LoopEnabled,
            ["loop_start_seconds"] = Math.Round(audio.LoopStartSamples / (double)Math.Max(1, audio.SampleRate), 3),
            ["loop_end_seconds"] = Math.Round(audio.LoopEndSamples / (double)Math.Max(1, audio.SampleRate), 3),
            ["sample_rate_factor"] = audio.SampleRateFactor,
            ["rms"] = Math.Round(rms, 5),
            ["peak"] = Math.Round(peak, 5)
        };
        return Ok($"Info for {audio.Name}.", data);
    }

    private string GetActiveDecks()
    {
        var decks = new JsonArray();
        foreach (AudioObj audio in this._main.GetDjLoadableTracks()
                     .Where(a => a.PlayerPlaying || a.Paused)
                     .DistinctBy(a => a.Id))
        {
            decks.Add(new JsonObject
            {
                ["id"] = WindowMain.GetDjTrackKey(audio),
                ["name"] = audio.Name,
                ["bpm"] = BpmOf(audio),
                ["position_seconds"] = Math.Round(audio.CurrentTime.TotalSeconds, 3),
                ["volume_percent"] = audio.Volume,
                ["rate_factor"] = audio.SampleRateFactor,
                ["manual_rate"] = audio.ManualSampleRateFactor,
                ["nudge_rate"] = audio.SyncNudgeSampleRateFactor,
                ["playing"] = audio.PlayerPlaying,
                ["paused"] = audio.Paused
            });
        }
        return Ok($"{decks.Count} active deck(s).", new JsonObject { ["decks"] = decks });
    }

    private string GetSyncStatus()
    {
        (bool nudging, bool pausing, int controlled) = this._main.GetDjSyncState();
        return Ok("Syncer status.", new JsonObject
        {
            ["nudging_active"] = nudging,
            ["pausing_active"] = pausing,
            ["controlled_tracks"] = controlled
        });
    }

    // ── Listening / LLM analysis ──────────────────────────────────────────────
    private (bool Mono, int SampleRate, JsonObject Info) AudioOptions(DjToolCall call, int nativeRate)
    {
        bool hasMono = call.Has("mono") || call.Has("channels");
        bool hasRate = call.Has("sample_rate");
        bool requestedMono = call.Has("mono")
            ? call.GetBool("mono", this.AudioDefaults.Mono)
            : call.GetInt("channels", this.AudioDefaults.Mono ? 1 : 2) <= 1;
        double requestedRate = DjAudioDefaults.ClampStatic(call.GetDouble("sample_rate", this.AudioDefaults.SampleRate));

        bool locked = this.AudioDefaults.LockUserSettings;
        bool mono = locked ? this.AudioDefaults.Mono : (hasMono ? requestedMono : this.AudioDefaults.Mono);
        int rate = locked
            ? this.AudioDefaults.EffectiveRate(nativeRate)
            : (hasRate ? DjAudioDefaults.ClampStatic(requestedRate) : this.AudioDefaults.EffectiveRate(nativeRate));

        var requested = new JsonObject();
        if (hasRate) requested["sample_rate"] = requestedRate;
        if (call.Has("mono")) requested["mono"] = requestedMono;
        else if (call.Has("channels")) requested["channels"] = call.GetInt("channels", mono ? 1 : 2);

        var info = new JsonObject
        {
            ["user_lock"] = locked,
            ["downsample"] = this.AudioDefaults.Downsample,
            ["native_rate"] = nativeRate,
            ["default_rate"] = this.AudioDefaults.SampleRate,
            ["default_mono"] = this.AudioDefaults.Mono,
            ["applied_rate"] = rate,
            ["applied_mono"] = mono
        };
        if (requested.Count > 0) info["requested"] = requested;
        if (locked && requested.Count > 0)
        {
            info["notice"] = "User audio settings override this request. Ask the user to change " +
                             "the DJ chat audio settings if you need different quality.";
        }
        return (mono, rate, info);
    }

    private static JsonObject AudioData(string answer, JsonObject audioInfo) =>
        new() { ["answer"] = answer, ["audio"] = audioInfo };

    private DjAudioPreview? CachePreview(byte[] wav, string kind, string source, int rate, int channels, double seconds)
    {
        if (wav.Length == 0) return null;
        var preview = new DjAudioPreview(wav, kind, source, rate, channels, seconds, DateTime.UtcNow);
        lock (this._previewGate) this._lastPreview = preview;
        return preview;
    }

    private DjAudioPreview? CurrentPreview
    {
        get { lock (this._previewGate) return this._lastPreview; }
    }

    private static JsonObject PreviewInfo(DjAudioPreview? preview)
    {
        if (preview == null) return new JsonObject { ["available"] = false };
        return new JsonObject
        {
            ["available"] = true,
            ["hint"] = "pv last",
            ["kind"] = preview.Kind,
            ["source"] = preview.Source.Length > 80 ? preview.Source[..80] + "…" : preview.Source,
            ["seconds"] = Math.Round(preview.Seconds, 2),
            ["rate"] = preview.Rate,
            ["channels"] = preview.Channels,
            ["finished_utc"] = preview.FinishedUtc.ToString("O")
        };
    }

    private static int AudioRate(JsonObject? info, int fallback) =>
        info?["applied_rate"] is JsonNode rateNode && int.TryParse(rateNode.ToJsonString(), out int rate)
            ? rate : fallback;

    private async Task<string> AskAudioAsync(string question, byte[] wav, CancellationToken ct,
        JsonObject? audioInfo = null, string previewKind = "audio", string previewSource = "")
    {
        if (wav.Length == 0) return Fail("No audio window could be extracted.", audioInfo);
        int rate = AudioRate(audioInfo, this.AudioDefaults.SampleRate);
        int channels = audioInfo?["applied_mono"]?.GetValue<bool>() != false ? 1 : 2;
        double seconds = wav.Length / (double)Math.Max(1, rate * channels * sizeof(short));
        this.CachePreview(wav, previewKind, previewSource, rate, channels, seconds);

        var llmClock = Stopwatch.StartNew();
        DjChatResponse response = await this._llm.SendAsync(
            [DjChatMessage.User(question, wav)], tools: null, cancellationToken: ct).ConfigureAwait(false);
        llmClock.Stop();
        this.Stations?.Add("llm_audio_roundtrip", llmClock.Elapsed.TotalMilliseconds, $"{wav.Length} WAV bytes");
        if (!string.IsNullOrEmpty(response.Error)) return Fail(response.Error);
        string answer = response.Text ?? "(no answer)";
        JsonObject data = audioInfo == null ? Text("answer", answer) : AudioData(answer, audioInfo);
        data["preview"] = PreviewInfo(this.CurrentPreview);
        return Ok(answer, data);
    }

    /// <summary>Replays the cached short WAV to the model. No re-extraction, no extra DSP.</summary>
    private async Task<string> AskPreviewAsync(DjAudioPreview preview, string question, CancellationToken ct)
    {
        var llmClock = Stopwatch.StartNew();
        DjChatResponse response = await this._llm.SendAsync(
            [DjChatMessage.User(question, preview.Wav)], tools: null, cancellationToken: ct).ConfigureAwait(false);
        llmClock.Stop();
        this.Stations?.Add("llm_audio_roundtrip", llmClock.Elapsed.TotalMilliseconds, "cached preview WAV");
        if (!string.IsNullOrEmpty(response.Error)) return Fail(response.Error);
        string answer = response.Text ?? "(no answer)";
        return Ok(answer, new JsonObject
        {
            ["answer"] = answer,
            ["preview"] = PreviewInfo(preview),
            ["audio"] = new JsonObject
            {
                ["user_lock"] = this.AudioDefaults.LockUserSettings,
                ["applied_rate"] = preview.Rate,
                ["applied_mono"] = preview.Channels <= 1
            }
        });
    }

    private async Task<string> ListenToTrackAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail("Track has no audio data.");
        var (mono, rate, audioInfo) = AudioOptions(call, audio.SampleRate);

        double start = call.GetDouble("start_seconds", -1);
        if (start < 0) start = audio.CurrentTime.TotalSeconds;
        double duration = Math.Clamp(call.GetDouble("duration_seconds", 10), 2, 30);
        byte[] wav = await DjAudioWindow.CreateWavAsync(audio, start, duration, mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        string question = call.GetString("question");
        this._log("info", $"Listening {duration:F1}s of {audio.Name} @ {start:F1}s, {rate} Hz {(mono ? "mono" : "stereo")}.");
        return await this.AskAudioAsync(question, wav, ct, audioInfo, "track", audio.Name).ConfigureAwait(false);
    }

    private async Task<string> ListenToMixAsync(DjToolCall call, CancellationToken ct)
    {
        AudioObj[] active = this._main.GetDjLoadableTracks().Where(a => a.PlayerPlaying).DistinctBy(a => a.Id).ToArray();
        if (active.Length == 0) return Fail("No tracks are currently playing.");
        double duration = Math.Clamp(call.GetDouble("duration_seconds", 8), 2, 20);
        var (mono, rate, audioInfo) = AudioOptions(call, active.Max(a => a.SampleRate));
        byte[] wav = await DjAudioWindow.CreateMixWavAsync(active, duration, mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        return await this.AskAudioAsync(call.GetString("question"), wav, ct, audioInfo, "mix", "live mix").ConfigureAwait(false);
    }

    private async Task<string> AnalyzeElementsAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail("Track has no audio data.");
        double start = call.GetDouble("start_seconds", -1);
        if (start < 0) start = audio.CurrentTime.TotalSeconds;
        var (mono, rate, audioInfo) = AudioOptions(call, audio.SampleRate);
        byte[] wav = await DjAudioWindow.CreateWavAsync(audio, start,
            Math.Clamp(call.GetDouble("duration_seconds", 12), 2, 30), mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        return await this.AskAudioAsync(
            "List the prominent elements in this track as a comma-separated list (kick, snare, hats, bass, vocals, synths, fx).", wav, ct, audioInfo, "track", audio.Name).ConfigureAwait(false);
    }

    private async Task<string> AssessHarmonyAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? a = this.RequireTrack(call.GetString("track_a"), out string errorA);
        TrackRef? b = this.RequireTrack(call.GetString("track_b"), out string errorB);
        if (a == null) return Fail(errorA);
        if (b == null) return Fail(errorB);
        AudioObj? audioA = this.EnsureAudio(a);
        AudioObj? audioB = this.EnsureAudio(b);
        if (audioA == null || audioB == null) return Fail("One of the tracks has no audio data.");
        double duration = Math.Clamp(call.GetDouble("duration_seconds", 8), 2, 20);
        var (mono, rate, audioInfo) = AudioOptions(call, Math.Max(audioA.SampleRate, audioB.SampleRate));
        Task<byte[]>[] windows =
        [
            DjAudioWindow.CreateWavAsync(audioA, 0, duration, mono, rate, ct, stations: this.Stations),
            DjAudioWindow.CreateWavAsync(audioB, 0, duration, mono, rate, ct, stations: this.Stations)
        ];
        byte[][] wavs = await Task.WhenAll(windows).ConfigureAwait(false);
        var messages = new List<DjChatMessage>
        {
            DjChatMessage.User("This is track A. Remember its tonal character.", wavs[0]),
            DjChatMessage.User("This is track B. Are A and B harmonically compatible? Answer with compatible/incompatible, the likely keys and a semitone shift suggestion if needed.", wavs[1])
        };
        var llmClock = Stopwatch.StartNew();
        DjChatResponse response = await this._llm.SendAsync(messages, tools: null, cancellationToken: ct).ConfigureAwait(false);
        llmClock.Stop();
        this.Stations?.Add("llm_audio_roundtrip", llmClock.Elapsed.TotalMilliseconds, "two-window audio analysis");
        if (!string.IsNullOrEmpty(response.Error)) return Fail(response.Error!, new JsonObject { ["audio"] = audioInfo });
        string answer = response.Text ?? "";
        this.CachePreview(wavs[1], "track", audioB.Name, rate, mono ? 1 : 2, duration);
        JsonObject data = AudioData(answer, audioInfo);
        data["preview"] = PreviewInfo(this.CurrentPreview);
        return Ok(answer, data);
    }

    private async Task<string> EvaluateSyncAsync(DjToolCall call, CancellationToken ct)
    {
        AudioObj[] active = this._main.GetDjLoadableTracks().Where(a => a.PlayerPlaying).DistinctBy(a => a.Id).ToArray();
        if (active.Length < 2) return Fail("Need at least two playing tracks to evaluate sync.");
        var (mono, rate, audioInfo) = AudioOptions(call, active.Max(a => a.SampleRate));
        byte[] wav = await DjAudioWindow.CreateMixWavAsync(active,
            Math.Clamp(call.GetDouble("duration_seconds", 8), 2, 20), mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        return await this.AskAudioAsync(
            "Are the kicks and transients of the tracks in this mix aligned or clashing? Reply with aligned/clashing plus the concrete millisecond offset and which track should be nudged.", wav, ct, audioInfo, "mix", "live mix").ConfigureAwait(false);
    }

    private async Task<string> SuggestMixInAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? target = this.RequireTrack(call.GetString("target_track"), out string e1);
        TrackRef? upcoming = this.RequireTrack(call.GetString("upcoming_track"), out string e2);
        if (target == null) return Fail(e1);
        if (upcoming == null) return Fail(e2);
        AudioObj? a = this.EnsureAudio(target);
        AudioObj? b = this.EnsureAudio(upcoming);
        if (a == null || b == null) return Fail("Track audio unavailable.");
        var (mono, rate, audioInfo) = AudioOptions(call, Math.Max(a.SampleRate, b.SampleRate));
        Task<byte[]>[] windows =
        [
            DjAudioWindow.CreateWavAsync(a, Math.Max(0, a.CurrentTime.TotalSeconds), 10, mono, rate, ct, stations: this.Stations),
            DjAudioWindow.CreateWavAsync(b, 0, 10, mono, rate, ct, stations: this.Stations)
        ];
        byte[][] wavs = await Task.WhenAll(windows).ConfigureAwait(false);
        var messages = new List<DjChatMessage>
        {
            DjChatMessage.User("Target track currently playing. Remember its groove and downbeats.", wavs[0]),
            DjChatMessage.User("Upcoming track. At which second of this upcoming track should it be mixed in over the target? Reply with one number in seconds and a short reason.", wavs[1])
        };
        var llmClock = Stopwatch.StartNew();
        DjChatResponse response = await this._llm.SendAsync(messages, tools: null, cancellationToken: ct).ConfigureAwait(false);
        llmClock.Stop();
        this.Stations?.Add("llm_audio_roundtrip", llmClock.Elapsed.TotalMilliseconds, "two-window audio analysis");
        if (!string.IsNullOrEmpty(response.Error)) return Fail(response.Error!, new JsonObject { ["audio"] = audioInfo });
        string answer = response.Text ?? "";
        this.CachePreview(wavs[1], "track", b.Name, rate, mono ? 1 : 2, 10);
        JsonObject data = AudioData(answer, audioInfo);
        data["preview"] = PreviewInfo(this.CurrentPreview);
        return Ok(answer, data);
    }

    private async Task<string> GenerateBreakPatternAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail("Track audio unavailable.");
        int steps = Math.Clamp(call.GetInt("steps", 16), 4, 64);
        var (mono, rate, audioInfo) = AudioOptions(call, audio.SampleRate);
        byte[] wav = await DjAudioWindow.CreateWavAsync(audio, call.GetDouble("start_seconds", 0),
            Math.Clamp(call.GetDouble("duration_seconds", 10), 2, 30), mono, rate, ct, stations: this.Stations).ConfigureAwait(false);
        return await this.AskAudioAsync(
            $"Analyze the rhythm and return ONLY a JSON array of {steps} integers (1 = hit, 0 = silence), one bar of {steps} steps.", wav, ct, audioInfo, "track", audio.Name).ConfigureAwait(false);
    }

    // ── Playback / timing ─────────────────────────────────────────────────────
    private string PlayTrack(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        double at = Math.Max(0, call.GetDouble("at_seconds", 0));
        int delay = Math.Clamp(call.GetInt("start_delay_ms", 0), 0, 60000);
        if (delay > 0)
        {
            this.Schedule("play", TimeSpan.FromMilliseconds(delay), () =>
            {
                this._main.PlaylistEngineForDj.PlayTrackNow(track.Key, at);
                WindowMain.DjLog($"Started {track.Display} at {at:F1}s.");
            });
            return Ok($"Scheduled to play {track.Display} in {delay} ms.", Text("track", track.Display));
        }
        bool started = this._main.PlaylistEngineForDj.PlayTrackNow(track.Key, at);
        return started
            ? Ok($"Playing {track.Display} from {at:F1}s.", Text("track", track.Display))
            : Fail($"Could not start {track.Display}.");
    }

    private async Task<string> PauseTrackAsync(DjToolCall call, bool pause)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio != null && (audio.PlayerPlaying || audio.Paused))
        {
            await audio.PauseAsync().ConfigureAwait(false);
            return Ok($"{(pause ? "Paused" : "Resumed")} {audio.Name}.");
        }
        PlaylistEngine engine = this._main.PlaylistEngineForDj;
        PlaylistQueueSnapshot s = engine.GetQueueSnapshot();
        if (track.Key.Equals(s.OriginalCurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            if (pause) engine.Pause(); else engine.Play();
            return Ok($"{(pause ? "Paused" : "Resumed")} playlist on {track.Display}.");
        }
        return Fail($"{track.Display} is not actively playing.");
    }

    private async Task<string> StopTrackAsync(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio != null)
        {
            await audio.StopAsync().ConfigureAwait(false);
            return Ok($"Stopped {audio.Name}.");
        }
        return Fail($"No active audio for {track.Display}.");
    }

    private string TogglePause(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        int hold = Math.Clamp(call.GetInt("hold_ms", 120), 20, 4000);
        int repeat = Math.Clamp(call.GetInt("repeat", 1), 1, 16);
        this.Schedule("pause-cut", TimeSpan.Zero, async () =>
        {
            AudioObj? audio = this.EnsureAudio(track);
            if (audio == null) return;
            for (int i = 0; i < repeat; i++)
            {
                await audio.PauseAsync().ConfigureAwait(false);
                await Task.Delay(hold).ConfigureAwait(false);
                await audio.PauseAsync().ConfigureAwait(false);
                if (i + 1 < repeat) await Task.Delay(hold).ConfigureAwait(false);
            }
        });
        return Ok($"Scheduled {repeat} pause cut(s) of {hold} ms on {track.Display}.");
    }

    private string SeekTrack(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        double position = Math.Max(0, call.GetDouble("position", 0));
        string unit = call.GetString("unit", "seconds");
        if (unit.Equals("beats", StringComparison.OrdinalIgnoreCase))
        {
            double bpm = BpmOf(audio);
            if (bpm <= 0) return Fail("Cannot convert beats: BPM unknown. Run scan_bpm first.");
            position *= 60.0 / bpm;
        }
        audio.Seek(position);
        return Ok($"Seeked {audio.Name} to {position:F2}s.", Number("position_seconds", position));
    }

    private string SetVolume(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        float target = (float)Math.Clamp(call.GetDouble("volume", 1), 0, 1);
        int fade = Math.Clamp(call.GetInt("fade_ms", 0), 0, 30000);
        if (fade <= 0)
        {
            audio.SetPlaybackVolume(target);
            if (!audio.PlayerPlaying) audio.Volume = target * 100f;
            return Ok($"Volume of {audio.Name} set to {target:P0}.");
        }
        this.Schedule("volume", TimeSpan.Zero, async () =>
        {
            float from = audio.Volume / 100f;
            int steps = Math.Max(2, fade / 25);
            for (int i = 1; i <= steps; i++)
            {
                float value = from + (target - from) * i / steps;
                audio.SetPlaybackVolume(value);
                if (!audio.PlayerPlaying) audio.Volume = value * 100f;
                await Task.Delay(Math.Max(1, fade / steps)).ConfigureAwait(false);
            }
        });
        return Ok($"Fading {audio.Name} to {target:P0} over {fade} ms.");
    }

    private string SetLoop(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        bool enabled = call.GetBool("enabled", true);
        int sr = Math.Max(1, audio.SampleRate);
        long start = (long)Math.Max(0, call.GetDouble("start_seconds", 0) * sr);
        long end = (long)Math.Max(start + 1, call.GetDouble("end_seconds", audio.Duration.TotalSeconds) * sr);
        audio.UpdateLoopFraction(start, end, -1, enabled, true);
        return Ok($"Loop {(enabled ? "enabled" : "disabled")} on {audio.Name} ({start / (double)sr:F2}s - {end / (double)sr:F2}s).");
    }

    private string NudgeTrack(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        double percent = Math.Clamp(call.GetDouble("percent", 1), -20, 20);
        int duration = Math.Clamp(call.GetInt("duration_ms", 250), 20, 5000);
        audio.SyncNudgeSampleRateFactor = 1.0 + percent / 100.0;
        Task.Run(() => audio.ApplyCombinedSampleRateAsync()).GetAwaiter().GetResult();
        this.Schedule("nudge-reset", TimeSpan.FromMilliseconds(duration), async () =>
        {
            audio.SyncNudgeSampleRateFactor = 1.0;
            await audio.ApplyCombinedSampleRateAsync().ConfigureAwait(false);
        });
        return Ok($"Nudged {audio.Name} by {percent:+0.00;-0.00;0}% for {duration} ms.");
    }

    private string VarispeedTrack(DjToolCall call)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        double factor = Math.Clamp(call.GetDouble("speed_factor", 1), 0.5, 2);
        int hold = Math.Clamp(call.GetInt("hold_ms", 0), 0, 600000);
        int ramp = Math.Clamp(call.GetInt("ramp_ms", 0), 0, 5000);
        double from = audio.ManualSampleRateFactor;

        this.Schedule("varispeed", TimeSpan.Zero, async () =>
        {
            int steps = ramp > 0 ? Math.Max(2, ramp / 20) : 1;
            for (int i = 1; i <= steps; i++)
            {
                double value = ramp > 0 ? from + (factor - from) * i / steps : factor;
                audio.ManualSampleRateFactor = value;
                await audio.ApplyCombinedSampleRateAsync().ConfigureAwait(false);
                if (ramp > 0) await Task.Delay(Math.Max(1, ramp / steps)).ConfigureAwait(false);
            }
            if (hold > 0)
            {
                await Task.Delay(hold).ConfigureAwait(false);
                audio.ManualSampleRateFactor = 1.0;
                await audio.ApplyCombinedSampleRateAsync().ConfigureAwait(false);
            }
        });
        return Ok($"Varispeed {audio.Name} => {factor:F4}x" + (hold > 0 ? $" for {hold} ms." : " (held)."));
    }

    private async Task<string> SyncTracksAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? masterRef = this.RequireTrack(call.GetString("master_track_id"), out string e1);
        if (masterRef == null) return Fail(e1);
        AudioObj? master = this.EnsureAudio(masterRef);
        if (master == null) return Fail($"Master {masterRef.Display} has no audio.");

        var ids = call.Arguments["target_track_ids"] is JsonArray arr
            ? arr.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
            : [];
        var targets = new List<AudioObj>();
        foreach (string id in ids)
        {
            TrackRef? t = this.ResolveTrack(id);
            AudioObj? a = t == null ? null : this.EnsureAudio(t);
            if (a != null && !ReferenceEquals(a, master)) targets.Add(a);
        }
        if (targets.Count == 0) return Fail("No valid target tracks.");

        string mode = call.GetString("mode", "nudge");
        string align = call.GetString("align_to", "downbeat");
        int offsetMs = call.GetInt("offset_ms", 0);
        int duration = Math.Clamp(call.GetInt("duration_ms", 4000), 100, 60000);
        double masterBpm = BpmOf(master);
        double targetSeconds = master.CurrentTime.TotalSeconds + offsetMs / 1000.0;

        if (!align.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            foreach (AudioObj target in targets)
            {
                double bpm = BpmOf(target);
                if (bpm <= 0 || masterBpm <= 0) continue;
                double beat = 60.0 / bpm;
                double aligned = Math.Floor(targetSeconds / beat) * beat;
                if (align.Equals("downbeat", StringComparison.OrdinalIgnoreCase))
                {
                    double bar = beat * 4;
                    aligned = Math.Floor(targetSeconds / bar) * bar;
                }
                target.Seek(Math.Max(0, aligned));
            }
        }
        else
        {
            foreach (AudioObj target in targets) target.Seek(Math.Max(0, targetSeconds));
        }

        if (mode is "pausing" or "both")
        {
            _ = PausingPlaybackSyncer.RunForAsync(targets.Append(master), duration / 1000.0, frequency: 0.1, grain: 10);
        }
        if (mode is "nudge" or "both")
        {
            var cts = new CancellationTokenSource(duration);
            _ = new NudgingPlaybackSyncer(targets.Append(master), cts.Token, checkInterval: 0.1, maxNudgeFactor: 0.05);
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return Ok($"Synced {targets.Count} track(s) to {master.Name} ({mode}, {duration} ms).");
    }

    private string SetSyncer(DjToolCall call)
    {
        string mode = call.GetString("mode", "nudging");
        bool enabled = call.GetBool("enabled", false);
        var ids = call.Arguments["track_ids"] is JsonArray arr
            ? arr.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
            : [];
        var tracks = new List<AudioObj>();
        foreach (string id in ids)
        {
            TrackRef? t = this.ResolveTrack(id);
            AudioObj? a = t == null ? null : this.EnsureAudio(t);
            if (a != null) tracks.Add(a);
        }
        this._main.DjSetSyncer(mode, enabled, tracks, call.GetDouble("max_nudge_factor", 0.05));
        return Ok($"{mode} syncer {(enabled ? "started" : "stopped")} on {(tracks.Count > 0 ? tracks.Count : "all active")} track(s).");
    }

    private string SetCrossfade(DjToolCall call)
    {
        double seconds = Math.Clamp(call.GetDouble("seconds", 0), 0, 30);
        WindowMain.DjSetCrossfade(seconds);
        return Ok($"Crossfade set to {seconds:F1}s.");
    }

    private string SetCountdown(DjToolCall call)
    {
        bool enabled = call.GetBool("enabled", true);
        WindowMain.DjSetCountdown(enabled);
        return Ok($"Countdown {(enabled ? "enabled" : "disabled")}.");
    }

    private string ReorderQueue(DjToolCall call)
    {
        var ids = call.Arguments["ordered_track_ids"] is JsonArray arr
            ? arr.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
            : [];
        var keys = new List<string>();
        foreach (string id in ids)
        {
            TrackRef? t = this.ResolveTrack(id) ?? this.ResolveTrackByKeyOnly(id);
            if (t != null) keys.Add(t.Key);
        }
        int count = this._main.PlaylistEngineForDj.ReorderQueue(keys);
        return Ok($"Playlist order set ({count} upcoming tracks).", Text("order", string.Join(" -> ", keys)));
    }

    private TrackRef? ResolveTrackByKeyOnly(string key)
    {
        var candidates = this._main.GetDjLoadableTracks()
            .Select(a => new DjTrackMatcher.Candidate(WindowMain.GetDjTrackKey(a), a.Name,
                a.FilePath ?? a.LastExportPath ?? ""))
            .ToList();
        int? index = DjTrackMatcher.FindIndex(candidates, key);
        if (index == null) return null;
        DjTrackMatcher.Candidate match = candidates[index.Value];
        return new TrackRef { Key = match.Id, Display = match.Name, Path = match.Path };
    }

    private string SetNextTrack(DjToolCall call)
    {
        TrackRef? track = this.ResolveTrack(call.GetString("track_id")) ?? this.ResolveTrackByKeyOnly(call.GetString("track_id"));
        if (track == null) return Fail($"Track '{call.GetString("track_id")}' not found.");
        bool ok = this._main.PlaylistEngineForDj.SetNextTrack(track.Key);
        return ok ? Ok($"{track.Display} is next.") : Fail("Could not set next track.");
    }

    private string EnqueueTrack(DjToolCall call)
    {
        string id = call.GetString("track_id");
        string position = call.GetString("position", "next");
        TrackRef? track = this.ResolveTrack(id) ?? this.ResolveTrackByKeyOnly(id);
        if (track == null) return Fail($"Track '{id}' not found.");
        PlaylistEngine engine = this._main.PlaylistEngineForDj;
        int added = position.Equals("last", StringComparison.OrdinalIgnoreCase)
            ? engine.EnqueueLast([track.Key])
            : engine.EnqueueNext([track.Key]);
        return Ok($"Enqueued {track.Display} {position}.", Number("added", added));
    }

    private string SchedulePlay(DjToolCall call)
    {
        TrackRef? track = this.ResolveTrack(call.GetString("track_id")) ?? this.ResolveTrackByKeyOnly(call.GetString("track_id"));
        if (track == null) return Fail($"Track '{call.GetString("track_id")}' not found.");
        int delay = Math.Clamp(call.GetInt("delay_ms", 0), 0, 600000);
        string atUtc = call.GetString("at_utc");
        if (!string.IsNullOrWhiteSpace(atUtc) && DateTimeOffset.TryParse(atUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset when))
        {
            delay = (int)Math.Clamp((when - DateTimeOffset.UtcNow).TotalMilliseconds, 0, 600000);
        }
        double at = Math.Max(0, call.GetDouble("at_seconds", 0));
        this.Schedule("scheduled-play", TimeSpan.FromMilliseconds(delay), () =>
            this._main.PlaylistEngineForDj.PlayTrackNow(track.Key, at));
        return Ok($"Scheduled {track.Display} in {delay} ms at {at:F1}s.");
    }

    private async Task<string> PreloadTrackAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.ResolveTrack(call.GetString("track_id")) ?? this.ResolveTrackByKeyOnly(call.GetString("track_id"));
        if (track == null) return Fail($"Track '{call.GetString("track_id")}' not found.");
        bool ok = await this._main.PlaylistEngineForDj.PreloadTrackAsync(track.Key, ct).ConfigureAwait(false);
        return ok ? Ok($"Preloaded {track.Display}; it can now start instantly.") : Fail($"Could not preload {track.Display}.");
    }

    // ── Offline DSP ───────────────────────────────────────────────────────────
    private async Task<string> StretchTrackAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");

        double? factorArg = call.Arguments.TryGetPropertyValue("factor", out var fn) && fn != null ? call.GetDouble("factor", 0) : null;
        double? targetArg = call.Arguments.TryGetPropertyValue("target_bpm", out var tn) && tn != null ? call.GetDouble("target_bpm", 0) : null;
        double? initialArg = call.Arguments.TryGetPropertyValue("initial_bpm", out var inn) && inn != null ? call.GetDouble("initial_bpm", 0) : null;

        double initial = initialArg is > 0 ? initialArg.Value : BpmOf(audio);
        if (initial <= 0)
        {
            var bpmClock = Stopwatch.StartNew();
            initial = await Task.Run(() => BeatScanner.ScanBpmAsync(audio), ct).ConfigureAwait(false);
            bpmClock.Stop();
            this.Stations?.Add("bpm_scan", bpmClock.Elapsed.TotalMilliseconds, $"initial={initial:F2}");
            audio.ScannedBpm = (float)initial;
        }
        if (initial <= 0) return Fail("Could not determine the track's initial BPM. Supply initial_bpm.");

        double factor = factorArg is > 0
            ? factorArg.Value
            : targetArg is > 0 ? initial / targetArg.Value : 1.0;
        if (factor <= 0) return Fail("Invalid stretch factor.");
        if (factor < 0.5) factor *= 2.0;

        int chunk = Math.Clamp(call.GetInt("chunk_size", 8192), 1024, 65536);
        float overlap = (float)Math.Clamp(call.GetDouble("overlap", 0.5), 0.1, 0.95);
        bool channeled = call.GetBool("channeled", true);
        bool offload = call.GetBool("offload", false);
        // User request: V1 channel-parallel stretch runs with HALF the system threads by default.
        int defaultThreads = Math.Max(1, Environment.ProcessorCount / 2);
        int threads = call.GetInt("threads", defaultThreads);
        int? maxWorkers = threads > 0 ? Math.Clamp(threads, 1, Environment.ProcessorCount) : defaultThreads;
        int usedThreads = maxWorkers ?? defaultThreads;
        float normalize = (float)Math.Clamp(call.GetDouble("normalize", 0), 0, 1);
        bool rmsMatch = call.GetBool("rms_match", true);
        string mode = call.GetString("mode", "queue").ToLowerInvariant();
        double resultingBpm = initial / factor;

        if (mode == "queue")
        {
            var settings = new PlaylistStretchSettings(
                TargetBpm: (float)(targetArg is > 0 ? targetArg.Value : resultingBpm),
                StretchFactor: (float)factor,
                ChunkSize: chunk,
                Overlap: overlap,
                Threads: usedThreads,
                UseV2: false,
                AutoChunking: false,
                Offload: offload,
                Channeled: channeled,
                Trim: false,
                Fixed: factorArg is > 0);
            this._main.SetDjStretchOverride(track.Key, settings, (float)initial);
            return Ok($"Queued V1 stretch for {audio.Name}: factor {factor:F5}, {initial:F2} -> {resultingBpm:F2} BPM (applies at next playback).",
                new JsonObject
                {
                    ["factor"] = factor,
                    ["initial_bpm"] = initial,
                    ["resulting_bpm"] = resultingBpm,
                    ["channeled"] = channeled,
                    ["offload"] = offload,
                    ["processor"] = "V1",
                    ["channeled"] = channeled,
                    ["threads"] = usedThreads,
                    ["chunk_size"] = chunk,
                    ["overlap"] = overlap
                });
        }

        AudioObj working = audio.Clone();
        try
        {
            float preRms = rmsMatch ? PlaylistNormalizer.MeasureRms(working.Data) : 0f;
            this.Stations?.Mark("v1_stretch_start", $"factor={factor:F5}, {usedThreads} threads, channeled={channeled}");
            var stretchClock = Stopwatch.StartNew();
            await TimeStretcher.TimeStretchAllThreadsAsync(working, chunk, overlap, factor,
                keepData: false, normalize: normalize, maxWorkers: maxWorkers, progress: null,
                offload: offload, channeled: channeled).ConfigureAwait(false);
            stretchClock.Stop();
            this.Stations?.Add("v1_stretch", stretchClock.Elapsed.TotalMilliseconds,
                $"{usedThreads} threads, chunk={chunk}, overlap={overlap:F2}");
            if (rmsMatch && preRms > 0)
            {
                var rmsClock = Stopwatch.StartNew();
                PlaylistNormalizer.ApplyRmsGain(working.Data, preRms);
                rmsClock.Stop();
                this.Stations?.Add("rms_match", rmsClock.Elapsed.TotalMilliseconds);
            }
            double newBpm = working.Bpm > 0 ? working.Bpm : resultingBpm;

            if (mode == "now")
            {
                await audio.StopAsync().ConfigureAwait(false);
                audio.ReplaceWith(working);
                return Ok($"Stretched {audio.Name} in place: {newBpm:F2} BPM, factor {factor:F5} " +
                          $"(V1 channeled={channeled}, threads={usedThreads}).",
                          new JsonObject
                          {
                              ["bpm"] = newBpm,
                              ["factor"] = factor,
                              ["processor"] = "V1",
                              ["channeled"] = channeled,
                              ["threads"] = usedThreads,
                              ["chunk_size"] = chunk,
                              ["overlap"] = overlap
                          });
            }

            return Ok($"Preview stretch complete: {newBpm:F2} BPM, {working.Duration.TotalSeconds:F2}s (original untouched).", Number("bpm", newBpm));
        }
        finally
        {
            if (mode != "now") working.Dispose();
        }
    }

    /// <summary>Tag BPM first, scanned BPM second, optional runtime scan as last resort.</summary>
    private async Task<double> SourceBpmAsync(AudioObj audio, bool preferTag, bool scanFallback, CancellationToken ct)
    {
        double bpm = preferTag && audio.Bpm > 0 ? audio.Bpm : 0;
        if (bpm <= 0 && audio.ScannedBpm > 0) bpm = audio.ScannedBpm;
        if (bpm <= 0 && scanFallback)
        {
            bpm = await Task.Run(() => BeatScanner.ScanBpmAsync(audio), ct).ConfigureAwait(false);
            if (bpm > 0) audio.ScannedBpm = (float)bpm;
        }
        return bpm;
    }

    /// <summary>Persistent import/playback target BPM policy for the DJ.</summary>
    private async Task<string> SetImportTargetBpmAsync(DjToolCall call, CancellationToken ct)
    {
        float target = (float)Math.Clamp(call.GetDouble("target_bpm", 0), 20, 400);
        if (target <= 0) return Fail("set_import_target_bpm needs target_bpm 20-400.");
        int defaultThreads = Math.Max(1, Environment.ProcessorCount / 2);
        var policy = new WindowMain.DjImportTargetPolicy(
            target,
            call.GetBool("use_tag_bpm", true),
            call.GetBool("scan_fallback", true),
            Math.Clamp(call.GetInt("threads", defaultThreads), 1, Environment.ProcessorCount),
            call.GetBool("channeled", true),
            Math.Clamp(call.GetInt("chunk_size", 8192), 1024, 65536),
            (float)Math.Clamp(call.GetDouble("overlap", 0.5), 0.1, 0.95),
            call.GetBool("offload", false),
            Math.Clamp(call.GetInt("release_delay_ms", 0), 0, 600000),
            Math.Clamp(call.GetInt("release_step_ms", 0), 0, 60000),
            Math.Clamp(call.GetInt("release_offset_ms", 0), -60000, 600000));
        this._main.SetDjImportTarget(policy);

        var applied = new JsonArray();
        if (call.Arguments["apply_to"] is JsonArray targets)
        {
            foreach (JsonNode? node in targets)
            {
                string id = node?.GetValue<string>() ?? "";
                TrackRef? track = this.ResolveTrack(id);
                if (track == null) continue;
                AudioObj? audio = this.EnsureAudio(track);
                if (audio == null) continue;
                double initial = await this.SourceBpmAsync(audio, policy.PreferTagBpm, policy.ScanFallback, ct).ConfigureAwait(false);
                this._main.SetDjStretchForTrack(track.Key, policy.ToStretchSettings(),
                    initial > 0 ? (float)initial : null);
                applied.Add(new JsonObject
                {
                    ["track"] = track.Key,
                    ["initial_bpm"] = Math.Round(initial, 3),
                    ["target_bpm"] = target
                });
            }
        }
        return Ok($"Import target BPM = {target:F0}. Tag BPM {(policy.PreferTagBpm ? "preferred" : "ignored")}, " +
                  $"scanned fallback {(policy.ScanFallback ? "on" : "off")}, V1 channeled threads={policy.Threads}.",
                  new JsonObject
                  {
                      ["target_bpm"] = target,
                      ["use_tag_bpm"] = policy.PreferTagBpm,
                      ["scan_fallback"] = policy.ScanFallback,
                      ["processor"] = "V1",
                      ["channeled"] = policy.Channeled,
                      ["threads"] = policy.Threads,
                      ["chunk_size"] = policy.ChunkSize,
                      ["overlap"] = policy.Overlap,
                      ["release_delay_ms"] = policy.ReleaseDelayMs,
                      ["release_step_ms"] = policy.ReleaseStepMs,
                      ["release_offset_ms"] = policy.ReleaseOffsetMs,
                      ["applied_tracks"] = applied
                  });
    }

    /// <summary>Loads, optionally V1-stretches to the DJ target BPM, then releases playback on an exact ms timeline.</summary>
    private async Task<string> LoadAndReleaseAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");

        WindowMain.DjImportTargetPolicy? policy = this._main.GetDjImportTarget();
        double target = call.GetDouble("target_bpm", policy?.TargetBpm ?? 0);
        bool stretch = call.GetBool("stretch", policy != null && target > 0);
        double sourceBpm = 0;
        if (stretch)
        {
            if (target <= 0) return Fail("No target BPM configured. Call set_import_target_bpm first.");
            sourceBpm = await this.SourceBpmAsync(audio, policy?.PreferTagBpm ?? true,
                policy?.ScanFallback ?? true, ct).ConfigureAwait(false);
            if (sourceBpm <= 0) return Fail("Cannot determine source BPM; supply initial_bpm or enable scan_fallback.");
            double factor = sourceBpm / target;
            if (factor < 0.5) factor *= 2.0;
            var stretchArgs = new JsonObject
            {
                ["track_id"] = track.Key,
                ["factor"] = factor,
                ["mode"] = "now",
                ["threads"] = policy?.Threads ?? Math.Max(1, Environment.ProcessorCount / 2),
                ["channeled"] = policy?.Channeled ?? true,
                ["chunk_size"] = policy?.ChunkSize ?? 8192,
                ["overlap"] = policy?.Overlap ?? 0.5,
                ["offload"] = policy?.Offload ?? false
            };
            string stretched = await this.StretchTrackAsync(Call("stretch_track", stretchArgs), ct).ConfigureAwait(false);
            bool ok = false;
            try { ok = (JsonNode.Parse(stretched) as JsonObject)?["ok"]?.GetValue<bool>() ?? false; }
            catch (JsonException) { }
            if (!ok) return stretched;
        }

        if (call.GetBool("preload", true))
            await this._main.PlaylistEngineForDj.PreloadTrackAsync(track.Key, ct).ConfigureAwait(false);

        int delay = Math.Clamp(call.GetInt("release_delay_ms", policy?.ReleaseDelayMs ?? 0), 0, 600000);
        int cycles = Math.Clamp(call.GetInt("release_cycles", 0), 0, 1000);
        int step = Math.Clamp(call.GetInt("release_step_ms", policy?.ReleaseStepMs ?? 0), 0, 60000);
        int offset = Math.Clamp(call.GetInt("release_offset_ms", policy?.ReleaseOffsetMs ?? 0), -60000, 600000);
        int planned = Math.Max(0, delay + cycles * step + offset);

        this.Stations?.Mark("release_scheduled", $"+{planned}ms");
        this.Schedule("release", TimeSpan.FromMilliseconds(planned), () =>
        {
            bool started = this._main.PlaylistEngineForDj.PlayTrackNow(track.Key);
            WindowMain.DjLog($"RELEASE {track.Display}: planned={planned}ms started={started}");
            return Task.CompletedTask;
        }, ct);

        try
        {
            var report = new JsonObject
            {
                ["kind"] = "execution_report",
                ["source"] = "load_and_release",
                ["op"] = "release",
                ["track"] = track.Key,
                ["planned_in_ms"] = planned,
                ["started_in_ms"] = 0,
                ["timing_ms"] = 0,
                ["ok"] = true,
                ["result"] = $"release scheduled in {planned} ms",
                ["timings"] = this.Stations?.ToJson() ?? new JsonObject()
            };
            this.ExecutionReport?.Invoke(report.ToJsonString());
        }
        catch { }

        return Ok($"Prepared {track.Display}{(stretch ? $" ({sourceBpm:F2} -> {target:F2} BPM, V1)" : "")}; " +
                  $"release in {planned} ms (delay {delay} + {cycles}×{step} + offset {offset}).",
                  new JsonObject
                  {
                      ["track"] = track.Key,
                      ["stretched"] = stretch,
                      ["source_bpm"] = Math.Round(sourceBpm, 3),
                      ["target_bpm"] = target,
                      ["release_in_ms"] = planned,
                      ["release_delay_ms"] = delay,
                      ["release_cycles"] = cycles,
                      ["release_step_ms"] = step,
                      ["release_offset_ms"] = offset,
                      ["processor"] = "V1"
                  });
    }

    private async Task<string> PitchShiftAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        float semitones = (float)Math.Clamp(call.GetDouble("semitones", 0), -24, 24);
        bool fft = call.GetBool("use_fft_pv", true);
        AudioObj shifted = await PitchShifter.CreatePitchShiftAsync(audio, semitones, fft, null, null, ct).ConfigureAwait(false);
        if (call.GetString("mode", "now").Equals("clone", StringComparison.OrdinalIgnoreCase))
        {
            string info = $"{shifted.Duration.TotalSeconds:F1}s, {shifted.SampleRate} Hz";
            shifted.Dispose();
            return Ok($"Pitch preview (+{semitones:0.##} st): {info}. Original untouched.");
        }
        await audio.StopAsync().ConfigureAwait(false);
        audio.ReplaceWith(shifted, disposeSource: true);
        return Ok($"Pitch-shifted {audio.Name} by {semitones:+0.##;-0.##;0} semitones.");
    }

    private async Task<string> ApplyEffectAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        string effectName = call.GetString("effect");
        if (!Enum.TryParse<AudioEffectKind>(effectName, ignoreCase: true, out AudioEffectKind kind))
            return Fail($"Unknown effect '{effectName}'. Call apply_effect_parameters with a guessed name or use one of the catalog effects.");

        AudioEffectSettings settings = AudioEffectCatalog.Get(kind).CreateDefaults();
        if (call.Arguments["parameters"] is JsonObject overrides)
        {
            foreach (var kv in overrides)
            {
                double? value = TryNumber(kv.Value);
                if (value.HasValue) settings.Parameters[kv.Key] = value.Value;
            }
        }
        settings.Validate();
        AudioEffectResult result = await AudioEffectProcessor.ProcessAsync(
            audio.Data, audio.SampleRate, audio.Channels, settings, null, ct).ConfigureAwait(false);

        if (call.GetString("mode", "now").Equals("clone", StringComparison.OrdinalIgnoreCase))
        {
            return Ok($"Effect {kind} preview rendered ({result.Samples.Length} samples). Original untouched.",
                Number("samples", result.Samples.Length));
        }
        AudioEffectEditSession session = AudioEffectEditSession.Capture(audio);
        if (!session.Apply(audio, result)) return Fail("Effect result was stale; nothing was changed.");
        return Ok($"Applied {kind} to {audio.Name}.", Number("samples", result.Samples.Length));
    }

    private string EffectParameters(DjToolCall call)
    {
        string name = call.GetString("effect");
        if (!Enum.TryParse<AudioEffectKind>(name, ignoreCase: true, out AudioEffectKind kind))
            return Fail($"Unknown effect '{name}'.");
        AudioEffectDefinition definition = AudioEffectCatalog.Get(kind);
        AudioEffectSettings defaults = definition.CreateDefaults();
        var parameters = new JsonObject();
        foreach (var kv in defaults.Parameters) parameters[kv.Key] = kv.Value;
        return Ok($"{kind}: {definition.Description}", new JsonObject
        {
            ["effect"] = kind.ToString(),
            ["group"] = definition.Group,
            ["description"] = definition.Description,
            ["parameters"] = parameters
        });
    }

    private async Task<string> ScanBpmAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        int min = Math.Clamp(call.GetInt("min_bpm", 60), 20, 400);
        int max = Math.Clamp(call.GetInt("max_bpm", 200), min + 1, 400);
        double bpm = await Task.Run(() => BeatScanner.ScanBpmAsync(audio, minBpm: min, maxBpm: max), ct).ConfigureAwait(false);
        audio.ScannedBpm = (float)bpm;
        if (call.GetBool("set_as_bpm", false)) audio.Bpm = (float)bpm;
        return Ok($"Scanned BPM of {audio.Name}: {bpm:F2}.", Number("bpm", bpm));
    }

    private async Task<string> ScanKeyAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        string key = await BeatScanner_V2.ScanKeyAsync(audio).ConfigureAwait(false);
        audio.ScannedKey = key;
        if (call.GetBool("set_as_key", false)) audio.Key = key;
        return Ok($"Scanned key of {audio.Name}: {key}.", Text("key", key));
    }

    private async Task<string> NormalizeAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        float peak = (float)Math.Clamp(call.GetDouble("target_peak", 1), 0.1, 1);
        await Task.Run(() => AudioAmplitudeProcessor.NormalizeAsync(audio, peak, Math.Max(1, Environment.ProcessorCount / 2)), ct).ConfigureAwait(false);
        return Ok($"Normalized {audio.Name} to {peak:F2} peak.");
    }

    private async Task<string> FadeAsync(DjToolCall call, CancellationToken ct)
    {
        TrackRef? track = this.RequireTrack(call.GetString("track_id"), out string error);
        if (track == null) return Fail(error);
        AudioObj? audio = this.EnsureAudio(track);
        if (audio == null) return Fail($"No audio for {track.Display}.");
        string direction = call.GetString("direction", "in");
        double seconds = Math.Clamp(call.GetDouble("seconds", 1), 0.05, 60);
        long frames = (long)(seconds * Math.Max(1, audio.SampleRate));
        long channels = Math.Max(1, audio.Channels);
        long oldStart = audio.SelectionStart;
        long oldEnd = audio.SelectionEnd;
        try
        {
            audio.SelectionStart = 0;
            audio.SelectionEnd = direction.Equals("out", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(0, audio.Data.LongLength - frames * channels)
                : frames * channels;
            if (direction.Equals("out", StringComparison.OrdinalIgnoreCase))
                await AudioFadeProcessor.FadeOutAsync(audio, 0f).ConfigureAwait(false);
            else
                await AudioFadeProcessor.FadeInAsync(audio, 0f).ConfigureAwait(false);
            return Ok($"Applied {direction} fade of {seconds:F2}s to {audio.Name}.");
        }
        finally
        {
            audio.SelectionStart = oldStart;
            audio.SelectionEnd = oldEnd;
        }
    }

    private void Schedule(string name, TimeSpan delay, Action action) =>
        this.Schedule(name, delay, () => { action(); return Task.CompletedTask; });

    private void Schedule(string name, TimeSpan delay, Func<Task> action) =>
        this.Schedule(name, delay, action, CancellationToken.None);

    private void Schedule(string name, TimeSpan delay, Func<Task> action, CancellationToken externalToken)
    {
        string jobId = $"{name}-{Guid.NewGuid():N}";
        CancellationTokenSource cts = externalToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalToken)
            : new CancellationTokenSource();
        this._timedJobs[jobId] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                cts.Token.ThrowIfCancellationRequested();
                await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                WindowMain.DjLog($"Timed job {name} failed: {ex.Message}");
            }
            finally
            {
                lock (this._timedJobs) this._timedJobs.Remove(jobId);
                cts.Dispose();
            }
        });
    }

    public void Dispose()
    {
        if (this._disposed) return;
        this._disposed = true;
        foreach (CancellationTokenSource cts in this._timedJobs.Values) { try { cts.Cancel(); } catch { } }
        this._timedJobs.Clear();
        foreach (AudioObj audio in this._loaded.Values) { try { audio.Dispose(); } catch { } }
        this._loaded.Clear();
        this._voice.Dispose();
    }
}
