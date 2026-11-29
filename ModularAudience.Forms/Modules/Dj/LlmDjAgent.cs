using ModularAudience.Llama.Dj;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ModularAudience.Forms.Modules.Dj;

/// <summary>
/// Chat orchestrator: queues user messages, runs a tool loop against the DJ executor,
/// keeps optional client-side conversation context and allows live interjections.
/// </summary>
public sealed class LlmDjAgent : IDisposable
{
    private readonly DjChatClient _client;
    private readonly LlmDjToolExecutor _executor;
    private readonly Action<string, string> _log;
    private readonly Queue<DjChatMessage> _inbox = new();
    private readonly Queue<string> _reports = new();
    private readonly Queue<string> _pendingReports = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<DjChatMessage> _context = [];
    private readonly object _gate = new();
    private readonly Action<string> _reportHandler;
    private const int MaxContextMessages = 24;
    private const int ContextTextLimit = 1200;
    private const int ContextToolResultLimit = 3000;
    private const int MaxToolTurns = 8;

    public event Action<string, string>? Message;
    public event Action<string, string, string>? ToolExecuted;
    public event Action<string>? StreamingChunk;
    public event Action? StreamingDone;

    public bool KeepContext { get; set; } = true;
    public bool UseCompactTools { get; set; } = true;

    /// <summary>When on, the model keeps getting CONTINUE nudges until it says DONE: or asks the user.</summary>
    public bool ContinueUntilDone { get; set; } = true;
    public DjAudioDefaults AudioDefaults { get; set; } = new();
    public bool IsRunning { get; private set; }
    public int PendingMessages { get { lock (this._gate) return this._inbox.Count; } }

    public LlmDjAgent(DjChatClient client, LlmDjToolExecutor executor, Action<string, string> log)
    {
        this._client = client;
        this._executor = executor;
        this._log = log;
        this._context.Add(DjChatMessage.System(this.BuildSystemPrompt()));
        this._reportHandler = report =>
        {
            lock (this._gate) this._reports.Enqueue(report);
            this._log("info", $"execution report: {Trim(report)}");
            try { this._signal.Release(); } catch (ObjectDisposedException) { }
            catch (SemaphoreFullException) { }
        };
        this._executor.ExecutionReport += this._reportHandler;
    }

    private string BuildSystemPrompt() =>
        """
        You are ModularAudience's live DJ. No preamble. Use q for everything; q(seq="?") gives the grammar.
        Inspect with q(seq="l; s"). Use ref t1/t2 or index 0/1 as track args - names are fuzzy-matched, never retype paths.
        Extra tools are NOT preloaded: call mcp(op="list") to see enabled names, mcp(op="schema",name="...") only when needed, then mcp(op="call",name="...",arguments={...}). Keep the prompt small; prefer q for fast DJ ops.
        When a tool is confusing, missing, misbehaves, or you need developer input, use mcp(op="call",name="agent_feedback",arguments={"kind":"ask|report|suggest","message":"...","tool":"...","context":"...","suggestion":"...","timing_ms":0}). It is logged for Copilot review; do not spam it.
        q ops run in parallel; h TRACK MS is a timed pause+resume, +MS offsets one op when needed.
        After every tool result a [system CONTINUE] prompt arrives. Do NOT stop with a normal sentence: either call q/mcp with a NEW action, or finish with exactly "DONE: <one short line>". If you ask the user a question, finish with "ASK: <question>". Without DONE/ASK you will be nudged again. Never repeat a call unchanged.
        TWO SEPARATE ACTIONS: v TRACK FACTOR = immediate VARISPEED (sample-rate only, pitch changes, on the fly). ts TRACK bpm TARGET [from OLD_BPM] = V1 TIME stretch (no pitch change, channeled, half system threads). Reset v TRACK 1.0 before a time stretch. Both can be used independently; exact ms timings are reported back.
        For incoming/imported tracks use itb TARGET (tag BPM first, scanned fallback) to set the persistent target, then rel TRACK DELAY CYCLES STEP OFFSET to preload, V1-stretch and release playback on an exact ms timeline.
        Results carry ok, timing_ms and 'timings.stations' (ms per stage: dispatch, execute, audio extraction/resample/WAV, LLM roundtrip, V1 stretch, voice render, release). [system execution report] messages carry planned/started/timing plus the same stations. Use those exact numbers per station when explaining what took time.
        On ok=false read the error and ask or adapt; never spam the same failing call.
        Keep audio windows 8-15 s; if you cannot hear a clip, say so and use scans.
        Listen/speak results include a 'preview' hint. To check what you just said, mixed or heard, call q(seq="pv last") or pv mix/voice. Prefer this over re-extracting audio.
        """ + "\n" + this.AudioDefaults.Describe() + """
        If an audio result reports user_lock=true and you need different quality, ask the user to change the DJ chat audio settings instead of repeating the call.
        Be concise and numeric. Never claim success without ok=true or a report.
        """;

