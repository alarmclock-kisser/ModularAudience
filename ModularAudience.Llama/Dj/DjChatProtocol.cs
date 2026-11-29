using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ModularAudience.Llama.Dj;

/// <summary>OpenAI-style function definition used by the LLM DJ tool protocol.</summary>
public sealed record DjToolDefinition(string Name, string Description, JsonObject Parameters)
{
    private static readonly IReadOnlySet<string> NoAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Short names accepted from tolerant clients (not sent as separate schemas).</summary>
    public IReadOnlySet<string> Aliases { get; init; } = NoAliases;

    public bool Matches(string name) =>
        string.Equals(this.Name, name, StringComparison.OrdinalIgnoreCase) || this.Aliases.Contains(name ?? "");

    public JsonObject ToJson() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = this.Name,
            ["description"] = this.Description,
            ["parameters"] = this.Parameters?.DeepClone() ?? new JsonObject()
        }
    };
}

/// <summary>A single tool invocation requested by the model (native or JSON-fallback).</summary>
public sealed class DjToolCall
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ArgumentsJson { get; init; } = "{}";

    private JsonObject? _arguments;
    public JsonObject Arguments
    {
        get
        {
            if (this._arguments != null) return this._arguments;
            try
            {
                this._arguments = JsonNode.Parse(this.ArgumentsJson) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                this._arguments = new JsonObject();
            }
            return this._arguments;
        }
    }

    private static readonly Dictionary<string, string[]> ParamAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["track_id"] = ["id", "track", "t", "ref", "idx", "index", "name", "path", "file", "trackId", "track_index", "trackName"],
        ["track_a"] = ["a", "track1", "first", "from", "trackA"],
        ["track_b"] = ["b", "track2", "second", "to", "trackB"],
        ["master_track_id"] = ["master", "master_id", "masterId", "master_track", "m"],
        ["target_track_ids"] = ["targets", "tracks", "track_ids", "ids", "targetTrackIds"],
        ["text"] = ["message", "comment", "say", "content", "line", "utterance"],
        ["seq"] = ["sequence", "commands", "command", "cmd", "ops", "script", "bulk"],
        ["what"] = ["tool", "tool_name", "name"],
        ["tool_name"] = ["what", "tool", "name"],
        ["question"] = ["q"],
        ["volume"] = ["vol", "level"],
        ["at_seconds"] = ["at", "position", "seconds", "start_seconds"],
        ["hold_ms"] = ["ms", "duration_ms", "milliseconds", "hold"],
        ["position"] = ["seconds", "pos", "bar", "beat"],
        ["speed_factor"] = ["factor", "rate", "speed"],
        ["percent"] = ["pct", "nudge"],
        ["sample_rate"] = ["sr", "samplerate", "sampleRate", "hz", "quality"],
        ["channels"] = ["ch", "channel"],
        ["mono"] = ["monoMix", "single_channel"],
        ["duration_seconds"] = ["duration", "len", "window"],
        ["start_seconds"] = ["start", "from", "offset_seconds"]
    };

    private bool TryGetNode(string key, out JsonNode? node)
    {
        if (this.Arguments.TryGetPropertyValue(key, out node) && node != null) return true;
        foreach (KeyValuePair<string, JsonNode?> entry in this.Arguments)
        {
            if (entry.Value != null && string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                node = entry.Value;
                return true;
            }
        }
        if (ParamAliases.TryGetValue(key, out string[]? aliases))
        {
            foreach (string alias in aliases)
            {
                foreach (KeyValuePair<string, JsonNode?> entry in this.Arguments)
                {
                    if (entry.Value != null && string.Equals(entry.Key, alias, StringComparison.OrdinalIgnoreCase))
                    {
                        node = entry.Value;
                        return true;
                    }
                }
            }
        }
        node = null;
        return false;
    }

    public T? Get<T>(string key, T? fallback = default)
    {
        if (!this.TryGetNode(key, out JsonNode? node) || node == null) return fallback;
        try
        {
            if (node.GetValue<T>() is T value) return value;
        }
        catch { }

        string raw = NodeText(node);
        if (typeof(T) == typeof(string)) return (T?)(object)raw;
        if (typeof(T) == typeof(bool)) return (T?)(object)ParseBool(raw, fallback is bool fallbackBool && fallbackBool);
        if (typeof(T) == typeof(int) || typeof(T) == typeof(long) || typeof(T) == typeof(short) ||
            typeof(T) == typeof(float) || typeof(T) == typeof(double) || typeof(T) == typeof(decimal))
        {
            string number = StripNumberSuffix(raw);
            if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
                double.TryParse(number.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                if (typeof(T) == typeof(int)) return (T?)(object)(int)Math.Round(parsed, MidpointRounding.AwayFromZero);
                if (typeof(T) == typeof(long)) return (T?)(object)(long)Math.Round(parsed, MidpointRounding.AwayFromZero);
                if (typeof(T) == typeof(short)) return (T?)(object)(short)Math.Round(parsed, MidpointRounding.AwayFromZero);
                if (typeof(T) == typeof(float)) return (T?)(object)(float)parsed;
                if (typeof(T) == typeof(decimal)) return (T?)(object)(decimal)parsed;
                return (T?)(object)parsed;
            }
        }
        return fallback;
    }

    private static string NodeText(JsonNode node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out string? text) && text != null) return text.Trim();
            if (value.TryGetValue<double>(out double number)) return number.ToString("0.####", CultureInfo.InvariantCulture);
            if (value.TryGetValue<bool>(out bool flag)) return flag ? "true" : "false";
        }
        if (node is JsonArray array && array.Count > 0 && array[0] != null) return NodeText(array[0]!);
        return node.ToJsonString().Trim().Trim('"').Trim();
    }

    private static string StripNumberSuffix(string raw)
    {
        string s = raw.Trim().Replace(',', '.');
        foreach (string suffix in new[] { "milliseconds", "ms", "seconds", "sec", "s", "%", "percent", "b", "beats" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string candidate = s[..^suffix.Length].Trim();
                if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return candidate;
            }
        }
        return s;
    }

    private static bool ParseBool(string raw, bool fallback)
    {
        if (bool.TryParse(raw, out bool result)) return result;
        if (raw is "1" or "on" or "yes" or "true" or "enable" or "enabled") return true;
        if (raw is "0" or "off" or "no" or "false" or "disable" or "disabled") return false;
        return fallback;
    }

    public bool Has(string key) => this.TryGetNode(key, out JsonNode? node) && node != null;

    public string GetString(string key, string fallback = "") => this.Get<string>(key) ?? fallback;
    public double GetDouble(string key, double fallback = 0) => this.Get<double>(key, fallback);
    public int GetInt(string key, int fallback = 0) => this.Get<int>(key, fallback);
    public bool GetBool(string key, bool fallback = false) => this.Get<bool>(key, fallback);
}

