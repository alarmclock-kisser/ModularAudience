using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// OpenAI-compatible chat transport for the LLM DJ. Supports native tool_calls and,
/// when the endpoint rejects or ignores them, a JSON-in-text tool protocol fallback.
/// Audio is attached as typed input_audio blocks (same format as Instrument Coder).
/// </summary>
public sealed class DjChatClient
{
    private readonly HttpClient _httpClient;

    public string ApiUrl { get; private set; }
    public string Model { get; set; }
    public string ApiKey { get; set; } = "";
    public Action<string>? Logger { get; set; }
    public bool PreferNativeTools { get; set; } = true;
    public DjAudioDefaults AudioDefaults { get; set; } = new();
    public int MaxTokens { get; set; } = 1400;
    public double Temperature { get; set; } = 0.2;

    public DjChatClient(string apiUrl = "http://localhost:9931", string model = "gemma-4")
    {
        this.ApiUrl = NormalizeUrl(apiUrl);
        this.Model = model;
        this._httpClient = LlamaHttp.CreateClient(TimeSpan.FromMinutes(10));
    }

    public void SetApiUrl(string apiUrl)
    {
        string normalized = NormalizeUrl(apiUrl);
        if (normalized == this.ApiUrl) return;
        this.ApiUrl = normalized;
        this.Log($"DJ LLM endpoint set to {this.ApiUrl}.");
    }

    private static string NormalizeUrl(string apiUrl)
    {
        string url = (apiUrl ?? "").Trim().TrimEnd('/');
        int v1 = url.IndexOf("/v1", StringComparison.OrdinalIgnoreCase);
        if (v1 >= 0) url = url[..v1];
        return url.TrimEnd('/');
    }

    private void Log(string message)
    {
        try { this.Logger?.Invoke(message); } catch { }
    }

    public async Task<DjChatResponse> SendAsync(
        IReadOnlyList<DjChatMessage> messages,
        IReadOnlyList<DjToolDefinition>? tools = null,
        CancellationToken cancellationToken = default,
        Action<string>? onChunk = null)
    {
        var response = new DjChatResponse();
        bool hasTools = tools != null && tools.Count > 0;

        JsonObject payload = BuildPayload(messages, tools, useNativeTools: hasTools && this.PreferNativeTools, includeJsonProtocolHint: false);
        this.Log($"DJ request: {messages.Count} message(s), {tools?.Count ?? 0} tool(s), ~{payload.ToJsonString().Length} chars.");
        (bool ok, int status, string error) = await this.PostAndParseAsync(payload, tools, response, onChunk, cancellationToken).ConfigureAwait(false);

        if (!ok && status is 400 or 404 or 422 && hasTools && this.PreferNativeTools)
        {
            this.Log($"Native tool_calls rejected (HTTP {status}); retrying with JSON tool protocol.");
            var fallbackResponse = new DjChatResponse();
            payload = BuildPayload(messages, tools, useNativeTools: false, includeJsonProtocolHint: true);
            (ok, status, error) = await this.PostAndParseAsync(payload, tools, fallbackResponse, onChunk, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                response.Text = fallbackResponse.Text;
                response.RawText = fallbackResponse.RawText;
                foreach (DjToolCall call in fallbackResponse.ToolCalls) response.ToolCalls.Add(call);
                response.UsedNativeTools = fallbackResponse.UsedNativeTools;
                response.UsedJsonFallback = true;
                response.WasTruncated = fallbackResponse.WasTruncated;
            }
        }

        if (!ok)
        {
            response.StatusCode = status;
            response.Error = status == 0 ? error : $"HTTP {status}: {error}";
            this.Log($"DJ chat failed: {response.Error}");
            return response;
        }

        // If the server ignored native tools, recover tool calls from free text.
        if (response.ToolCalls.Count == 0 && !string.IsNullOrWhiteSpace(response.Text) && hasTools)
        {
            var parsed = DjJsonToolParser.Parse(response.Text, DjToolCatalog.AllNames.ToArray());
            foreach (DjToolCall call in parsed)
            {
                response.ToolCalls.Add(call);
                response.UsedJsonFallback = true;
            }
        }
        return response;
    }

