using ModularAudience.Forms.Modules.Dj;
using ModularAudience.Llama;
using ModularAudience.Llama.Dj;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Forms;

namespace ModularAudience.Forms.Modules.Dialogs;

/// <summary>
/// Interactive LLM DJ cockpit: connection settings (reusing LlamaConnector's transport),
/// enqueued chat, live commentary, tool log and a clickable callbar.
/// </summary>
public sealed class LlmDjDialog : Form
{
    private static readonly object ActiveDialogsGate = new();
    private static readonly HashSet<LlmDjDialog> ActiveDialogs = [];

    private readonly SynchronizationContext _uiContext;
    private readonly TextBox _serverUrl = new() { Text = "http://localhost:9931", Width = 240 };
    private readonly TextBox _apiKey = new() { Width = 180, UseSystemPasswordChar = true };
    private readonly ComboBox _model = new() { Width = 200 };
    private readonly Button _testButton = new() { Text = "Test / Models", AutoSize = true };
    private readonly CheckBox _keepContext = new() { Text = "Keep conversation context", Checked = true, AutoSize = true };
    private readonly CheckBox _continueTurns = new() { Text = "Keep turning until DONE:", Checked = true, AutoSize = true };
    private readonly CheckBox _nativeTools = new() { Text = "Prefer native tool_calls (auto fallback to JSON)", Checked = true, AutoSize = true };
    private readonly CheckBox _compactTools = new() { Text = "Compact q tools (fast, low tokens)", Checked = true, AutoSize = true };
    private readonly Button _mcpToolsButton = new() { Text = "MCP Tools...", AutoSize = true };
    private readonly Button _feedbackButton = new() { Text = "Feedback...", AutoSize = true };
    private readonly Button _copyToolLogButton = new() { Text = "Copy Log", AutoSize = true };
    private readonly Button _clearToolLogButton = new() { Text = "Clear Log", AutoSize = true };
    private readonly Button _copyChatButton = new() { Text = "Copy Chat", AutoSize = true };
    private readonly Button _clearChatButton = new() { Text = "Clear Chat", AutoSize = true };
    private readonly Button _saveRofmlButton = new() { Text = "Save RoFML", AutoSize = true };
    private readonly Button _openRofmlButton = new() { Text = "Open RoFML", AutoSize = true };
    private readonly ComboBox _audioRate = new() { Width = 92, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly CheckBox _downsampleAudio = new() { Text = "Downsample to LLM", Checked = true, AutoSize = true };
    private readonly CheckBox _monoAudio = new() { Text = "Mono mix to LLM", Checked = true, AutoSize = true };
    private readonly CheckBox _lockAudio = new() { Text = "User audio settings override LLM", Checked = true, AutoSize = true };
    private readonly Button _startButton = new() { Text = "Connect DJ", AutoSize = true };
    private readonly Button _stopButton = new() { Text = "Stop", AutoSize = true, Enabled = false };
    private readonly RichTextBox _chat = new() { ReadOnly = true, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
    private readonly RichTextBox _toolLog = new() { ReadOnly = true, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
    private readonly TextBox _input = new() { Dock = DockStyle.Fill, Multiline = true, Height = 52, AcceptsReturn = true, PlaceholderText = "Ask the DJ or type a command (Enter sends, Shift+Enter newline)..." };
    private readonly Button _sendButton = new() { Text = "Send", Dock = DockStyle.Right, Width = 80, Height = 52, Enabled = false };
    private readonly FlowLayoutPanel _suggestions = new() { Dock = DockStyle.Bottom, Height = 36, AutoScroll = true, WrapContents = false };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, AutoEllipsis = true, Height = 24, Text = "Idle." };

    private DjRoFmlLogger? _rofml;
    private LlmDjAgent? _agent;
    private DjChatClient? _client;
    private LlmDjToolExecutor? _executor;
    private bool _streamLineStarted;
    private bool _disposed;

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModularAudience", "LlmDj", "settings.json");

    public LlmDjDialog()
    {
        this._uiContext = SynchronizationContext.Current ?? new SynchronizationContext();
        Text = "LLM DJ - live playlist agent";
        Name = "LlmDjDialog";
        ClientSize = new Size(1160, 820);
        MinimumSize = new Size(900, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = SystemColors.Control;
        DjMcpRegistry.Instance.Load();
        BuildUi();

        this._model.Items.Add("gemma-4-12b-it-qat-q4_0");
        this._model.Items.Add("gemma-4");
        this._model.Items.Add("gemma-3");
        this._model.DropDownStyle = ComboBoxStyle.DropDown;

        foreach (string rate in new[] { "48000", "44100", "22150", "16000", "8000" }) this._audioRate.Items.Add(rate);
        this._audioRate.Text = "22150";
        EventHandler audioChanged = (_, _) => this.ApplyAudioSettings();
        this._audioRate.TextChanged += audioChanged;
        this._downsampleAudio.CheckedChanged += audioChanged;
        this._monoAudio.CheckedChanged += audioChanged;
        this._lockAudio.CheckedChanged += audioChanged;

        this._keepContext.CheckedChanged += (_, _) => this._agent?.SetKeepContext(this._keepContext.Checked);
        this._continueTurns.CheckedChanged += (_, _) =>
        {
            if (this._agent != null) this._agent.ContinueUntilDone = this._continueTurns.Checked;
        };
        this._nativeTools.CheckedChanged += (_, _) => this.PostStatus(this._nativeTools.Checked ? "Native tools preferred." : "JSON tool protocol only.");
        this._feedbackButton.Click += (_, _) =>
        {
            using var dialog = new DjFeedbackDialog();
            dialog.ShowDialog(this);
        };
        this._copyToolLogButton.Click += (_, _) => this.CopyText(this._toolLog.Text, "tool log");
        this._clearToolLogButton.Click += (_, _) => this._toolLog.Clear();
        this._copyChatButton.Click += (_, _) => this.CopyText(this._chat.Text, "chat");
        this._clearChatButton.Click += (_, _) => this._chat.Clear();
        this._saveRofmlButton.Click += (_, _) =>
        {
            string path = this._rofml?.Snapshot("manual save") ?? DjRoFmlLogger.LatestPath;
            this.PostStatus($"RoFML saved: {path}");
        };
        this._openRofmlButton.Click += (_, _) => (this._rofml ?? new DjRoFmlLogger()).OpenInExplorer();
        this._testButton.Click += async (_, _) => await this.TestConnectionAsync();
        this._mcpToolsButton.Click += (_, _) =>
        {
            using var dialog = new DjMcpToolsDialog(DjMcpRegistry.Instance);
            dialog.ShowDialog(this);
            if (this._executor != null) this._executor.Mcp = DjMcpRegistry.Instance;
            this.PostStatus($"MCP registry: {DjMcpRegistry.Instance.List()["count"]} enabled tool(s).");
        };
        this._startButton.Click += (_, _) => this.StartDj();
        this._stopButton.Click += (_, _) => this.StopDj();
        this._sendButton.Click += (_, _) => this.SendInput();
        this._input.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            if (e.Shift) return; // Shift+Enter = newline
            e.SuppressKeyPress = true;
            this.SendInput();
        };
        this._input.TextChanged += (_, _) => this._sendButton.Enabled = this._agent != null;

        FormClosing += (_, _) =>
        {
            this.SaveSettings();
            this.StopDj();
        };
        Disposed += (_, _) =>
        {
            lock (ActiveDialogsGate) ActiveDialogs.Remove(this);
        };

        this.LoadSettings();
        lock (ActiveDialogsGate) ActiveDialogs.Add(this);
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Padding = new Padding(10) };
        root.ColumnStyles.Add(new(SizeType.Percent, 50));
        root.ColumnStyles.Add(new(SizeType.Percent, 50));
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.Percent, 100));
        root.RowStyles.Add(new(SizeType.Absolute, 96));
        root.RowStyles.Add(new(SizeType.Absolute, 24));