/// <summary>One chat message. Audio is attached as a typed input_audio block on user messages.</summary>
public sealed class DjChatMessage
{
    public string Role { get; init; } = "user";
    public string? Content { get; init; }
    public byte[]? AudioWav { get; init; }
    public string AudioFormat { get; init; } = "wav";
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public List<DjToolCall> ToolCalls { get; init; } = [];

    public static DjChatMessage System(string text) => new() { Role = "system", Content = text };
    public static DjChatMessage User(string text, byte[]? audioWav = null) => new() { Role = "user", Content = text, AudioWav = audioWav };
    public static DjChatMessage Assistant(string? text, List<DjToolCall>? calls = null) => new() { Role = "assistant", Content = text, ToolCalls = calls ?? [] };
    public static DjChatMessage Tool(string id, string name, string result) => new() { Role = "tool", ToolCallId = id, ToolName = name, Content = result };
}

/// <summary>Parsed LLM answer: free text plus zero or more tool calls.</summary>
public sealed class DjChatResponse
{
    public string? Text { get; set; }
    public string? RawText { get; set; }
    public List<DjToolCall> ToolCalls { get; } = [];
    public bool UsedNativeTools { get; set; }
    public bool UsedJsonFallback { get; set; }
    public bool WasTruncated { get; set; }
    public string? Error { get; set; }
    public int? StatusCode { get; set; }
}