    private JsonObject BuildPayload(
        IReadOnlyList<DjChatMessage> messages,
        IReadOnlyList<DjToolDefinition>? tools,
        bool useNativeTools,
        bool includeJsonProtocolHint)
    {
        var array = new JsonArray();

        if (includeJsonProtocolHint)
        {
            var sb = new StringBuilder();
            sb.AppendLine("DJ TOOL PROTOCOL: no native tool calls here. Output only tool objects, no preamble.");
            sb.AppendLine("Fastest form: {\"tool\":\"q\",\"arguments\":{\"seq\":\"h t1 40; h t2 70; h t3 10\"}}");
            sb.AppendLine("A compact line like q: h t1 40; h t2 70 is also accepted and parsed client-side.");
            sb.AppendLine("Several objects/lines in one answer are executed. Send q(seq=\"?\") once for the full grammar.");
            sb.AppendLine("Ops: h TRACK MS | p/r/st TRACK | pl/sp TRACK @SEC | n TRACK PCT MS | v TRACK FACTOR | sy MASTER TARGETS | ord/next/pre TRACK | x SEC | cd on/off | c TEXT | l | s.");
            sb.AppendLine("Use tN/index from l for tracks. No preamble; stop after one successful call.");
            sb.AppendLine(this.AudioDefaults.Describe());
            array.Add(new JsonObject { ["role"] = "system", ["content"] = sb.ToString() });
        }

        foreach (DjChatMessage message in messages)
        {
            if (message.Role == "tool")
            {
                if (includeJsonProtocolHint)
                {
                    // Endpoints without native tools do not understand role=tool; present the
                    // result as plain conversation text so the JSON protocol can continue.
                    array.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = $"Tool result from {message.ToolName ?? "tool"} ({message.ToolCallId}): {message.Content ?? ""}"
                    });
                }
                else
                {
                    array.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = message.ToolCallId ?? "",
                        ["name"] = message.ToolName ?? "",
                        ["content"] = message.Content ?? ""
                    });
                }
                continue;
            }

            if (message.Role == "assistant" && message.ToolCalls.Count > 0)
            {
                if (includeJsonProtocolHint)
                {
                    var history = new StringBuilder(message.Content ?? "");
                    foreach (DjToolCall call in message.ToolCalls)
                    {
                        history.AppendLine();
                        history.Append("{\"tool\":\"").Append(call.Name)
                               .Append("\",\"arguments\":").Append(call.ArgumentsJson).Append('}');
                    }
                    array.Add(new JsonObject { ["role"] = "assistant", ["content"] = history.ToString() });
                    continue;
                }

                var calls = new JsonArray();
                foreach (DjToolCall call in message.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = call.ArgumentsJson
                        }
                    });
                }
                array.Add(new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = message.Content ?? "",
                    ["tool_calls"] = calls
                });
                continue;
            }

            if (message.AudioWav != null && message.AudioWav.Length > 0)
            {
                var blocks = new JsonArray();
                if (!string.IsNullOrEmpty(message.Content))
                {
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
                }
                blocks.Add(new JsonObject
                {
                    ["type"] = "input_audio",
                    ["input_audio"] = new JsonObject
                    {
                        ["data"] = Convert.ToBase64String(message.AudioWav),
                        ["format"] = message.AudioFormat
                    }
                });
                array.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
            }
            else
            {
                array.Add(new JsonObject { ["role"] = message.Role, ["content"] = message.Content ?? "" });
            }
        }

        var payload = new JsonObject
        {
            ["model"] = this.Model,
            ["messages"] = array,
            ["temperature"] = this.Temperature,
            ["max_tokens"] = this.MaxTokens,
            ["stream"] = true
        };

        if (useNativeTools && tools != null)
        {
            var toolArray = new JsonArray();
            foreach (DjToolDefinition tool in tools) toolArray.Add(tool.ToJson());
            payload["tools"] = toolArray;
            payload["tool_choice"] = "auto";
        }

        return payload;
    }

    private async Task<(bool Ok, int Status, string Error)> PostAndParseAsync(
        JsonObject payload,
        IReadOnlyList<DjToolDefinition>? tools,
        DjChatResponse response,
        Action<string>? onChunk,
        CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{this.ApiUrl}/v1/chat/completions")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            LlamaHttp.SetBearer(request, this.ApiKey);
            using HttpResponseMessage httpResponse = await this._httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (!httpResponse.IsSuccessStatusCode)
            {
                string errorBody = await httpResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return (false, (int)httpResponse.StatusCode, errorBody);
            }

            string mediaType = httpResponse.Content.Headers.ContentType?.MediaType ?? "";
            if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                string body = await httpResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                ParseNonStreaming(body, tools, response);
            }
            else
            {
                using Stream stream = await httpResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await ParseSseStreamAsync(stream, tools, response, onChunk, ct).ConfigureAwait(false);
            }
            return (true, (int)httpResponse.StatusCode, "");
        }
        catch (OperationCanceledException)
        {
            return (false, 0, "cancelled");
        }
        catch (Exception ex)
        {
            return (false, 0, LlamaHttp.DescribeError(ex));
        }
    }

    private static void ParseNonStreaming(string json, IReadOnlyList<DjToolDefinition>? tools, DjChatResponse response)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("choices", out JsonElement choices) || choices.GetArrayLength() == 0) return;
            JsonElement first = choices[0];
            JsonElement message = first.TryGetProperty("message", out var m) ? m : first;
            string text = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
            response.Text = text;
            response.RawText = text;

            if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement call in calls.EnumerateArray())
                {
                    string name = ReadJson(call, "function.name");
                    string args = ReadJson(call, "function.arguments");
                    name = DjToolCatalog.Resolve(name);
                    if (name.Length == 0 || !DjToolCatalog.IsKnown(name)) continue;
                    response.ToolCalls.Add(new DjToolCall
                    {
                        Id = ReadJson(call, "id") is string id && id.Length > 0 ? id : Guid.NewGuid().ToString("N"),
                        Name = name,
                        ArgumentsJson = args.Length > 0 ? args : "{}"
                    });
                    response.UsedNativeTools = true;
                }
            }
        }
        catch (JsonException ex)
        {
            response.Error = $"Invalid JSON response: {ex.Message}";
        }
    }

    private static string ReadJson(JsonElement element, string path)
    {
        JsonElement current = element;
        foreach (string part in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current)) return "";
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() ?? "" : current.ToString();
    }

    private sealed class CallBuilder
    {
        public string Id = "";
        public string Name = "";
        public readonly StringBuilder Arguments = new();
    }

    private static async Task ParseSseStreamAsync(
        Stream body,
        IReadOnlyList<DjToolDefinition>? tools,
        DjChatResponse response,
        Action<string>? onChunk,
        CancellationToken ct)
    {
        var text = new StringBuilder();
        var calls = new Dictionary<int, CallBuilder>();

        using var reader = new StreamReader(body);
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
        {
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;

            JsonNode? node;
            try { node = JsonNode.Parse(data); }
            catch (JsonException) { continue; }

            JsonNode? choice = node?["choices"]?[0];
            if (choice == null) continue;
            JsonNode? delta = choice["delta"] ?? choice["message"];
            if (delta == null) continue;

            string? content = GetString(delta["content"]);
            if (!string.IsNullOrEmpty(content))
            {
                text.Append(content);
                onChunk?.Invoke(content);
            }

            if (delta["tool_calls"] is JsonArray toolArray)
            {
                int fallbackIndex = 0;
                foreach (JsonNode? item in toolArray)
                {
                    if (item is not JsonObject call) continue;
                    int index = GetInt(call["index"], fallbackIndex++);
                    if (!calls.TryGetValue(index, out CallBuilder? builder))
                    {
                        builder = new CallBuilder();
                        calls[index] = builder;
                    }
                    string id = GetString(call["id"]) ?? "";
                    if (id.Length > 0) builder.Id = id;
                    JsonNode? function = call["function"];
                    string name = GetString(function?["name"]) ?? "";
                    if (name.Length > 0) builder.Name = name;
                    string arguments = GetString(function?["arguments"]) ?? "";
                    if (arguments.Length > 0) builder.Arguments.Append(arguments);
                }
            }
        }

        response.Text = text.ToString().Trim();
        response.RawText = response.Text;

        foreach (var pair in calls.OrderBy(p => p.Key))
        {
            CallBuilder builder = pair.Value;
            if (builder.Name.Length == 0) continue;
            builder.Name = DjToolCatalog.Resolve(builder.Name);
            if (!DjToolCatalog.IsKnown(builder.Name)) continue;
            response.ToolCalls.Add(new DjToolCall
            {
                Id = builder.Id.Length > 0 ? builder.Id : Guid.NewGuid().ToString("N"),
                Name = builder.Name,
                ArgumentsJson = builder.Arguments.Length > 0 ? builder.Arguments.ToString() : "{}"
            });
            response.UsedNativeTools = true;
        }
        response.WasTruncated = response.Text.Length > 0 && !response.Text.EndsWith('.') && !response.Text.EndsWith('!') && !response.Text.EndsWith('?') && calls.Count == 0;
    }

    private static string? GetString(JsonNode? node)
    {
        if (node == null) return null;
        try { return node.GetValue<string>(); }
        catch { return null; }
    }

    private static int GetInt(JsonNode? node, int fallback)
    {
        if (node == null) return fallback;
        try { return node.GetValue<int>(); }
        catch { return fallback; }
    }
}
