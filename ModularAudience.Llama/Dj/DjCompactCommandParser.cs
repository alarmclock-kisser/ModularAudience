using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ModularAudience.Llama.Dj;

/// <summary>Kinds of operations understood by the compact DJ command language.</summary>
public enum DjCompactOpKind
{
    Hold,
    Pause,
    Resume,
    Stop,
    Play,
    SchedulePlay,
    Nudge,
    Varispeed,
    Volume,
    Seek,
    Sync,
    Next,
    Reorder,
    Preload,
    Crossfade,
    Countdown,
    Comment,
    State,
    List,
    Wait,
    Listen,
    Speak,
    Preview,
    Stretch,
    ImportTarget,
    Release
}

/// <summary>One parsed compact command. Values are op-specific: hold=ms, nudge=percent/ms, etc.</summary>
public sealed record DjCompactOp(
    DjCompactOpKind Kind,
    string Track = "",
    double Value1 = 0,
    double Value2 = 0,
    double Value3 = 0,
    /// <summary>Op-specific: Listen uses 1 = mono, 0 = stereo.</summary>
    double Value4 = 0,
    string Text = "",
    IReadOnlyList<string>? Targets = null,
    int DelayMs = 0,
    string Raw = "")
{
    public IReadOnlyList<string> TargetList => this.Targets ?? Array.Empty<string>();
}

/// <summary>
/// Tolerant parser for short model output such as
/// <c>h t1 40; h t2 70; h t3 10</c> or <c>t1:40 t2:70 t3:10</c>.
/// No punctuation, quotes or unit suffixes are required.
/// </summary>
public static class DjCompactCommandParser
{
    private static readonly Regex PairRegex = new(
        @"^(?<track>[^\s:;,]+)\s*[:=]\s*(?<value>[-+]?\d+(?:[.,]\d+)?)\s*(?<unit>ms|s|%)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (List<DjCompactOp> Ops, List<string> Errors) Parse(string? sequence)
    {
        var ops = new List<DjCompactOp>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(sequence)) return (ops, errors);

        foreach (string rawSegment in sequence.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string segment = Clean(rawSegment);
            if (segment.Length == 0) continue;

            if (TryParseShorthandPairs(segment, out var pairs))
            {
                foreach (DjCompactOp pair in pairs) ops.Add(pair);
                continue;
            }

            if (!ParseSegment(segment, ops, errors)) continue;
        }

        return (ops, errors);
    }

