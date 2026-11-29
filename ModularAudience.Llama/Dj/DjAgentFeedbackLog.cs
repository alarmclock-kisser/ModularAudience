using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace ModularAudience.Llama.Dj;

/// <summary>One structured feedback item produced by the DJ model itself.</summary>
public sealed record DjFeedbackEntry(
    DateTimeOffset Utc,
    string Kind,
    string Message,
    string? Tool = null,
    string? Context = null,
    string? Suggestion = null,
    double? TimingMs = null);

/// <summary>
/// Persistent, Copilot-exportable feedback channel for the LLM DJ. JSONL is machine-readable;
/// Markdown is formatted so it can be pasted directly into a Copilot/ChatGPT review prompt.
/// </summary>
public static class DjAgentFeedbackLog
{
    private static readonly object Gate = new();

    public static string JsonlPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModularAudience", "LlmDj", "agent-feedback.jsonl");

    public static string MarkdownPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModularAudience", "LlmDj", "agent-feedback.md");

    public static void Append(DjFeedbackEntry entry)
    {
        try
        {
            string? dir = Path.GetDirectoryName(JsonlPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = new JsonObject
            {
                ["utc"] = entry.Utc.ToString("O"),
                ["kind"] = entry.Kind,
                ["message"] = entry.Message,
                ["tool"] = entry.Tool ?? "",
                ["context"] = entry.Context ?? "",
                ["suggestion"] = entry.Suggestion ?? "",
                ["timing_ms"] = entry.TimingMs
            };
            lock (Gate) File.AppendAllText(JsonlPath, json.ToJsonString() + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception)
        {
            // Feedback logging must never break a DJ call.
        }
    }

    public static IReadOnlyList<DjFeedbackEntry> ReadRecent(int limit = 200)
    {
        var result = new List<DjFeedbackEntry>();
        try
        {
            if (!File.Exists(JsonlPath)) return result;
            lock (Gate)
            {
                foreach (string line in File.ReadLines(JsonlPath).Reverse())
                {
                    if (result.Count >= limit) break;
                    try
                    {
                        JsonObject? o = JsonNode.Parse(line) as JsonObject;
                        if (o == null) continue;
                        DateTimeOffset utc = DateTimeOffset.TryParse(o["utc"]?.GetValue<string>(), out var parsed)
                            ? parsed : DateTimeOffset.MinValue;
                        double? timing = o["timing_ms"] is JsonNode t && double.TryParse(t.ToJsonString(), out double ms)
                            ? ms : null;
                        result.Add(new DjFeedbackEntry(
                            utc,
                            o["kind"]?.GetValue<string>() ?? "report",
                            o["message"]?.GetValue<string>() ?? "",
                            o["tool"]?.GetValue<string>(),
                            o["context"]?.GetValue<string>(),
                            o["suggestion"]?.GetValue<string>(),
                            timing));
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
        return result;
    }

    /// <summary>Copilot-friendly review prompt for the most recent feedback entries.</summary>
    public static string ExportForCopilot(int limit = 50) => ExportMarkdown(ReadRecent(limit));

    public static string ExportMarkdown(IEnumerable<DjFeedbackEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# ModularAudience LLM DJ — agent feedback");
        sb.AppendLine();
        sb.AppendLine("Please review the following feedback produced by the DJ model itself. ");
        sb.AppendLine("Focus on tool clarity, missing capabilities, timings and prompt/protocol friction.");
        sb.AppendLine();
        foreach (DjFeedbackEntry entry in entries)
        {
            sb.AppendLine($"## [{entry.Utc:yyyy-MM-dd HH:mm:ss}] {entry.Kind.ToUpperInvariant()}");
            sb.AppendLine(entry.Message);
            if (!string.IsNullOrWhiteSpace(entry.Tool)) sb.AppendLine($"- Tool: `{entry.Tool}`");
            if (entry.TimingMs.HasValue)
                sb.AppendLine($"- Timing: {entry.TimingMs.Value.ToString("F2", CultureInfo.InvariantCulture)} ms");
            if (!string.IsNullOrWhiteSpace(entry.Context)) sb.AppendLine($"- Context: {entry.Context}");
            if (!string.IsNullOrWhiteSpace(entry.Suggestion)) sb.AppendLine($"- Suggestion: {entry.Suggestion}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static void WriteMarkdown(int limit = 50)
    {
        try
        {
            string? dir = Path.GetDirectoryName(MarkdownPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (Gate) File.WriteAllText(MarkdownPath, ExportForCopilot(limit), Encoding.UTF8);
        }
        catch (Exception) { }
    }
}