    /// <summary>Updates the live system message when the user changes audio quality settings.</summary>
    public void SetAudioDefaults(DjAudioDefaults defaults)
    {
        this.AudioDefaults = defaults;
        lock (this._gate)
        {
            if (this._context.Count == 0) this._context.Add(DjChatMessage.System(this.BuildSystemPrompt()));
            else if (this._context[0].Role == "system") this._context[0] = DjChatMessage.System(this.BuildSystemPrompt());
            else this._context.Insert(0, DjChatMessage.System(this.BuildSystemPrompt()));
        }
    }

    public void Start()
    {
        if (this.IsRunning || this._lifetime.IsCancellationRequested) return;
        this.IsRunning = true;
        _ = this.RunAsync();
    }

    /// <summary>Enqueues a user message. Safe to call at any time, including during a tool loop.</summary>
    public void Enqueue(string text, string? display = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (this._gate) this._inbox.Enqueue(DjChatMessage.User(text.Trim()));
        this.Message?.Invoke("user", display ?? text.Trim());
        try { this._signal.Release(); }
        catch (ObjectDisposedException) { }
    }

    public void SetKeepContext(bool keep)
    {
        this.KeepContext = keep;
        lock (this._gate)
        {
            if (keep)
            {
                if (this._context.Count == 0 || this._context[0].Role != "system")
                    this._context.Insert(0, DjChatMessage.System(this.BuildSystemPrompt()));
            }
            else
            {
                this._context.Clear();
                this._context.Add(DjChatMessage.System(this.BuildSystemPrompt()));
            }
        }
        this._log("info", keep ? "Conversation context enabled." : "Conversation context disabled (each message starts fresh).");
    }