    private static string Clean(string segment)
    {
        string s = segment.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal)) s = s[3..];
        if (s.EndsWith("```", StringComparison.Ordinal)) s = s[..^3];
        s = s.Trim().TrimStart('-', '*', '>', '`').Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            s = s[1..^1].Trim();
        return s;
    }

    private static bool TryParseShorthandPairs(string segment, out List<DjCompactOp> ops)
    {
        ops = [];
        string[] tokens = Tokenize(segment).ToArray();
        if (tokens.Length == 0) return false;

        foreach (string token in tokens)
        {
            Match match = PairRegex.Match(token);
            if (!match.Success) { ops.Clear(); return false; }
            if (!TryMs(match.Groups["value"].Value, match.Groups["unit"].Value, out int ms)) { ops.Clear(); return false; }
            ops.Add(new DjCompactOp(DjCompactOpKind.Hold, match.Groups["track"].Value, Value2: ms, Raw: token));
        }
        return ops.Count > 0;
    }

    private static bool ParseSegment(string segment, List<DjCompactOp> ops, List<string> errors)
    {
        List<string> tokens = Tokenize(segment);
        if (tokens.Count == 0) return true;

        int i = 0;
        int explicitDelay = 0;
        while (i < tokens.Count && IsOffset(tokens[i], out int offset))
        {
            explicitDelay += offset;
            i++;
        }
        if (i >= tokens.Count) return true;

        string code = tokens[i++].Trim().ToLowerInvariant();
        DjCompactOpKind? kind = MapOp(code);
        if (kind == null)
        {
            errors.Add($"Unknown compact op '{code}' in '{segment}'.");
            return false;
        }

        switch (kind.Value)
        {
            case DjCompactOpKind.Wait:
            {
                if (!TryMs(Next(tokens, ref i), "", out int ms))
                {
                    errors.Add($"wait needs milliseconds: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Wait, Value1: ms, DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Hold:
            {
                bool added = false;
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    Match pair = PairRegex.Match(token);
                    if (pair.Success)
                    {
                        if (!TryMs(pair.Groups["value"].Value, pair.Groups["unit"].Value, out int pairMs))
                        {
                            errors.Add($"Invalid hold time in '{segment}'.");
                            continue;
                        }
                        ops.Add(new DjCompactOp(DjCompactOpKind.Hold, pair.Groups["track"].Value,
                            Value2: pairMs, DelayMs: explicitDelay, Raw: token));
                        added = true;
                        continue;
                    }

                    string? next = Next(tokens, ref i);
                    if (next == null || !TryMs(next, "", out int ms))
                    {
                        errors.Add($"hold needs TRACK MS: '{segment}'.");
                        break;
                    }
                    ops.Add(new DjCompactOp(DjCompactOpKind.Hold, token, Value2: ms,
                        DelayMs: explicitDelay, Raw: segment));
                    added = true;
                }
                return added || errors.Count > 0;
            }

            case DjCompactOpKind.Pause:
            case DjCompactOpKind.Resume:
            case DjCompactOpKind.Stop:
            case DjCompactOpKind.Next:
            case DjCompactOpKind.Preload:
            case DjCompactOpKind.State:
            case DjCompactOpKind.List:
            {
                string? track = Next(tokens, ref i);
                if (track == null && kind is DjCompactOpKind.State or DjCompactOpKind.List) track = "";
                if (track == null)
                {
                    errors.Add($"{code} needs a track id: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(kind.Value, track, DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Play:
            case DjCompactOpKind.SchedulePlay:
            {
                string? track = Next(tokens, ref i);
                if (track == null)
                {
                    errors.Add($"{code} needs a track id: '{segment}'.");
                    return false;
                }
                double atSeconds = 0;
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    if (IsOffset(token, out int offset)) explicitDelay += offset;
                    else if (token.StartsWith('@') && TryNumber(token[1..], out double at)) atSeconds = Math.Max(0, at);
                    else if (kind.Value == DjCompactOpKind.SchedulePlay && TryMs(token, "", out int ms)) explicitDelay += ms;
                    else errors.Add($"Ignored '{token}' in '{segment}'.");
                }
                ops.Add(new DjCompactOp(kind.Value, track, Value1: atSeconds,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Nudge:
            {
                string? track = Next(tokens, ref i);
                string? pct = Next(tokens, ref i);
                string? duration = Next(tokens, ref i);
                if (track == null || pct == null || !TryNumber(pct.TrimEnd('%'), out double percent))
                {
                    errors.Add($"nudge needs TRACK PERCENT [MS]: '{segment}'.");
                    return false;
                }
                TryMs(duration ?? "250", "", out int ms);
                ops.Add(new DjCompactOp(DjCompactOpKind.Nudge, track, percent, ms,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Varispeed:
            {
                string? track = Next(tokens, ref i);
                string? factor = Next(tokens, ref i);
                string? hold = Next(tokens, ref i);
                if (track == null || factor == null || !TryNumber(factor, out double speed))
                {
                    errors.Add($"speed needs TRACK FACTOR [HOLD_MS]: '{segment}'.");
                    return false;
                }
                TryMs(hold ?? "0", "", out int holdMs);
                ops.Add(new DjCompactOp(DjCompactOpKind.Varispeed, track, speed, holdMs,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Volume:
            {
                string? track = Next(tokens, ref i);
                string? value = Next(tokens, ref i);
                string? fade = Next(tokens, ref i);
                if (track == null || value == null || !TryNumber(value.TrimEnd('%'), out double volume))
                {
                    errors.Add($"vol needs TRACK 0..1 [FADE_MS]: '{segment}'.");
                    return false;
                }
                if (volume > 1) volume /= 100.0;
                TryMs(fade ?? "0", "", out int fadeMs);
                ops.Add(new DjCompactOp(DjCompactOpKind.Volume, track, volume, fadeMs,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Seek:
            {
                string? track = Next(tokens, ref i);
                string? position = Next(tokens, ref i);
                bool beats = position != null && position.EndsWith("b", StringComparison.OrdinalIgnoreCase);
                if (track == null || position == null || !TryNumber(beats ? position[..^1] : position, out double value))
                {
                    errors.Add($"seek needs TRACK SEC|4b: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Seek, track, value, Text: beats ? "beats" : "seconds",
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Sync:
            {
                string? master = Next(tokens, ref i);
                if (master == null)
                {
                    errors.Add($"sync needs MASTER TARGETS: '{segment}'.");
                    return false;
                }
                var targets = new List<string>();
                string mode = "nudge";
                int duration = 4000;
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    if (token.Equals("nudge", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("pausing", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("both", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = token.ToLowerInvariant();
                    }
                    else if (TryMs(token, "", out int ms)) duration = ms;
                    else targets.AddRange(token.Split(',', StringSplitOptions.RemoveEmptyEntries));
                }
                if (targets.Count == 0)
                {
                    errors.Add($"sync needs at least one target: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Sync, master, duration, Text: mode,
                    Targets: targets, DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Reorder:
            {
                var ids = new List<string>();
                while (i < tokens.Count)
                {
                    foreach (string part in tokens[i++].Split(',', StringSplitOptions.RemoveEmptyEntries)) ids.Add(part);
                }
                if (ids.Count == 0)
                {
                    errors.Add($"ord needs track ids: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Reorder, Targets: ids,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Crossfade:
            {
                string? value = Next(tokens, ref i);
                if (value == null || !TryNumber(value, out double seconds))
                {
                    errors.Add($"x needs seconds: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Crossfade, Value1: seconds,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Countdown:
            {
                string? value = Next(tokens, ref i);
                bool enabled = value is not null &&
                    (value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("1", StringComparison.Ordinal));
                ops.Add(new DjCompactOp(DjCompactOpKind.Countdown, Value1: enabled ? 1 : 0,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Comment:
            {
                string text = string.Join(" ", tokens.Skip(i)).Trim().Trim('"', '\'');
                if (text.Length == 0)
                {
                    errors.Add($"c needs text: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Comment, Text: text,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Listen:
            {
                string? track = Next(tokens, ref i);
                if (track == null)
                {
                    errors.Add($"au needs a track: '{segment}'.");
                    return false;
                }
                double start = -1, duration = 10, rate = 0;
                bool mono = true;
                bool durationSeen = false;
                var question = new List<string>();
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    if (token.StartsWith('@') && TryNumber(token[1..], out double at))
                    {
                        start = Math.Max(0, at);
                    }
                    else if (token.Equals("mono", StringComparison.OrdinalIgnoreCase)) mono = true;
                    else if (token.Equals("stereo", StringComparison.OrdinalIgnoreCase)) mono = false;
                    else if (TryNumber(token, out double value))
                    {
                        if (!durationSeen && value < 60) { duration = Math.Clamp(value, 2, 30); durationSeen = true; }
                        else if (value >= 8000 && value <= 48000) rate = value;
                        else question.Add(token);
                    }
                    else question.Add(token);
                }
                if (question.Count == 0)
                {
                    errors.Add($"au needs a question: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Listen, track, start, duration, rate,
                    Value4: mono ? 1 : 0, Text: string.Join(" ", question),
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Speak:
            {
                var words = new List<string>();
                var options = new List<string>();
                bool optionsStarted = false;
                foreach (string token in tokens.Skip(i))
                {
                    if (!optionsStarted && token.Contains('=')) optionsStarted = true;
                    (optionsStarted ? options : words).Add(token);
                }
                string text = string.Join(" ", words).Trim().Trim('"', '\'');
                if (text.Length == 0)
                {
                    errors.Add($"vo needs text: '{segment}'.");
                    return false;
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Speak, Text: text, Targets: options,
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Preview:
            {
                string source = "last";
                double seconds = 0, rate = 0;
                bool mono = true;
                bool durationSeen = false;
                var question = new List<string>();
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    if (source == "last" && (token.Equals("last", StringComparison.OrdinalIgnoreCase) ||
                                             token.Equals("voice", StringComparison.OrdinalIgnoreCase) ||
                                             token.Equals("mix", StringComparison.OrdinalIgnoreCase)))
                    {
                        source = token.ToLowerInvariant();
                    }
                    else if (token.Equals("mono", StringComparison.OrdinalIgnoreCase)) mono = true;
                    else if (token.Equals("stereo", StringComparison.OrdinalIgnoreCase)) mono = false;
                    else if (TryNumber(token, out double value))
                    {
                        if (value >= 8000 && value <= 48000) rate = value;
                        else if (!durationSeen && value < 60) { seconds = Math.Clamp(value, 2, 12); durationSeen = true; }
                        else question.Add(token);
                    }
                    else question.Add(token);
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Preview, source, seconds, rate,
                    Value4: mono ? 1 : 0, Text: string.Join(" ", question),
                    DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Stretch:
            {
                string? track = Next(tokens, ref i);
                if (track == null)
                {
                    errors.Add($"ts needs a track: '{segment}'.");
                    return false;
                }
                double factor = 0, targetBpm = 0, fromBpm = 0;
                bool targetMode = false, fromSeen = false;
                string mode = "queue";
                var options = new List<string>();
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    if (token.Equals("bpm", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("target", StringComparison.OrdinalIgnoreCase)) { targetMode = true; continue; }
                    if (token.Equals("from", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i < tokens.Count && TryNumber(tokens[i++], out double from)) { fromBpm = from; fromSeen = true; }
                        continue;
                    }
                    if (token.Equals("now", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("queue", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("preview", StringComparison.OrdinalIgnoreCase)) { mode = token.ToLowerInvariant(); continue; }
                    if (token.Equals("offload", StringComparison.OrdinalIgnoreCase)) { options.Add("offload=1"); continue; }
                    if (token.Equals("plain", StringComparison.OrdinalIgnoreCase)) { options.Add("channeled=0"); continue; }
                    string lower = token.ToLowerInvariant();
                    bool namedOption = lower is "threads" or "th" or "chunk" or "chunk_size" or "overlap" or
                                       "channeled" or "normalize" or "rms" or "rms_match";
                    if (namedOption)
                    {
                        string optionText = "1";
                        if (i < tokens.Count && TryNumber(tokens[i], out double optionValue)) optionText = tokens[i++];
                        else if (i < tokens.Count && tokens[i] is "on" or "off" or "true" or "false" or "1" or "0") optionText = tokens[i++];
                        options.Add(lower + "=" + optionText);
                        continue;
                    }
                    if (TryNumber(token, out double value))
                    {
                        if (targetMode && targetBpm == 0) targetBpm = value;
                        else if (factor == 0) factor = value;
                        else options.Add("threads=" + (int)value);
                        continue;
                    }
                    options.Add(token);
                }
                if (factor == 0 && targetBpm == 0)
                {
                    errors.Add($"ts needs a factor or bpm TARGET: '{segment}'.");
                    return false;
                }
                if (fromSeen) options.Add("from=" + fromBpm.ToString(CultureInfo.InvariantCulture));
                ops.Add(new DjCompactOp(DjCompactOpKind.Stretch, track, factor, targetBpm,
                    Text: mode, Targets: options, DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.ImportTarget:
            {
                string? target = Next(tokens, ref i);
                if (target == null || !TryNumber(target, out double bpm))
                {
                    errors.Add($"itb needs a target BPM: '{segment}'.");
                    return false;
                }
                var options = new List<string>();
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    string lower = token.ToLowerInvariant();
                    if (lower is "tag" or "notag" or "scan" or "noscan" or "offload")
                    {
                        options.Add(lower);
                        continue;
                    }
                    if (lower is "threads" or "th" or "chunk" or "chunk_size" or "overlap" or
                        "delay" or "delay_ms" or "step" or "step_ms" or "offset" or "offset_ms")
                    {
                        string optionText = "1";
                        if (i < tokens.Count && TryNumber(tokens[i], out _)) optionText = tokens[i++];
                        options.Add(lower + "=" + optionText);
                        continue;
                    }
                    options.Add(token);
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.ImportTarget, Value1: bpm,
                    Targets: options, DelayMs: explicitDelay, Raw: segment));
                return true;
            }

            case DjCompactOpKind.Release:
            {
                string? track = Next(tokens, ref i);
                if (track == null)
                {
                    errors.Add($"rel needs a track: '{segment}'.");
                    return false;
                }
                double delay = 0, cycles = 0, step = 0, offset = 0;
                var options = new List<string>();
                int numbers = 0;
                while (i < tokens.Count)
                {
                    string token = tokens[i++];
                    if (TryMs(token, "", out int ms))
                    {
                        if (numbers == 0) delay = ms;
                        else if (numbers == 1) cycles = ms;
                        else if (numbers == 2) step = ms;
                        else offset = ms;
                        numbers++;
                    }
                    else options.Add(token.ToLowerInvariant());
                }
                ops.Add(new DjCompactOp(DjCompactOpKind.Release, track, delay, cycles, step,
                    Value4: offset, Targets: options, DelayMs: explicitDelay, Raw: segment));
                return true;
            }
        }

        errors.Add($"Compact op '{code}' is not implemented.");
        return false;
    }

    private static DjCompactOpKind? MapOp(string code) => code switch
    {
        "h" or "hold" or "cut" or "pausehold" => DjCompactOpKind.Hold,
        "p" or "pause" => DjCompactOpKind.Pause,
        "r" or "resume" or "go" or "unpause" => DjCompactOpKind.Resume,
        "st" or "stop" => DjCompactOpKind.Stop,
        "pl" or "play" or "start" => DjCompactOpKind.Play,
        "sp" or "sched" or "schedule" => DjCompactOpKind.SchedulePlay,
        "n" or "nudge" => DjCompactOpKind.Nudge,
        "v" or "speed" or "varispeed" => DjCompactOpKind.Varispeed,
        "vol" or "volume" => DjCompactOpKind.Volume,
        "seek" or "jump" => DjCompactOpKind.Seek,
        "sy" or "sync" => DjCompactOpKind.Sync,
        "next" or "nx" => DjCompactOpKind.Next,
        "ord" or "order" or "reorder" => DjCompactOpKind.Reorder,
        "pre" or "preload" => DjCompactOpKind.Preload,
        "x" or "xfade" or "crossfade" => DjCompactOpKind.Crossfade,
        "cd" or "countdown" => DjCompactOpKind.Countdown,
        "c" or "comment" or "say" => DjCompactOpKind.Comment,
        "s" or "state" or "status" => DjCompactOpKind.State,
        "l" or "list" => DjCompactOpKind.List,
        "w" or "wait" => DjCompactOpKind.Wait,
        "au" or "audio" or "listen" or "hear" => DjCompactOpKind.Listen,
        "vo" or "voice" or "speak" or "vocal" => DjCompactOpKind.Speak,
        "pv" or "preview" or "fb" or "feedback" => DjCompactOpKind.Preview,
        "ts" or "stretch" or "timestretch" or "time" => DjCompactOpKind.Stretch,
        "itb" or "importbpm" or "targetbpm" => DjCompactOpKind.ImportTarget,
        "rel" or "release" => DjCompactOpKind.Release,
        _ => null
    };

    private static bool IsOffset(string token, out int ms)
    {
        ms = 0;
        if (!(token.StartsWith('+') || token.StartsWith("@+", StringComparison.Ordinal))) return false;
        string value = token.TrimStart('@', '+');
        return TryMs(value, "", out ms);
    }

    private static string? Next(List<string> tokens, ref int i) => i < tokens.Count ? tokens[i++] : null;

    private static bool TryNumber(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().Replace(',', '.');
        if (s.EndsWith('%')) s = s[..^1];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryMs(string? raw, string unit, out int ms)
    {
        ms = 0;
        if (!TryNumber(raw, out double value)) return false;
        string u = string.IsNullOrEmpty(unit) ? "" : unit.Trim().ToLowerInvariant();
        if (u == "s" || (string.IsNullOrEmpty(u) && Math.Abs(value) < 1000 && raw != null && raw.Contains('.')))
            value *= 1000;
        ms = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return true;
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        foreach (char c in text)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
                continue;
            }
            if (c is '\'' or '"') { quote = c; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}