/// <summary>
/// Extracts tool calls from free-form model text. Accepts fenced JSON blocks and envelopes such as
/// {"tool":"name","arguments":{...}}, {"name":"...","arguments":{...}}, {"action":"...", ...}
/// and {"tool_calls":[...]}. Only names in <paramref name="allowedNames"/> are accepted.
/// </summary>
public static class DjJsonToolParser
{
    public static List<DjToolCall> Parse(string text, IReadOnlyCollection<string>? allowedNames = null)
    {
        var calls = new List<DjToolCall>();
        if (string.IsNullOrWhiteSpace(text)) return calls;
        HashSet<string>? allowed = allowedNames == null
            ? null
            : new HashSet<string>(allowedNames, StringComparer.OrdinalIgnoreCase);

        // Tolerant client-side recovery: compact command lines count as q calls even when the
        // model did not wrap them in JSON. Explicit q:/bulk: prefixes and bare op lines are accepted.
        foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseCompactLine(line, allowed) is DjToolCall compact) calls.Add(compact);
        }

        foreach (string candidate in ExtractJsonObjects(text))
        {
            JsonNode? node;
            try { node = JsonNode.Parse(candidate); }
            catch (JsonException) { continue; }
            if (node is not JsonObject obj) continue;

            if (obj.TryGetPropertyValue("tool_calls", out var arrayNode) && arrayNode is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (TryBuildCall(item as JsonObject, allowed) is DjToolCall call) calls.Add(call);
                }
                continue;
            }

            if (obj.TryGetPropertyValue("calls", out var callsNode) && callsNode is JsonArray callsArray)
            {
                foreach (var item in callsArray)
                {
                    if (TryBuildCall(item as JsonObject, allowed) is DjToolCall call) calls.Add(call);
                }
                continue;
            }

            if (TryBuildCall(obj, allowed) is DjToolCall single) calls.Add(single);
        }

        return calls;
    }

    private static DjToolCall? TryBuildCall(JsonObject? obj, HashSet<string>? allowedNames)
    {
        if (obj == null) return null;

        string name = DjToolCatalog.Resolve(ReadString(obj, "tool") ?? ReadString(obj, "name")
            ?? ReadString(obj, "action") ?? ReadString(obj, "function") ?? "");
        if (!IsAllowed(name, allowedNames)) return null;
        if (name.Length == 0) return null;

        string args = "{}";
        JsonNode? argsNode = null;
        foreach (string key in new[] { "arguments", "args", "parameters", "input", "params" })
        {
            if (obj.TryGetPropertyValue(key, out argsNode) && argsNode != null) break;
        }
        if (argsNode is JsonArray positional)
        {
            // Positional calls: {"tool":"q","arguments":["h t1 40"]} -> {"seq":"h t1 40"}.
            var mapped = new JsonObject();
            JsonObject? props = DjToolCatalog.Find(name)?.Parameters["properties"] as JsonObject;
            int propertyIndex = 0;
            foreach (JsonNode? item in positional)
            {
                string key = props != null && propertyIndex < props.Count
                    ? props.ElementAt(propertyIndex).Key
                    : propertyIndex == 0 ? "seq" : "arg" + propertyIndex.ToString(CultureInfo.InvariantCulture);
                mapped[key] = item?.DeepClone();
                propertyIndex++;
            }
            args = mapped.ToJsonString();
        }
        else if (argsNode is JsonValue singleValue)
        {
            string key = name is "q" or "bulk" or "batch" or "ops" or "macro" ? "seq"
                : name is "comment" or "say" ? "text"
                : name is "help" ? "what" : "track_id";
            args = new JsonObject { [key] = singleValue.DeepClone() }.ToJsonString();
        }
        else if (argsNode != null)
        {
            args = argsNode.ToJsonString();
        }
        if (args == "{}")
        {
            // Flat envelope: {"action":"play_track","track_id":"...","at_seconds":12}
            var flat = new JsonObject();
            foreach (var kv in obj)
            {
                if (kv.Key is "tool" or "name" or "action" or "function" or "arguments" or "args" or "parameters" or "input" or "thought" or "commentary") continue;
                flat[kv.Key] = kv.Value?.DeepClone();
            }
            args = flat.ToJsonString();
        }

        return new DjToolCall
        {
            Id = ReadString(obj, "id") ?? $"json-{Guid.NewGuid():N}",
            Name = name,
            ArgumentsJson = args
        };
    }

    private static string? ReadString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        try { return node.GetValue<string>(); }
        catch { return null; }
    }

    private static bool IsAllowed(string name, HashSet<string>? allowed) => allowed == null || allowed.Contains(name);

    private static DjToolCall? TryParseCompactLine(string rawLine, HashSet<string>? allowed)
    {
        if (!IsAllowed("q", allowed)) return null;
        string line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith('{') || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('#')) return null;
        line = line.TrimStart('-', '*', '>', '`').Trim().Trim('`');

        string? seq = null;
        Match explicitCall = Regex.Match(line,
            @"^(?:q|bulk|batch|ops|macro)\s*(?:[:(=]\s*)?(?<body>.+?)\s*\)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (explicitCall.Success)
        {
            seq = explicitCall.Groups["body"].Value.Trim().Trim('"', '\'');
        }
        else
        {
            bool bareOp = Regex.IsMatch(line,
                @"^(?:state|status|list|h|hold|cut|p|pause|r|resume|go|st|stop|pl|play|start|sp|sched|schedule|n|nudge|v|speed|varispeed|vol|volume|seek|jump|sy|sync|next|nx|ord|order|reorder|pre|preload|x|xfade|crossfade|cd|countdown|c|comment|say|w|wait)\s+\S",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            bool shorthand = Regex.IsMatch(line,
                @"[^\s:;,]+\s*[:=]\s*\d+(?:[.,]\d+)?\s*(?:ms)?",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (bareOp || shorthand) seq = line;
        }

        if (string.IsNullOrWhiteSpace(seq)) return null;
        return new DjToolCall
        {
            Id = $"compact-{Guid.NewGuid():N}",
            Name = "q",
            ArgumentsJson = new JsonObject { ["seq"] = seq }.ToJsonString()
        };
    }

    private static IEnumerable<string> ExtractJsonObjects(string text)
    {
        int depth = 0;
        bool inString = false;
        bool escaped = false;
        int start = -1;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            if (c == '"') { inString = true; continue; }
            if (c == '{')
            {
                if (depth == 0) start = i;
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0 && start >= 0)
                {
                    yield return text[start..(i + 1)];
                    start = -1;
                }
            }
        }
    }
}