    private async Task RunAsync()
    {
        try
        {
            while (!this._lifetime.IsCancellationRequested)
            {
                await this._signal.WaitAsync(this._lifetime.Token).ConfigureAwait(false);

                // Scheduled q operations report their exact ms timings back to the model.
                var reports = new List<string>();
                while (this.TryDequeueReport(out string? report) && report != null) reports.Add(report);
                if (reports.Count > 0)
                {
                    string combined = reports.Count == 1
                        ? reports[0]
                        : $"{{\"kind\":\"execution_batch\",\"count\":{reports.Count},\"reports\":[{string.Join(",", reports)}]}}";
                    // Reports never start a fresh tool loop (that made Gemma loop endlessly).
                    // They are delivered with the next user turn instead.
                    lock (this._gate) this._pendingReports.Enqueue(Clip(combined, ContextToolResultLimit));
                    this._log("info", $"Execution report queued for next turn: {Trim(combined)}");
                }

                if (!this.TryDequeue(out DjChatMessage? user) || user == null) continue;
                await this.ProcessAsync(user, this._lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            this._log("warning", $"DJ agent stopped: {ex.Message}");
        }
        finally
        {
            this.IsRunning = false;
        }
    }

    private bool TryDequeue(out DjChatMessage? message)
    {
        lock (this._gate)
        {
            if (this._inbox.Count > 0)
            {
                message = this._inbox.Dequeue();
                return true;
            }
        }
        message = null;
        return false;
    }

    private bool TryDequeueReport(out string? report)
    {
        lock (this._gate)
        {
            if (this._reports.Count > 0)
            {
                report = this._reports.Dequeue();
                return true;
            }
        }
        report = null;
        return false;
    }

    private bool TryDequeuePendingReport(out string? report)
    {
        lock (this._gate)
        {
            if (this._pendingReports.Count > 0)
            {
                report = this._pendingReports.Dequeue();
                return true;
            }
        }
        report = null;
        return false;
    }

    private async Task ProcessAsync(DjChatMessage user, CancellationToken ct)
    {
        var messages = new List<DjChatMessage>();
        lock (this._gate)
        {
            messages.AddRange(this.KeepContext ? this._context : new[] { DjChatMessage.System(this.BuildSystemPrompt()) });
        }
        messages.Add(user);
        if (this.KeepContext) this.AppendContext(user, null);

        // Reports from earlier scheduled ops are folded into this turn, not a new loop.
        while (this.TryDequeuePendingReport(out string? pending) && pending != null)
        {
            var reportMessage = DjChatMessage.User("[system execution report] " + pending);
            messages.Add(reportMessage);
            if (this.KeepContext) this.AppendContext(null, reportMessage);
        }

        var executed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool endedWithTools = false;
        int silentTurns = 0;
        int interimReplies = 0;

        for (int turn = 0; turn < MaxToolTurns && !ct.IsCancellationRequested; turn++)
        {
            bool streamed = false;
            IReadOnlyList<DjToolDefinition> tools = this.UseCompactTools ? DjToolCatalog.Compact : DjToolCatalog.All;
            DjChatResponse response = await this._client.SendAsync(
                messages, tools, ct, chunk =>
                {
                    streamed = true;
                    this.StreamingChunk?.Invoke(chunk);
                }).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(response.Error))
            {
                this._log("warning", response.Error);
                this.Message?.Invoke("assistant", $"LLM error: {response.Error}");
                if (streamed) this.StreamingDone?.Invoke();
                endedWithTools = false;
                break;
            }

            string text = response.Text ?? "";
            if (streamed) this.StreamingDone?.Invoke();
            if (!string.IsNullOrWhiteSpace(text))
            {
                this.Message?.Invoke("assistant", text);
                this._log("info", text.Length > 220 ? text[..220] + "…" : text);
            }

            if (response.ToolCalls.Count == 0)
            {
                endedWithTools = false;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (this.KeepContext) this.AppendContext(null, DjChatMessage.Assistant(text));
                    bool finished = HasFinishMarker(text);
                    bool keepGoing = this.ContinueUntilDone && !finished && ++interimReplies <= 2 &&
                                     turn < MaxToolTurns - 1;
                    if (keepGoing)
                    {
                        var interimNudge = DjChatMessage.User(
                            "[system CONTINUE] You answered without DONE: or ASK:. If another DJ action is needed call q/mcp with a NEW op; otherwise reply exactly 'DONE: <one short line>'." +
                            " Use the exact ms timings from the reports above.");
                        messages.Add(interimNudge);
                        if (this.KeepContext) this.AppendContext(null, interimNudge);
                        continue;
                    }
                    break;
                }
                // Gemma often emits an empty turn. Nudge it instead of silently ending the set.
                if (++silentTurns > 2) break;
                var silentNudge = DjChatMessage.User(
                    "[system] You stayed silent. Reply now with one short line, or call q if another action is needed.");
                messages.Add(silentNudge);
                if (this.KeepContext) this.AppendContext(null, silentNudge);
                continue;
            }

            silentTurns = 0;
            endedWithTools = true;
            var calls = response.ToolCalls.ToList();
            messages.Add(DjChatMessage.Assistant(text, calls));

            int executedNow = 0;
            foreach (DjToolCall call in calls)
            {
                ct.ThrowIfCancellationRequested();
                string signature = call.Name + "|" + call.ArgumentsJson;
                string result;
                if (!executed.Add(signature))
                {
                    result = "{\"ok\":false,\"error\":\"Duplicate call skipped. Choose a NEW action or answer now.\"}";
                    this._log("info", $"tool ↺ duplicate {call.Name} {call.ArgumentsJson}");
                    this.Message?.Invoke("system",
                        $"SKIP duplicate {call.Name} {Clip(call.ArgumentsJson, 160)} ({DjToolCallHumanizer.Describe(call)})");
                }
                else
                {
                    this.Message?.Invoke("system",
                        $"CALL {call.Name} {Clip(call.ArgumentsJson, 160)} ({DjToolCallHumanizer.Describe(call)})");
                    this._log("info", $"tool → {call.Name} {call.ArgumentsJson}");
                    result = await this._executor.ExecuteAsync(call, ct).ConfigureAwait(false);
                    executedNow++;
                }
                this.ToolExecuted?.Invoke(call.Name, call.ArgumentsJson, result);
                this._log("info", $"tool ← {call.Name}: {Trim(result)}");
                string summary = ActionSummary(result);
                if (DjToolCatalog.Resolve(call.Name).Equals("q", StringComparison.OrdinalIgnoreCase))
                    summary += " (dispatch only; actual op ms arrive in execution_report)";
                this.Message?.Invoke("system", $"RESULT {call.Name}: {summary}");
                string bounded = Clip(result, ContextToolResultLimit);
                messages.Add(DjChatMessage.Tool(call.Id, call.Name, bounded));
                if (this.KeepContext) this.AppendContext(null, DjChatMessage.Tool(call.Id, call.Name, bounded));
            }

            // Live interjections: user can talk to the DJ mid-action.
            while (this.TryDequeue(out DjChatMessage? interjection) && interjection != null)
            {
                messages.Add(interjection);
                this._log("info", $"user interjection: {interjection.Content}");
                if (this.KeepContext) this.AppendContext(null, interjection);
            }

            // Scheduled ops report exact ms timings. Poll briefly, then hand them to the model.
            try { await Task.Delay(120, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            this.DrainReportsInto(messages);

            bool finalTurn = turn >= MaxToolTurns - 1;
            bool onlyDuplicates = executedNow == 0;
            string nudge = finalTurn || onlyDuplicates
                ? "[system] FINAL TURN: no more tools. Reply exactly 'DONE: <one short line>' using the exact ms timings, or 'ASK: <question>'."
                : "[system] CONTINUE: tool batch done. If another DJ action is needed call q/mcp with NEW ops; otherwise reply exactly 'DONE: <one short line>'. Never repeat a call unchanged.";
            var continueMessage = DjChatMessage.User(nudge);
            messages.Add(continueMessage);
            if (this.KeepContext) this.AppendContext(null, continueMessage);
        }

        // The model may keep calling until the cap. Give it one tools-free chance to summarize.
        if (endedWithTools && !ct.IsCancellationRequested)
        {
            bool streamed = false;
            messages.Add(DjChatMessage.User("[system] FINAL: Answer now with 'DONE: <one short line>' or 'ASK: <question>'. No more tools."));
            DjChatResponse response = await this._client.SendAsync(
                messages, null, ct, chunk =>
                {
                    streamed = true;
                    this.StreamingChunk?.Invoke(chunk);
                }).ConfigureAwait(false);
            if (streamed) this.StreamingDone?.Invoke();
            if (!string.IsNullOrEmpty(response.Error))
            {
                this._log("warning", response.Error);
                this.Message?.Invoke("assistant", $"LLM error: {response.Error}");
            }
            else
            {
                string text = response.Text ?? "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    this.Message?.Invoke("assistant", text);
                    if (this.KeepContext) this.AppendContext(null, DjChatMessage.Assistant(text));
                }
            }
        }
    }

    /// <summary>Adds freshly arrived execution reports (with ms timings) to this conversation.</summary>
    private void DrainReportsInto(List<DjChatMessage> messages)
    {
        var reports = new List<string>();
        while (this.TryDequeueReport(out string? report) && report != null) reports.Add(report);
        if (reports.Count == 0) return;
        string combined = reports.Count == 1
            ? reports[0]
            : $"{{\"kind\":\"execution_batch\",\"count\":{reports.Count},\"reports\":[{string.Join(",", reports)}]}}";
        string clipped = Clip(combined, ContextToolResultLimit);
        var reportMessage = DjChatMessage.User("[system execution report] " + clipped);
        messages.Add(reportMessage);
        if (this.KeepContext) this.AppendContext(null, reportMessage);
        this.Message?.Invoke("system", "TIMINGS " + Trim(clipped));
    }

    private static bool HasFinishMarker(string text)
    {
        string s = text.Trim();
        return s.StartsWith("DONE:", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("ASK:", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("FINAL:", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("FERTIG:", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("ENDE:", StringComparison.OrdinalIgnoreCase);
    }

    private static string ActionSummary(string result)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(result);
            if (node is JsonObject o)
            {
                string ok = o["ok"]?.ToJsonString() == "true" ? "ok" : "fail";
                string ms = o["timing_ms"]?.ToJsonString() ?? "";
                string error = o["error"]?.GetValue<string>() ?? "";
                string timing = ms.Length > 0 ? $" {ms}ms" : "";
                return string.IsNullOrEmpty(error) ? ok + timing : ok + timing + " " + Clip(error, 120);
            }
        }
        catch { }
        return Clip(result, 180);
    }

    private void AppendContext(DjChatMessage? user, DjChatMessage? answer)
    {
        if (!this.KeepContext) return;
        lock (this._gate)
        {
            if (user != null) this._context.Add(ClipMessage(user, ContextTextLimit));
            if (answer != null) this._context.Add(ClipMessage(answer, answer.Role == "tool" ? ContextToolResultLimit : ContextTextLimit));
            while (this._context.Count > MaxContextMessages && this._context.Count > 1)
            {
                int removeAt = this._context[0].Role == "system" ? 1 : 0;
                this._context.RemoveAt(removeAt);
            }
        }
    }

    private static string Trim(string value) => value.Length > 400 ? value[..400] + "…" : value;

    private static string Clip(string value, int limit)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= limit) return value;
        int cut = value.LastIndexOf(' ', Math.Min(limit, value.Length - 1));
        if (cut < limit / 2) cut = limit;
        return value[..cut] + "…[clipped]";
    }

    private static DjChatMessage ClipMessage(DjChatMessage message, int limit)
    {
        if (string.IsNullOrEmpty(message.Content) || message.Content.Length <= limit) return message;
        string content = Clip(message.Content, limit);
        return message.Role switch
        {
            "system" => DjChatMessage.System(content),
            "tool" => DjChatMessage.Tool(message.ToolCallId ?? "", message.ToolName ?? "", content),
            "assistant" => DjChatMessage.Assistant(content, message.ToolCalls),
            _ => DjChatMessage.User(content, message.AudioWav)
        };
    }

    public void Dispose()
    {
        try { this._executor.ExecutionReport -= this._reportHandler; } catch { }
        try { this._lifetime.Cancel(); } catch { }
        try { this._signal.Dispose(); } catch { }
        this._lifetime.Dispose();
    }
}
