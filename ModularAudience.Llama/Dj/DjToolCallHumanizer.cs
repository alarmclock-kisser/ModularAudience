using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// Turns a raw DJ tool call into ONE exact, human-readable English line for SYS: chat output.
/// Especially important for short protocol codes (q, v, ts, itb, rel, pv) and for telling
/// varispeed apart from V1 time stretch.
/// </summary>
public static class DjToolCallHumanizer
{
    public static string Describe(DjToolCall call)
    {
        string canonical = DjToolCatalog.Resolve(call.Name);
        string description = canonical.Equals("q", StringComparison.OrdinalIgnoreCase)
            ? DescribeQ(call)
            : DescribeDirect(canonical, call);
        return OneLine(description);
    }

    private static string DescribeQ(DjToolCall call)
    {
        string seq = call.GetString("seq", "").Trim();
        if (seq == "?" || seq.Equals("help", StringComparison.OrdinalIgnoreCase))
            return "request the full compact q command grammar";
        if (seq.Length == 0) return "queue an empty compact command sequence";

        (List<DjCompactOp> ops, List<string> errors) = DjCompactCommandParser.Parse(seq);
        int at = call.GetInt("at_ms", 0);
        bool parallel = call.GetBool("parallel", true);
        var sb = new StringBuilder();
        sb.Append($"queue {ops.Count} compact op(s) from now +{at}ms in ")
          .Append(parallel ? "parallel" : "sequence");
        if (at > 0) sb.Append(" timeline");
        sb.Append(": ");
        sb.Append(string.Join(" | ", ops.Select(DescribeOp)));
        sb.Append(" [dispatch only; each op's exact ms arrives in execution_report]");
        if (errors.Count > 0) sb.Append(" [parse error: ").Append(OneLine(errors[0])).Append(']');
        if (ops.Count == 0 && errors.Count == 0) sb.Append(OneLine(seq));
        return sb.ToString();
    }

    private static string DescribeOp(DjCompactOp op)
    {
        string t = string.IsNullOrEmpty(op.Track) ? "-" : op.Track;
        string delay = op.DelayMs > 0 ? $"+{op.DelayMs}ms " : "";
        string num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        return op.Kind switch
        {
            DjCompactOpKind.Hold => $"{delay}hold {t} paused for {num(op.Value2)}ms then resumed",
            DjCompactOpKind.Pause => $"{delay}pause {t} immediately",
            DjCompactOpKind.Resume => $"{delay}resume {t} immediately",
            DjCompactOpKind.Stop => $"{delay}stop {t}",
            DjCompactOpKind.Play => $"{delay}play {t}" + (op.Value1 > 0 ? $" at {num(op.Value1)}s" : " now"),
            DjCompactOpKind.SchedulePlay => $"{delay}schedule play {t}" + (op.Value1 > 0 ? $" at {num(op.Value1)}s" : ""),
            DjCompactOpKind.Nudge => $"{delay}nudge {t} by {num(op.Value1)}% for {num(op.Value2)}ms",
            DjCompactOpKind.Varispeed => $"{delay}VARISPEED {t} to {num(op.Value1)}x sample-rate (pitch changes)" +
                                         (op.Value2 > 0 ? $", held {num(op.Value2)}ms" : ""),
            DjCompactOpKind.Volume => $"{delay}set {t} volume to {num(op.Value1)}" +
                                      (op.Value2 > 0 ? $" with {num(op.Value2)}ms fade" : ""),
            DjCompactOpKind.Seek => $"{delay}seek {t} to {num(op.Value1)} {op.Text}",
            DjCompactOpKind.Sync => $"{delay}sync master {t} to [{string.Join(",", op.TargetList)}] " +
                                    $"using {op.Text} over {num(op.Value1)}ms",
            DjCompactOpKind.Next => $"{delay}set {t} as next track",
            DjCompactOpKind.Preload => $"{delay}preload {t} into cache",
            DjCompactOpKind.Reorder => $"{delay}reorder queue as [{string.Join(",", op.TargetList)}]",
            DjCompactOpKind.Crossfade => $"{delay}set crossfade to {num(op.Value1)}s",
            DjCompactOpKind.Countdown => $"{delay}{(op.Value1 > 0 ? "enable" : "disable")} countdown before playback",
            DjCompactOpKind.Comment => $"{delay}comment to user: \"{op.Text}\"",
            DjCompactOpKind.State => $"{delay}read playback/transport state",
            DjCompactOpKind.List => $"{delay}list playlist tracks with tN refs",
            DjCompactOpKind.Wait => $"{delay}wait {num(op.Value1)}ms on the shared timeline",
            DjCompactOpKind.Listen => $"{delay}send a short WAV window of {t}" +
                                      (op.Value1 >= 0 ? $" from {num(op.Value1)}s" : " from current position") +
                                      $" for {num(op.Value2)}s at {num(op.Value3)}Hz {(op.Value4 > 0 ? "mono" : "stereo")}; ask: \"{op.Text}\"",
            DjCompactOpKind.Speak => $"{delay}speak aloud via VocalSynth: \"{op.Text}\" " +
                                     (op.TargetList.Count > 0 ? $"[{string.Join(",", op.TargetList)}]" : "[defaults]"),
            DjCompactOpKind.Preview => $"{delay}request audio feedback on last {op.Track}" +
                                       (op.Value1 > 0 ? $" window {num(op.Value1)}s" : "") +
                                       (op.Value2 > 0 ? $" at {num(op.Value2)}Hz" : "") +
                                       $" ({(op.Value4 > 0 ? "mono" : "stereo")}); ask: \"{op.Text}\"",
            DjCompactOpKind.Stretch => $"{delay}V1 TIME-STRETCH {t} " +
                                       (op.Value2 > 0 ? $"to {num(op.Value2)} BPM" : $"by factor {num(op.Value1)}") +
                                       " (no pitch change, channeled, half threads)" +
                                       (op.TargetList.Count > 0 ? $" [{string.Join(",", op.TargetList)}]" : "") +
                                       $", mode {op.Text}",
            DjCompactOpKind.ImportTarget => $"{delay}set persistent import target BPM {num(op.Value1)} " +
                                            $"[{(op.TargetList.Count > 0 ? string.Join(",", op.TargetList) : "tag first, scanned fallback, half threads")}]",
            DjCompactOpKind.Release => $"{delay}preload {t}, V1 stretch to configured target, then release playback " +
                                       $"in {num(op.Value1 + op.Value2 * op.Value3 + op.Value4)}ms " +
                                       $"= {num(op.Value1)}ms delay + {num(op.Value2)}×{num(op.Value3)}ms + {num(op.Value4)}ms offset",
            _ => $"{delay}{op.Kind}"
        };
    }

