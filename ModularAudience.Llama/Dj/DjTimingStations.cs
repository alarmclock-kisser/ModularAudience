using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// Records ms-precise per-stage/per-station timings for one DJ operation. Stations are
/// attached to the tool result and to execution_report so Gemma can see exactly where time went.
/// </summary>
public sealed class DjTimingStations
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly JsonArray _stations = new();
    private double _last;

    public void Mark(string station, string? detail = null)
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        var node = new JsonObject
        {
            ["station"] = station,
            ["at_ms"] = Round(now),
            ["segment_ms"] = Round(now - _last)
        };
        if (!string.IsNullOrEmpty(detail)) node["detail"] = detail;
        this._stations.Add(node);
        this._last = now;
    }

    /// <summary>Adds a duration measured by a nested subsystem (e.g. HTTP roundtrip).</summary>
    public void Add(string station, double durationMs, string? detail = null)
    {
        var node = new JsonObject
        {
            ["station"] = station,
            ["at_ms"] = Round(_clock.Elapsed.TotalMilliseconds),
            ["segment_ms"] = Round(durationMs)
        };
        if (!string.IsNullOrEmpty(detail)) node["detail"] = detail;
        this._stations.Add(node);
    }

    /// <summary>Merges measured stage durations from a nested component.</summary>
    public void Merge(JsonObject? stages)
    {
        if (stages == null) return;
        foreach (KeyValuePair<string, JsonNode?> kv in stages)
        {
            try { this.Add(kv.Key, double.Parse(kv.Value?.ToJsonString() ?? "0", CultureInfo.InvariantCulture)); }
            catch { }
        }
    }

    public JsonObject ToJson() => new()
    {
        ["total_ms"] = Round(_clock.Elapsed.TotalMilliseconds),
        ["stations"] = this._stations.DeepClone()
    };

    public static string Attach(string json, DjTimingStations stations)
    {
        try
        {
            var result = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
            result["timings"] = stations.ToJson();
            return result.ToJsonString();
        }
        catch (Exception) { return json; }
    }

    private static double Round(double value) => Math.Round(value, 2);
}
