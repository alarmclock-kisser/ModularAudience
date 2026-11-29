using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// Small in-process MCP-style tool registry. The LLM only sees one compact 'mcp' schema;
/// full tool descriptions and parameters are materialized on demand via mcp(list|schema|call).
/// Enabled/disabled tools are persisted under %AppData%\ModularAudience\LlmDj\mcp-tools.json.
/// </summary>
public sealed class DjMcpRegistry
{
    private readonly object _gate = new();
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);

    public static DjMcpRegistry Instance { get; } = new();

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModularAudience", "LlmDj", "mcp-tools.json");

    private static readonly HashSet<string> CoreTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "q", "mcp", "help", "describe_tool"
    };

    public IReadOnlyList<string> DisabledTools
    {
        get { lock (this._gate) return this._disabled.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(); }
    }

    public IReadOnlyList<DjToolDefinition> AllTools => DjToolCatalog.All;

    public bool IsCore(string? name) => CoreTools.Contains(DjToolCatalog.Resolve(name));

    public bool IsEnabled(string? name)
    {
        string canonical = DjToolCatalog.Resolve(name);
        if (CoreTools.Contains(canonical)) return true;
        lock (this._gate) return !this._disabled.Contains(canonical);
    }

    public void SetEnabled(string? name, bool enabled)
    {
        string canonical = DjToolCatalog.Resolve(name);
        if (CoreTools.Contains(canonical)) return;
        lock (this._gate)
        {
            if (enabled) this._disabled.Remove(canonical);
            else this._disabled.Add(canonical);
        }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            JsonNode? node = JsonNode.Parse(File.ReadAllText(SettingsPath));
            var names = node?["disabledTools"] as JsonArray;
            if (names == null) return;
            lock (this._gate)
            {
                this._disabled.Clear();
                foreach (JsonNode? name in names)
                {
                    string? value = name?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(value)) this._disabled.Add(value!);
                }
            }
        }
        catch (Exception)
        {
            // A broken config must never stop the DJ.
        }
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var array = new JsonArray();
            foreach (string name in this.DisabledTools) array.Add(name);
            File.WriteAllText(SettingsPath, new JsonObject { ["disabledTools"] = array }.ToJsonString());
        }
        catch (Exception)
        {
            // Persistence is best-effort; the in-memory registry still works.
        }
    }

    /// <summary>Compact discoverability payload: names + one-line descriptions only.</summary>
    public JsonObject List(string? filter = null, int limit = 60)
    {
        string needle = (filter ?? "").Trim();
        var tools = new JsonArray();
        int count = 0;
        foreach (DjToolDefinition tool in DjToolCatalog.All)
        {
            if (!this.IsEnabled(tool.Name)) continue;
            if (needle.Length > 0 &&
                !tool.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !tool.Description.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
            string description = tool.Description.Length > 130 ? tool.Description[..130] + "…" : tool.Description;
            tools.Add(new JsonObject { ["name"] = tool.Name, ["desc"] = description });
            if (++count >= Math.Clamp(limit, 1, 200)) break;
        }
        return new JsonObject
        {
            ["tools"] = tools,
            ["count"] = count,
            ["hint"] = "mcp(op='schema', name='...') for full parameters; mcp(op='call', name='...', arguments={...}) to run one."
        };
    }

    /// <summary>Full schema for one tool, returned only when the model asks for it.</summary>
    public JsonObject? Schema(string? name)
    {
        string canonical = DjToolCatalog.Resolve(name);
        if (!this.IsEnabled(canonical)) return null;
        DjToolDefinition? tool = DjToolCatalog.All.FirstOrDefault(t =>
            string.Equals(t.Name, canonical, StringComparison.OrdinalIgnoreCase));
        if (tool == null) return null;
        return new JsonObject
        {
            ["name"] = tool.Name,
            ["description"] = tool.Description,
            ["parameters"] = tool.Parameters?.DeepClone() ?? new JsonObject()
        };
    }
}