    private static string DescribeDirect(string name, DjToolCall call)
    {
        string track = call.GetString("track_id", call.GetString("track", "-"));
        string num(double v, string unit = "") => v.ToString("0.###", CultureInfo.InvariantCulture) + unit;
        return name switch
        {
            "q" => DescribeQ(call),
            "mcp" => $"MCP {call.GetString("op", "list")}" +
                     (string.IsNullOrEmpty(call.GetString("name")) ? "" : $" on '{call.GetString("name")}'") +
                     (call.GetString("filter").Length > 0 ? $" filtered by '{call.GetString("filter")}'" : ""),
            "agent_feedback" => $"log {call.GetString("kind", "report")} feedback for Copilot review: \"{call.GetString("message")}\"" +
                                (call.GetString("tool").Length > 0 ? $" (tool {call.GetString("tool")})" : ""),
            "help" or "describe_tool" => $"request documentation for '{call.GetString("what", call.GetString("tool_name", "q"))}'",
            "comment" => $"write chat comment: \"{call.GetString("text")}\"",
            "speak" => $"speak aloud via VocalSynth: \"{call.GetString("text")}\" " +
                       $"(voice {call.GetString("voice_name", "Adult Female")}, speed {num(call.GetDouble("speed", 1))}, " +
                       $"{num(call.GetInt("sample_rate", 44100))}Hz, {call.GetInt("channels", 1)}ch)",
            "preview_voice" => call.GetString("text").Length > 0
                ? $"render proposed voice line \"{call.GetString("text")}\" for self-feedback without playing it"
                : "send the last rendered voice line back for self-feedback",
            "preview_last" => $"send cached last {call.GetString("source", "auto")} audio preview back for self-feedback",
            "preview_mix" => $"capture {num(call.GetDouble("duration_seconds", 6), "s")} of the current mix for self-feedback",
            "show_callbar" => $"show callbar prompt \"{call.GetString("prompt")}\" with up to 6 choices",
            "get_playback_state" => "read transport state, position, BPM, syncers, crossfade and countdown",
            "list_playlist_tracks" => "list queued tracks with tN refs, ids, names, BPM/key and playing state",
            "get_track_info" or "get_track_analysis" => $"read detailed BPM/key/level info for {track}",
            "get_active_decks" => "list active playing/paused decks with rates and volumes",
            "get_sync_status" => "read nudging/pausing syncer states and controlled tracks",
            "listen_to_track" => $"send WAV window of {track} ({num(call.GetDouble("duration_seconds", 10), "s")} from " +
                                 $"{num(call.GetDouble("start_seconds", -1), "s")}, {num(call.GetDouble("sample_rate", 22150))}Hz, " +
                                 $"{(call.GetBool("mono", true) ? "mono" : "stereo")}) to audio model; ask: \"{call.GetString("question")}\"",
            "listen_to_mix" => $"send {num(call.GetDouble("duration_seconds", 8), "s")} live mix window to audio model; ask: \"{call.GetString("question")}\"",
            "analyze_track_elements" => $"ask audio model which elements are in {track}'s short window",
            "assess_harmonic_compatibility" => $"ask audio model whether {call.GetString("track_a")} and {call.GetString("track_b")} are harmonically compatible",
            "evaluate_ensemble_sync" => "ask audio model whether kicks/transients in the current mix are aligned, with ms offset",
            "suggest_mix_in_point" => $"ask audio model for mix-in second of {call.GetString("upcoming_track")} against {call.GetString("target_track")}",
            "generate_break_pattern" => $"ask audio model for a {call.GetInt("steps", 16)}-step hit grid from {track}",
            "play_track" => $"play {track}" + (call.GetDouble("at_seconds", 0) > 0 ? $" at {num(call.GetDouble("at_seconds"))}s" : " now"),
            "pause_track" => $"pause {track} immediately",
            "resume_track" => $"resume {track} immediately",
            "stop_track" => $"stop {track}",
            "toggle_track_pause" => $"toggle pause state of {track}",
            "seek_track" => $"seek {track} to {num(call.GetDouble("position"))} {call.GetString("unit", "seconds")}",
            "set_track_volume" => $"set {track} volume to {num(call.GetDouble("volume"))} with {num(call.GetDouble("fade_ms"))}ms fade",
            "set_loop" => $"set loop on {track}: {call.GetString("enabled", "on")}",
            "nudge_track" => $"nudge {track} by {num(call.GetDouble("percent"))}% for {num(call.GetDouble("duration_ms"))}ms",
            "varispeed_track" => $"VARISPEED {track} to {num(call.GetDouble("speed_factor", 1))}x sample-rate (pitch changes)" +
                                 (call.GetInt("hold_ms", 0) > 0 ? $", held {num(call.GetInt("hold_ms"))}ms" : "") +
                                 (call.GetInt("ramp_ms", 0) > 0 ? $", ramp {num(call.GetInt("ramp_ms"))}ms" : ""),
            "sync_tracks" => $"sync master {call.GetString("master_track_id")} to targets with mode {call.GetString("mode", "nudge")} over {num(call.GetDouble("duration_ms", 4000))}ms",
            "set_syncer" => $"set {call.GetString("mode", "nudge")} syncer to {call.GetString("enabled", "on")}",
            "set_crossfade" => $"set crossfade duration to {num(call.GetDouble("seconds"))}s",
            "set_countdown" => $"set pre-play countdown to {call.GetString("enabled", "on")}",
            "reorder_queue" => "replace queue order with the supplied track ids",
            "set_next_track" => $"set {track} as the next track",
            "enqueue_track" => $"append {track} to the queue",
            "schedule_play" => $"schedule playback of {track} in {num(call.GetDouble("delay_ms"))}ms or at {call.GetString("at_utc", "the requested time")}",
            "preload_track" => $"preload {track} into the playlist cache for instant start",
            "stretch_track" => $"V1 TIME-STRETCH {track} " +
                               (call.GetString("target_bpm").Length > 0 ? $"to {num(call.GetDouble("target_bpm"))} BPM" : $"by factor {num(call.GetDouble("factor"))}") +
                               " (no pitch change, channeled, half threads)" +
                               $", mode {call.GetString("mode", "queue")}",
            "set_import_target_bpm" => $"set import target BPM {num(call.GetDouble("target_bpm"))}; " +
                                       $"tag preferred={call.GetBool("use_tag_bpm", true)}, scanned fallback={call.GetBool("scan_fallback", true)}, " +
                                       $"V1 channeled threads={call.GetInt("threads", Math.Max(1, Environment.ProcessorCount / 2))}; " +
                                       $"release defaults {num(call.GetInt("release_delay_ms"))}/{num(call.GetInt("release_step_ms"))}/{num(call.GetInt("release_offset_ms"))}ms",
            "load_and_release" => $"preload {track}, V1 TIME-STRETCH to {num(call.GetDouble("target_bpm"))} BPM, then release playback after " +
                                  $"{num(call.GetInt("release_delay_ms") + call.GetInt("release_cycles") * call.GetInt("release_step_ms") + call.GetInt("release_offset_ms"))}ms",
            "pitch_shift_track" => $"FFT pitch-shift {track} by {num(call.GetDouble("semitones"))} semitones without changing duration",
            "apply_effect" => $"apply DSP effect {call.GetString("effect")} to {track}",
            "apply_effect_parameters" => $"describe parameters of DSP effect {call.GetString("effect")}",
            "scan_bpm" => $"scan BPM of {track} ({num(call.GetInt("min_bpm", 60))}-{num(call.GetInt("max_bpm", 200))})",
            "scan_key" => $"scan musical key of {track}",
            "normalize_track" => $"normalize loudness of {track}",
            "fade_track" => $"fade {track} over {num(call.GetDouble("duration_seconds"))}s",
            _ => $"{name} on {track}"
        };
    }

    private static string OneLine(string value)
    {
        string s = value.Replace("\r", " ").Replace("\n", " ");
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ");
        s = s.Trim();
        return s.Length > 420 ? s[..420] + "…" : s;
    }
}