        var connection = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 3 };
        connection.ColumnStyles.Add(new(SizeType.Absolute, 90));
        connection.ColumnStyles.Add(new(SizeType.Percent, 100));
        connection.Controls.Add(new Label { Text = "Server URL", AutoSize = true }, 0, 0);
        connection.Controls.Add(this._serverUrl, 1, 0);
        connection.Controls.Add(new Label { Text = "API key", AutoSize = true }, 0, 1);
        connection.Controls.Add(this._apiKey, 1, 1);
        connection.Controls.Add(new Label { Text = "Model", AutoSize = true }, 0, 2);
        var modelPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        modelPanel.Controls.Add(this._model);
        modelPanel.Controls.Add(this._testButton);
        connection.Controls.Add(modelPanel, 1, 2);
        root.Controls.Add(connection, 0, 0);
        root.SetColumnSpan(connection, 2);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        actions.Controls.Add(this._keepContext);
        actions.Controls.Add(this._continueTurns);
        actions.Controls.Add(this._nativeTools);
        actions.Controls.Add(this._compactTools);
        actions.Controls.Add(this._mcpToolsButton);
        actions.Controls.Add(this._feedbackButton);
        actions.Controls.Add(this._copyToolLogButton);
        actions.Controls.Add(this._clearToolLogButton);
        actions.Controls.Add(this._copyChatButton);
        actions.Controls.Add(this._clearChatButton);
        actions.Controls.Add(this._saveRofmlButton);
        actions.Controls.Add(this._openRofmlButton);
        actions.Controls.Add(new Label { Text = "LLM audio Hz", AutoSize = true });
        actions.Controls.Add(this._audioRate);
        actions.Controls.Add(this._downsampleAudio);
        actions.Controls.Add(this._monoAudio);
        actions.Controls.Add(this._lockAudio);
        actions.Controls.Add(this._startButton);
        actions.Controls.Add(this._stopButton);
        root.Controls.Add(actions, 0, 1);
        root.SetColumnSpan(actions, 2);

        var chatPanel = new Panel { Dock = DockStyle.Fill };
        chatPanel.Controls.Add(this._chat);
        root.Controls.Add(chatPanel, 0, 2);
        var logPanel = new Panel { Dock = DockStyle.Fill };
        logPanel.Controls.Add(this._toolLog);
        root.Controls.Add(logPanel, 1, 2);

        var callbar = new Panel { Dock = DockStyle.Fill };
        var inputRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 56, AutoScroll = false };
        var inputHost = new Panel { Width = 880, Height = 52 };
        this._input.Dock = DockStyle.Fill;
        inputHost.Controls.Add(this._input);
        inputRow.Controls.Add(inputHost);
        inputRow.Controls.Add(this._sendButton);
        callbar.Controls.Add(this._suggestions);
        callbar.Controls.Add(inputRow);
        root.Controls.Add(callbar, 0, 3);
        root.SetColumnSpan(callbar, 2);

        root.Controls.Add(this._status, 0, 4);
        root.SetColumnSpan(this._status, 2);
        Controls.Add(root);
    }

    private void StartDj()
    {
        if (this._agent != null) return;
        WindowMain? main = WindowMain.Instance;
        if (main == null || main.IsDisposed)
        {
            MessageBox.Show(this, "WindowMain is not available.", "LLM DJ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        this._rofml ??= new DjRoFmlLogger();
        DjRoFmlLogger rofml = this._rofml;
        rofml.Write("CONFIG", $"server={this._serverUrl.Text} model={this._model.Text} " +
                              $"compact={this._compactTools.Checked} continueUntilDone={this._continueTurns.Checked} " +
                              $"audio={this.GetAudioDefaults()}");
        DjAudioDefaults audio = this.GetAudioDefaults();
        var client = new DjChatClient(this._serverUrl.Text, this._model.Text)
        {
            ApiKey = LlamaHttp.NormalizeApiKey(this._apiKey.Text),
            PreferNativeTools = this._nativeTools.Checked,
            AudioDefaults = audio,
            Logger = line => { this.PostLog(line); rofml.Write("CLIENT", line); }
        };
        var executor = new LlmDjToolExecutor(main, client, (level, text) =>
            {
                this.PostLog($"{level}: {text}");
                rofml.Write("EXEC", $"{level}: {text}");
            },
            (prompt, choices) => this.ShowSuggestions(prompt, choices))
        {
            AudioDefaults = audio,
            Mcp = DjMcpRegistry.Instance
        };
        var agent = new LlmDjAgent(client, executor, (level, text) =>
        {
            this.PostLog($"{level}: {text}");
            rofml.Write("AGENT", $"{level}: {text}");
        })
        {
            KeepContext = this._keepContext.Checked,
            UseCompactTools = this._compactTools.Checked,
            ContinueUntilDone = this._continueTurns.Checked
        };
        agent.SetAudioDefaults(audio);
        this._client = client;
        this._executor = executor;
        agent.Message += (role, text) =>
        {
            this.PostChat(role, text);
            rofml.Write($"CHAT/{role}", text);
        };
        agent.StreamingChunk += chunk => this.PostChunk(chunk);
        agent.StreamingDone += () => this.PostStreamDone();
        agent.ToolExecuted += (name, args, result) =>
        {
            this.PostLog($"TOOL {name}({args}) => {Truncate(result)}");
            rofml.Write("TOOL", $"{name} args={args} result={result}");
        };

        this._agent = agent;
        agent.Start();
        this._startButton.Enabled = false;
        this._stopButton.Enabled = true;
        this._sendButton.Enabled = true;
        this.PostChat("system", "DJ connected. Fast q protocol: q(seq=\"l; s\") inspects, q(seq=\"h t1 40; h t2 70\") cuts in parallel. " + audio.Describe());
        agent.Enqueue("In one sentence, introduce yourself. Then call q(seq=\"l; s\") to inspect tracks and transport.");
    }

    private void StopDj()
    {
        LlmDjAgent? agent = this._agent;
        this._agent = null;
        this._client = null;
        this._executor = null;
        this._startButton.Enabled = true;
        this._stopButton.Enabled = false;
        this._sendButton.Enabled = false;
        if (agent == null) return;
        try { agent.Dispose(); }
        catch (Exception ex) { this.PostLog($"DJ stop cleanup: {ex.Message}"); }
        string snapshot = this._rofml?.Snapshot("DJ stopped") ?? DjRoFmlLogger.LatestPath;
        this.PostStatus($"DJ stopped. RoFML snapshot: {snapshot}");
    }

    private void SendInput()
    {
        LlmDjAgent? agent = this._agent;
        if (agent == null) return;
        string text = this._input.Text.Trim();
        this._input.Clear();
        if (text.Length == 0)
        {
            // Empty send = attention ping: the DJ should check the deck and listen in briefly.
            agent.Enqueue("[system ping] Attention. Check what is playing now and listen in briefly " +
                          "(pv mix or au on the current track), then report one short line.", "(ping)");
        }
        else
        {
            agent.Enqueue(text);
        }
        this.PostStatus($"{agent.PendingMessages} message(s) queued.");
    }

    private DjAudioDefaults GetAudioDefaults()
    {
        if (!int.TryParse(this._audioRate.Text.Trim(), out int rate)) rate = 22150;
        return new DjAudioDefaults
        {
            SampleRate = rate,
            Mono = this._monoAudio.Checked,
            Downsample = this._downsampleAudio.Checked,
            LockUserSettings = this._lockAudio.Checked,
            ParallelDownmix = true
        };
    }

    private void ApplyAudioSettings()
    {
        DjAudioDefaults audio = this.GetAudioDefaults();
        if (this._client != null) this._client.AudioDefaults = audio;
        if (this._executor != null) this._executor.AudioDefaults = audio;
        if (this._agent != null)
        {
            this._agent.AudioDefaults = audio;
            this._agent.SetAudioDefaults(audio);
        }
        // The executor is reachable through the agent's tool loop; its defaults are set at connect
        // and refreshed here via the shared record held by the agent/client.
        if (this._agent != null) this.PostStatus(audio.Describe());
    }

    private async System.Threading.Tasks.Task TestConnectionAsync()
    {
        this.PostStatus("Testing connection...");
        string url = this._serverUrl.Text.Trim().TrimEnd('/');
        string key = LlamaHttp.NormalizeApiKey(this._apiKey.Text);
        try
        {
            using HttpClient client = LlamaHttp.CreateClient(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}/v1/models");
            LlamaHttp.SetBearer(request, key);
            using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                this.PostStatus($"Connection failed: HTTP {(int)response.StatusCode} {Truncate(body)}");
                return;
            }
            using JsonDocument doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out JsonElement data))
            {
                foreach (JsonElement item in data.EnumerateArray())
                {
                    string? id = null;
                    if (item.TryGetProperty("id", out JsonElement idElement)) id = idElement.GetString();
                    if (string.IsNullOrWhiteSpace(id) && item.TryGetProperty("name", out JsonElement nameElement)) id = nameElement.GetString();
                    if (!string.IsNullOrWhiteSpace(id)) ids.Add(id!);
                }
            }
            _uiContext.Post(_ =>
            {
                this._model.Items.Clear();
                foreach (string id in ids) this._model.Items.Add(id);
                if (ids.Count > 0 && !ids.Contains(this._model.Text)) this._model.Text = ids[0];
                this.PostStatus($"Connected - {ids.Count} model(s) available.");
            }, null);
        }
        catch (Exception ex)
        {
            this.PostStatus($"Connection failed: {LlamaHttp.DescribeError(ex)}");
        }
    }

    private void ShowSuggestions(string prompt, IReadOnlyList<string> choices)
    {
        if (this._disposed || this.IsDisposed) return;
        _uiContext.Post(_ =>
        {
            if (this._disposed || this.IsDisposed || this._suggestions.IsDisposed) return;
            if (!string.IsNullOrWhiteSpace(prompt)) this.PostChat("system", prompt);
            this._suggestions.Controls.Clear();
            foreach (string choice in choices.Take(6))
            {
                var button = new Button { Text = choice, AutoSize = true, MaximumSize = new Size(360, 30) };
                button.Click += (_, _) =>
                {
                    this._input.Text = choice;
                    this.SendInput();
                };
                this._suggestions.Controls.Add(button);
            }
        }, null);
    }

    private void PostChat(string role, string text)
    {
        if (this._disposed || this.IsDisposed) return;
        _uiContext.Post(_ =>
        {
            if (this._disposed || this.IsDisposed || this._chat.IsDisposed) return;
            string prefix = role switch
            {
                "user" => "YOU: ",
                "assistant" => "DJ: ",
                "system" => "SYS: ",
                _ => $"{role}: "
            };
            this._chat.AppendText(prefix + text + Environment.NewLine);
            while (this._chat.Lines.Length > 600) this._chat.Text = string.Join(Environment.NewLine, this._chat.Lines.Skip(100));
            ScrollToEnd(this._chat);
        }, null);
    }

    private void PostChunk(string chunk)
    {
        if (this._disposed || this.IsDisposed) return;
        _uiContext.Post(_ =>
        {
            if (this._disposed || this.IsDisposed || this._chat.IsDisposed) return;
            if (!this._streamLineStarted)
            {
                this._chat.AppendText("DJ: ");
                this._streamLineStarted = true;
            }
            this._chat.AppendText(chunk);
            while (this._chat.Lines.Length > 600) this._chat.Text = string.Join(Environment.NewLine, this._chat.Lines.Skip(100));
            ScrollToEnd(this._chat);
        }, null);
    }

    private void PostStreamDone()
    {
        if (this._disposed || this.IsDisposed) return;
        _uiContext.Post(_ =>
        {
            if (this._disposed || this.IsDisposed || this._chat.IsDisposed) return;
            if (!this._streamLineStarted) return;
            this._chat.AppendText(Environment.NewLine);
            this._streamLineStarted = false;
            ScrollToEnd(this._chat);
        }, null);
    }

    private void CopyText(string text, string what)
    {
        if (this._disposed || this.IsDisposed) return;
        try
        {
            _uiContext.Post(_ =>
            {
                if (this._disposed || this.IsDisposed) return;
                if (string.IsNullOrEmpty(text)) { this.PostStatus($"{what} is empty."); return; }
                Clipboard.SetText(text);
                this.PostStatus($"Copied {what} ({text.Length} chars) to clipboard.");
            }, null);
        }
        catch (Exception ex) { this.PostStatus($"Copy failed: {ex.Message}"); }
    }

    private void PostLog(string line)
    {
        if (this._disposed || this.IsDisposed) return;
        _uiContext.Post(_ =>
        {
            if (this._disposed || this.IsDisposed || this._toolLog.IsDisposed) return;
            this._toolLog.AppendText($"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
            while (this._toolLog.Lines.Length > 800) this._toolLog.Text = string.Join(Environment.NewLine, this._toolLog.Lines.Skip(200));
            ScrollToEnd(this._toolLog);
            this._status.Text = Truncate(line);
        }, null);
    }

    private void PostStatus(string text)
    {
        if (this._disposed || this.IsDisposed) return;
        _uiContext.Post(_ =>
        {
            if (this._disposed || this.IsDisposed || this._status.IsDisposed) return;
            this._status.Text = text;
            this._toolLog.AppendText($"{DateTime.Now:HH:mm:ss} {text}{Environment.NewLine}");
            ScrollToEnd(this._toolLog);
        }, null);
    }

    private static string Truncate(string text) => text.Length > 300 ? text[..300] + "…" : text;

    private static void ScrollToEnd(RichTextBox box)
    {
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.ScrollToCaret();
    }

    // ── Settings ──────────────────────────────────────────────────────────────
    private sealed class DjSettings
    {
        public string ServerUrl { get; set; } = "http://localhost:9931";
        [JsonIgnore] public string ApiKey { get; set; } = "";
        public string ProtectedApiKey { get; set; } = "";
        public string Model { get; set; } = "gemma-4";
        public bool KeepContext { get; set; } = true;
        public bool NativeTools { get; set; } = true;
        public bool CompactTools { get; set; } = true;
        public bool ContinueUntilDone { get; set; } = true;
        public int AudioSampleRate { get; set; } = 22150;
        public bool AudioDownsample { get; set; } = true;
        public bool AudioMono { get; set; } = true;
        public bool AudioUserOverride { get; set; } = true;
    }

    private void LoadSettings()
    {
        try
        {
            DjSettings settings = new();
            if (File.Exists(SettingsPath))
            {
                settings = JsonSerializer.Deserialize<DjSettings>(File.ReadAllText(SettingsPath)) ?? settings;
                if (!string.IsNullOrWhiteSpace(settings.ProtectedApiKey))
                {
                    try { settings.ApiKey = new WindowsLlmSecretProtector().Unprotect(settings.ProtectedApiKey); }
                    catch { settings.ApiKey = ""; }
                }
            }
            else
            {
                // Prefill from the Instrument Coder profile so the user only has to confirm.
                string coderPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "ModularAudience", "InstrumentCoder", "settings.json");
                if (File.Exists(coderPath))
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(coderPath));
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("ServerUrl", out var url)) settings.ServerUrl = url.GetString() ?? settings.ServerUrl;
                    if (root.TryGetProperty("Model", out var model)) settings.Model = model.GetString() ?? settings.Model;
                    if (root.TryGetProperty("ProtectedApiKey", out var key) && key.ValueKind == JsonValueKind.String)
                    {
                        try { settings.ApiKey = new WindowsLlmSecretProtector().Unprotect(key.GetString() ?? ""); }
                        catch { settings.ApiKey = ""; }
                    }
                }
            }
            this._serverUrl.Text = settings.ServerUrl;
            this._apiKey.Text = settings.ApiKey;
            if (!this._model.Items.Contains(settings.Model)) this._model.Items.Add(settings.Model);
            this._model.Text = settings.Model;
            this._keepContext.Checked = settings.KeepContext;
            this._nativeTools.Checked = settings.NativeTools;
            this._compactTools.Checked = settings.CompactTools;
            this._continueTurns.Checked = settings.ContinueUntilDone;
            this._audioRate.Text = settings.AudioSampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            this._downsampleAudio.Checked = settings.AudioDownsample;
            this._monoAudio.Checked = settings.AudioMono;
            this._lockAudio.Checked = settings.AudioUserOverride;
        }
        catch (Exception ex)
        {
            this.PostStatus($"Settings could not be loaded: {ex.Message}");
        }
    }

    private void SaveSettings()
    {
        try
        {
            var settings = new DjSettings
            {
                ServerUrl = this._serverUrl.Text,
                ProtectedApiKey = new WindowsLlmSecretProtector().Protect(LlamaHttp.NormalizeApiKey(this._apiKey.Text)),
                Model = this._model.Text,
                KeepContext = this._keepContext.Checked,
                NativeTools = this._nativeTools.Checked,
                CompactTools = this._compactTools.Checked,
                ContinueUntilDone = this._continueTurns.Checked,
                AudioSampleRate = this.GetAudioDefaults().SampleRate,
                AudioDownsample = this._downsampleAudio.Checked,
                AudioMono = this._monoAudio.Checked,
                AudioUserOverride = this._lockAudio.Checked
            };
            string? directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            this.PostStatus($"Settings could not be saved: {ex.Message}");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !this._disposed)
        {
            this._disposed = true;
            this._agent?.Dispose();
            this._agent = null;
            try { this._rofml?.Dispose(); } catch { }
            this._rofml = null;
        }
        base.Dispose(disposing);
    }
}
