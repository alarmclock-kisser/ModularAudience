using System.Text.Json.Nodes;

namespace ModularAudience.Llama.Dj;

/// <summary>
/// The complete DJ tool schema exposed to the LLM. Descriptions are deliberately explicit:
/// they are the model's only documentation for safe, effective playback and DSP control.
/// </summary>
public static class DjToolCatalog
{
    private static JsonObject Str(string description, string[]? values = null)
    {
        var o = new JsonObject { ["type"] = "string", ["description"] = description };
        if (values != null)
        {
            var a = new JsonArray();
            foreach (string v in values) a.Add(v);
            o["enum"] = a;
        }
        return o;
    }

    private static JsonObject Num(string description, double? min = null, double? max = null)
    {
        var o = new JsonObject { ["type"] = "number", ["description"] = description };
        if (min.HasValue) o["minimum"] = min.Value;
        if (max.HasValue) o["maximum"] = max.Value;
        return o;
    }

    private static JsonObject Int(string description, int? min = null, int? max = null)
    {
        var o = new JsonObject { ["type"] = "integer", ["description"] = description };
        if (min.HasValue) o["minimum"] = min.Value;
        if (max.HasValue) o["maximum"] = max.Value;
        return o;
    }

    private static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject Arr(string description, JsonObject items) => new()
    {
        ["type"] = "array",
        ["description"] = description,
        ["items"] = items
    };

    private static JsonObject Obj(string description) => new()
    {
        ["type"] = "object",
        ["description"] = description,
        ["additionalProperties"] = true
    };

    private static JsonObject Schema(JsonObject properties, params string[] required)
    {
        var p = new JsonObject();
        foreach (var kv in properties) p[kv.Key] = kv.Value?.DeepClone();
        var schema = new JsonObject { ["type"] = "object", ["properties"] = p };
        if (required.Length > 0)
        {
            var r = new JsonArray();
            foreach (string name in required) r.Add(name);
            schema["required"] = r;
        }
        return schema;
    }

    /// <summary>Adds model-controllable audio quality toward the LLM. User lock may override these.</summary>
    private static JsonObject AudioSchema(JsonObject properties, params string[] required)
    {
        properties["sample_rate"] = Num("Hz: 8000-48000 (e.g. 8000, 16000, 22150, 44100, 48000). Lower = faster, less detail. User setting may override.", 8000, 48000);
        properties["mono"] = Bool("Downmix to mono (halves payload). User setting may override.");
        properties["channels"] = Int("1 = mono, 2 = stereo. Only used when 'mono' is absent.", 1, 2);
        return Schema(properties, required);
    }

    private static JsonObject VoiceSchema(params string[] required) => Schema(new JsonObject
    {
        ["text"] = Str("The exact words to speak aloud."),
        ["language"] = Str("Pronunciation language, e.g. English, German, French, Spanish, Beatboxing.", ["English", "German", "French", "Spanish", "Italian", "Chinese", "Japanese", "Turkish", "Arabic", "Russian", "AnimalCrossing", "Beatboxing"]),
        ["use_windows_speech"] = Bool("Use Windows SAPI instead of the local synth (English/German, speed >= 0.5)."),
        ["beep_for_unsupported_sounds"] = Bool("Beep for unsupported phonemes."),
        ["speed"] = Num("Speaking rate 0.25-4. Default 1.", 0.25, 4),
        ["sample_rate"] = Int("Output sample rate 8000-192000. Default 44100.", 8000, 192000),
        ["channels"] = Int("1 = mono, 2 = stereo. Default 1.", 1, 2),
        ["voice_name"] = Str("Voice preset name, e.g. 'Adult Female'."),
        ["base_pitch_hz"] = Num("Fundamental pitch in Hz, 20 to <20% of sample rate.", 20),
        ["formant_scale"] = Num("Vocal tract scaling 0-3. Default 1.", 0.01, 3),
        ["breathiness"] = Num("Breath noise 0-1.", 0, 1),
        ["roughness"] = Num("Roughness 0-1.", 0, 1),
        ["vibrato_cents"] = Num("Vibrato depth 0-200 cents.", 0, 200),
        ["vibrato_hz"] = Num("Vibrato speed 0-40 Hz.", 0, 40),
        ["voicing"] = Num("Voiced fraction 0-1.", 0, 1),
        ["noise"] = Num("Noise level 0-1.", 0, 1),
        ["singing"] = Bool("Use singing mode."),
        ["question"] = Str("Short question about the rendered voice audio."),
        ["duration_seconds"] = Num("Preview length 2-12 seconds. Default 8.", 2, 12)
    }, required);

    private static DjToolDefinition Tool(string name, string description, JsonObject schema, params string[] aliases) =>
        new(name, description, schema) { Aliases = new HashSet<string>(aliases, StringComparer.OrdinalIgnoreCase) };

    public const string CompactGrammar = """
        Q PROTOCOL - one call schedules a whole mini-set. Ops run in PARALLEL from the same timeline.
        q(seq, at_ms=0, parallel=true). Separate ops with ; or newline. Prefix one op with +MS to offset it;
        w MS advances the shared cursor for later ops.
        TRACKS: prefer the short ref from l (t1, t2, ... = 1-based queue position) or index 0,1,2...
        Names are fuzzy-matched: brackets, tags, special chars and umlauts need not be exact. Never invent ids.
        After a tool call, continue with the next NEW action if needed; otherwise reply with one short line. Never repeat a call unchanged.

        OP CODES (case-insensitive):
        h|hold|cut TRACK MS       timed pause + resume (shorthand: TRACK:MS). Several pairs in one op are allowed.
        p|pause TRACK             pause now.      r|resume TRACK        resume now.     st|stop TRACK
        pl|play TRACK [@SEC] [+MS] start now.     sp TRACK +MS [@SEC]  scheduled start
        n|nudge TRACK PERCENT [MS]                v|speed TRACK FACTOR [HOLD_MS]  (VARISPEED/pitch only)
        ts|stretch TRACK bpm TARGET [from OLD_BPM] [threads N] [now|queue|preview]  (V1 TIME stretch, no pitch change, channeled, half threads default)
        itb TARGET [tag|notag] [scan|noscan] [threads N] [delay MS] [step MS] [offset MS]  (persistent import target BPM policy)
        rel TRACK [DELAY_MS] [CYCLES] [STEP_MS] [OFFSET_MS]  (preload + V1 stretch to target + release playback on exact ms timeline)
        vol TRACK 0..1 [FADE_MS]                  seek TRACK SEC|4b
        sy|sync MASTER TARGET[,TARGET...] [nudge|pausing|both] [MS]
        next TRACK | ord TRACK,TRACK,... | pre TRACK | x SEC (crossfade) | cd on|off
        c|say TEXT (one short comment) | s|state | l|list | w MS
        au|listen TRACK [@SEC] [SECONDS] [RATE] [mono|stereo] QUESTION  (short audio window; user quality setting may override)
        vo|speak TEXT [key=value ...]  (say it aloud via VocalSynth: speed=1.1 voice=Adult_Female pitch=195 lang=German win=0 sing=0)
        pv|preview [last|voice|mix] [SECONDS] [RATE] [mono|stereo] QUESTION  (cheap audio feedback on last/voice/mix; cached, no re-extraction)

        EXAMPLES (copy the shape, replace ids with real ones from l):
        q(seq="h t1 40; h t2 70; h t3 10")
          -> all three tracks pause immediately, then each resumes after its own 40/70/10 ms.
        q(seq="h t1 40 t2 70 t3 10; c Cutting all three, then back in.")
        q(seq="+0 h t1 40; +80 p t2; +120 r t2; pl t3 @16 +500")
        q(seq="l; s")  -> inspect tracks and transport in one call.
        q(seq="vo Intro coming up in three, two, one speed=1.1; pv last Does that sound right?")
        q(seq="v t1 1.0; ts t1 bpm 175 from 140")  -> undo varispeed, then real V1 time stretch to 175 BPM
        """;

    private static readonly DjToolDefinition QTool = Tool("q",
        "One call schedules many parallel timed DJ ops. seq='?' returns full grammar. Use tN/index from l. " +
        "Ops: h TRACK MS | p/r/st TRACK | pl/sp TRACK @SEC | n TRACK PCT MS | v TRACK FACTOR | vol TRACK 0..1 | " +
        "sy MASTER TARGETS | ord/next/pre TRACK | x SEC | cd on/off | c TEXT | l | s | w MS | +MS offset. " +
        "ts TRACK bpm TARGET [from OLD_BPM] = V1 TIME stretch (no pitch change, channeled, half threads). " +
        "v TRACK FACTOR = varispeed ONLY; reset v TRACK 1.0 before a time stretch. " +
        "itb TARGET = persistent import BPM policy (tag first, scanned fallback). rel TRACK DELAY CYCLES STEP OFFSET = preload+V1-stretch then release on an exact ms timeline. " +
        "au TRACK [@SEC] [SEC] [RATE] [mono|stereo] QUESTION listens to a short window (user quality settings may override). " +
        "vo TEXT [key=value...] speaks aloud through VocalSynth (speed, voice, pitch, lang, win, sing). " +
        "pv [last|voice|mix] [SEC] [RATE] [mono|stereo] QUESTION gives cheap audio feedback on the last sound.",
        Schema(new JsonObject
        {
            ["seq"] = Str("Compact command sequence. See description for the op grammar."),
            ["at_ms"] = Int("Base offset from now in ms. Default 0."),
            ["parallel"] = Bool("Schedule all ops from the same timeline. Default true; use +MS or w for offsets.")
        }, "seq"), "bulk", "batch", "ops", "macro");

    /// <summary>
    /// One tiny schema instead of dozens: discover tool names, fetch one schema on demand,
    /// then call it. The full definitions live in DjMcpRegistry, not in the system prompt.
    /// </summary>
    private static readonly DjToolDefinition McpTool = Tool("mcp",
        "Dynamic tool registry (in-process MCP). op='list' returns enabled tool names; op='schema' name='...' returns one tool's full parameters; op='call' name='...' arguments={...} executes it. Use q for fast DJ ops; use mcp for extra DSP/import tools without loading all schemas.",
        Schema(new JsonObject
        {
            ["op"] = Str("list | schema | call.", ["list", "schema", "call"]),
            ["name"] = Str("Tool name for schema/call (aliases accepted)."),
            ["filter"] = Str("Optional name/description filter for list."),
            ["arguments"] = Obj("Arguments object for op='call'.")
        }, "op"), "mcptools", "registry");

    private static readonly DjToolDefinition HelpTool = Tool("help",
        "Returns compact Q grammar or the full schema of any tool. Use help(what=\"q\") first if unsure.",
        Schema(new JsonObject { ["what"] = Str("Tool name, 'q' or 'compact'.") }), "?");

    private static readonly Dictionary<string, string> ToolAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["q"] = "q", ["bulk"] = "q", ["batch"] = "q", ["ops"] = "q", ["macro"] = "q",
        ["mcp"] = "mcp", ["mcptools"] = "mcp", ["registry"] = "mcp",
        ["agent_feedback"] = "agent_feedback", ["ask_copilot"] = "agent_feedback",
        ["dev_feedback"] = "agent_feedback", ["agent_report"] = "agent_feedback",
        ["help"] = "help", ["?"] = "help",
        ["d"] = "describe_tool", ["desc"] = "describe_tool", ["describe"] = "describe_tool",
        ["c"] = "comment", ["say"] = "comment",
        ["vo"] = "speak", ["voice"] = "speak", ["speak_out"] = "speak", ["vocal"] = "speak",
        ["pv"] = "preview_last", ["fb"] = "preview_last", ["feedback"] = "preview_last", ["preview"] = "preview_last",
        ["pv_voice"] = "preview_voice", ["voice_preview"] = "preview_voice",
        ["pvm"] = "preview_mix", ["mix_preview"] = "preview_mix",
        ["s"] = "get_playback_state", ["state"] = "get_playback_state", ["status"] = "get_playback_state",
        ["l"] = "list_playlist_tracks", ["list"] = "list_playlist_tracks",
        ["info"] = "get_track_info", ["analysis"] = "get_track_analysis",
        ["au"] = "listen_to_track", ["listen"] = "listen_to_track", ["audio"] = "listen_to_track", ["hear"] = "listen_to_track",
        ["pl"] = "play_track", ["play"] = "play_track", ["start"] = "play_track",
        ["p"] = "pause_track", ["pause"] = "pause_track",
        ["r"] = "resume_track", ["resume"] = "resume_track", ["go"] = "resume_track",
        ["st"] = "stop_track", ["stop"] = "stop_track",
        ["h"] = "toggle_track_pause", ["cut"] = "toggle_track_pause", ["hold"] = "toggle_track_pause",
        ["seek"] = "seek_track", ["jump"] = "seek_track",
        ["vol"] = "set_track_volume", ["volume"] = "set_track_volume",
        ["n"] = "nudge_track", ["nudge"] = "nudge_track",
        ["v"] = "varispeed_track", ["speed"] = "varispeed_track",
        ["sy"] = "sync_tracks", ["sync"] = "sync_tracks",
        ["syncer"] = "set_syncer",
        ["x"] = "set_crossfade", ["xfade"] = "set_crossfade", ["crossfade"] = "set_crossfade",
        ["cd"] = "set_countdown",
        ["next"] = "set_next_track", ["nx"] = "set_next_track",
        ["ord"] = "reorder_queue", ["order"] = "reorder_queue",
        ["pre"] = "preload_track", ["preload"] = "preload_track",
        ["stretch"] = "stretch_track", ["ts"] = "stretch_track", ["time"] = "stretch_track", ["timestretch"] = "stretch_track",
        ["itb"] = "set_import_target_bpm", ["importbpm"] = "set_import_target_bpm", ["targetbpm"] = "set_import_target_bpm",
        ["rel"] = "load_and_release", ["release"] = "load_and_release",
        ["pitch"] = "pitch_shift_track", ["fx"] = "apply_effect",
        ["bpm"] = "scan_bpm", ["key"] = "scan_key"
    };

    /// <summary>Minimal tool profile: one tiny schema instead of forty, used by default for speed.</summary>
    public static IReadOnlyList<DjToolDefinition> Compact { get; } = [QTool, McpTool];

    public static IReadOnlyList<DjToolDefinition> All { get; } = Build();

    public static string Resolve(string? name)
    {
        string key = (name ?? "").Trim();
        return ToolAliases.TryGetValue(key, out string? canonical) ? canonical : key;
    }

    public static IEnumerable<string> AllNames => All.SelectMany(t => new[] { t.Name }.Concat(t.Aliases))
        .Concat(ToolAliases.Keys).Distinct(StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string? name) => Find(name) != null;

    private static IReadOnlyList<DjToolDefinition> Build() => new[]
    {
        // ── Fast path / documentation ─────────────────────────────────────────
        QTool,
        McpTool,
        HelpTool,

        Tool("agent_feedback",
            "Ask the developer a question, report a tool/protocol problem, or suggest a missing tool. Entries are persisted as JSONL and exported as a Copilot-ready Markdown review prompt. Use kind='ask' for clarification, 'report' for a concrete problem (include tool + timing_ms), 'suggest' for a capability you need.",
            Schema(new JsonObject
            {
                ["kind"] = Str("ask | report | suggest.", ["ask", "report", "suggest"]),
                ["message"] = Str("The question, problem report or suggestion itself."),
                ["tool"] = Str("Related tool name, if any."),
                ["context"] = Str("Short context: what you tried and what happened."),
                ["suggestion"] = Str("Concrete fix or missing tool you would like."),
                ["timing_ms"] = Num("Measured timing if relevant.", 0)
            }, "kind", "message"), "ask_copilot", "dev_feedback", "agent_report"),

        // ── Documentation / chat ───────────────────────────────────────────────
        Tool("describe_tool",
            "Returns the full description, parameter schema and a usage example for one DJ tool. Call this whenever you are unsure about a tool's parameters or semantics before using it.",
            Schema(new JsonObject
            {
                ["tool_name"] = Str("Exact tool name to describe.")
            }, "tool_name")),

        Tool("comment",
            "Send a short commentary line to the user's DJ chat log. Use this to narrate what you are doing and why (e.g. 'Bringing track B in at 124 BPM, aligning downbeats'). Keep it under 200 characters.",
            Schema(new JsonObject
            {
                ["text"] = Str("Commentary text for the user."),
                ["level"] = Str("Severity/tone.", ["info", "tip", "warning"])
            }, "text")),

        Tool("speak",
            "Speaks a short line aloud through VocalSynth on a dedicated output (playlist decks are not affected). Use when the DJ should say something out loud. All voice parameters are optional; keep text short (one sentence). The result includes a 'preview' hint; call pv/preview_last to hear it yourself.",
            VoiceSchema("text"), "vo", "voice", "speak_out"),

        Tool("preview_voice",
            "Renders a proposed DJ voice line and sends the short WAV back to you for a quick self-check WITHOUT playing it aloud. Omit text to reuse the last spoken line. Short and cached; the user audio-quality setting may override sample_rate/mono.",
            VoiceSchema(), "pv_voice", "voice_preview"),

        Tool("preview_last",
            "Sends the cached last audio preview (voice, mix or track window) back to you for on-request feedback. No re-extraction, no extra DSP - the cheapest way to check what you just produced or heard.",
            Schema(new JsonObject
            {
                ["source"] = Str("Optional filter: auto, voice, mix or track.", ["auto", "voice", "mix", "track"]),
                ["question"] = Str("Short question about the cached audio.")
            }), "pv", "fb", "feedback", "preview"),

        Tool("preview_mix",
            "Creates a very short current-mix preview WAV and sends it back for fast feedback. Kept short by default (6 s); user audio-quality setting may override rate/channels.",
            AudioSchema(new JsonObject
            {
                ["duration_seconds"] = Num("2-10 seconds. Default 6.", 2, 10),
                ["question"] = Str("Short question about the mix preview.")
            }), "pvm", "mix_preview"),

        Tool("show_callbar",
            "Displays suggested follow-up commands in the DJ callbar so the user can quickly answer or trigger an action. Use after asking the user a question.",
            Schema(new JsonObject
            {
                ["prompt"] = Str("Short question or instruction shown above the choices."),
                ["choices"] = Arr("Up to 6 short clickable command texts.", Str("Command text"))
            }, "prompt")),

        // ── State / information ────────────────────────────────────────────────
        Tool("get_playback_state",
            "Returns the current playlist transport state: playing/paused, current track, position and duration in seconds, BPM, syncer states, crossfade duration and countdown.",
            Schema(new JsonObject())),

        Tool("list_playlist_tracks",
            "Lists all queued tracks with index (0-based), ref (t1, t2... - short 1-based handle to use in later calls), id, display name, path, BPM, key, duration, prepared flag and playing state. Always use ref or index for track parameters; names are fuzzy-matched too. Call this first to pick a track.",
            Schema(new JsonObject
            {
                ["include_metadata"] = Bool("Read metadata from disk when not cached (slower). Default true.")
            })),

        Tool("get_track_info",
            "Returns detailed info for ONE track: id, name, path, BPM (tag and scanned), musical key, duration, sample rate, channels, stretch factor, volume, playback state, position, loop points and RMS/peak. track_id accepts the short id shown by list_playlist_tracks, a GUID, a file name or a full path.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id, short id, file name or path.")
            }, "track_id")),

        Tool("get_active_decks",
            "Returns all currently active/playing decks (playlist tracks plus open track-view tracks) with id, name, BPM, position, volume, rate factors and whether they can be directly controlled.",
            Schema(new JsonObject())),

        Tool("get_sync_status",
            "Returns whether the nudging syncer and the pausing syncer are active, and which tracks they currently control.",
            Schema(new JsonObject())),

        Tool("get_track_analysis",
            "Returns numeric analysis of a track: BPM, key, duration, RMS, peak amplitude and detected beat-grid info without sending audio to the LLM.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to analyze.")
            }, "track_id")),

        // ── Audio listening / LLM analysis ─────────────────────────────────────
        Tool("listen_to_track",
            "Sends a short WAV window of ONE track to the audio-capable LLM and returns its answer. Use this to actually hear material before deciding. Recommended 8-15 seconds; never send whole tracks. Ask a specific question, e.g. 'Where does the first kick land and is it a downbeat?'",
            AudioSchema(new JsonObject
            {
                ["track_id"] = Str("Track to listen to."),
                ["start_seconds"] = Num("Start of the window in seconds. Use -1 for the track's current playback position.", -1),
                ["duration_seconds"] = Num("Window length; clamp to 2-30 seconds.", 2, 30),
                ["question"] = Str("Question for the audio LLM.")
            }, "track_id", "question")),

        Tool("listen_to_mix",
            "Mixes all currently active/playing tracks into a short WAV window and sends it to the audio LLM. Use to check whether kicks/transients clash or whether the blend sounds good.",
            AudioSchema(new JsonObject
            {
                ["duration_seconds"] = Num("Window length 2-20 seconds.", 2, 20),
                ["question"] = Str("Question about the current mix.")
            }, "question")),

        Tool("analyze_track_elements",
            "Asks the audio LLM which prominent elements a track contains (kick, snare, hats, vocals, bass, synths, fx) using a short audio window.",
            AudioSchema(new JsonObject
            {
                ["track_id"] = Str("Track to analyze."),
                ["start_seconds"] = Num("Window start; -1 = current position.", -1),
                ["duration_seconds"] = Num("2-30 seconds.", 2, 30)
            }, "track_id")),

        Tool("assess_harmonic_compatibility",
            "Asks the audio LLM whether two tracks are harmonically compatible (musical key / tonal clash) using short windows of both tracks. Returns the model's verdict.",
            AudioSchema(new JsonObject
            {
                ["track_a"] = Str("First track id."),
                ["track_b"] = Str("Second track id."),
                ["duration_seconds"] = Num("2-20 seconds per track.", 2, 20)
            }, "track_a", "track_b")),

        Tool("evaluate_ensemble_sync",
            "Asks the audio LLM to listen to the current mix and report whether kicks/transients are aligned or clashing, plus a concrete correction suggestion.",
            AudioSchema(new JsonObject
            {
                ["duration_seconds"] = Num("2-20 seconds.", 2, 20)
            })),

        Tool("suggest_mix_in_point",
            "Asks the audio LLM for a concrete mix-in timestamp (seconds) of the upcoming track against the currently playing target, based on short audio windows of both.",
            AudioSchema(new JsonObject
            {
                ["target_track"] = Str("Currently playing target track id."),
                ["upcoming_track"] = Str("Upcoming track id.")
            }, "target_track", "upcoming_track")),

        Tool("generate_break_pattern",
            "Asks the audio LLM for a step grid of the rhythm in a track. Returns a JSON array of 0/1 values, length 'steps'.",
            AudioSchema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["steps"] = Int("Number of steps (8/16/32).", 4, 64),
                ["start_seconds"] = Num("Window start.", 0),
                ["duration_seconds"] = Num("2-30 seconds.", 2, 30)
            }, "track_id")),

        // ── Playback / timing / set ordering ───────────────────────────────────
        Tool("play_track",
            "Starts a specific queued track immediately (moves it to the next queue slot, skips the current one if necessary and starts playback). Prefer this over generic play/pause when you want a particular track. Optionally seek to a position or delay the start.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to start."),
                ["at_seconds"] = Num("Seek to this position before playing. Default 0.", 0),
                ["start_delay_ms"] = Int("Wait this many milliseconds before starting. Default 0.", 0, 60000)
            }, "track_id")),

        Tool("pause_track",
            "Pauses one specific track without advancing the playlist queue.",
            Schema(new JsonObject { ["track_id"] = Str("Track to pause.") }, "track_id")),

        Tool("resume_track",
            "Resumes one specific paused track.",
            Schema(new JsonObject { ["track_id"] = Str("Track to resume.") }, "track_id")),

        Tool("stop_track",
            "Stops one specific track and resets its playback position/rate.",
            Schema(new JsonObject { ["track_id"] = Str("Track to stop.") }, "track_id")),

        Tool("toggle_track_pause",
            "Performs a timed pause/resume 'cut' on a track: pause for hold_ms, then resume. Use for rhythmic stutters and to drop a beat. Returns immediately; the timing is scheduled.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to cut."),
                ["hold_ms"] = Int("How long the track stays paused, 20-4000 ms.", 20, 4000),
                ["repeat"] = Int("Number of cut repetitions. Default 1.", 1, 16)
            }, "track_id", "hold_ms")),

        Tool("seek_track",
            "Jumps a track to a position in seconds (or, when 'unit' is beats, to a beat index at its current BPM).",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to seek."),
                ["position"] = Num("Position in seconds or beats.", 0),
                ["unit"] = Str("seconds or beats.", ["seconds", "beats"])
            }, "track_id", "position")),

        Tool("set_track_volume",
            "Sets a track's playback volume 0..1. Use for mixing: e.g. fade the outgoing track down while the incoming track comes up.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["volume"] = Num("0 = silence, 1 = full.", 0, 1),
                ["fade_ms"] = Int("Optional linear ramp duration in ms (0 = instant).", 0, 30000)
            }, "track_id", "volume")),

        Tool("set_loop",
            "Enables or disables a loop region on a track. Use to repeat a bar/phrase while preparing the next track.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["enabled"] = Bool("True to enable, false to disable the loop."),
                ["start_seconds"] = Num("Loop start in seconds.", 0),
                ["end_seconds"] = Num("Loop end in seconds (> start).", 0)
            }, "track_id", "enabled")),

        Tool("nudge_track",
            "Short-term playback-rate nudge for beat alignment: changes the track speed by 'percent' for duration_ms, then restores it. Positive speeds up, negative slows down. Prefer small values (0.5-3%).",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to nudge."),
                ["percent"] = Num("Speed offset in percent, e.g. 1.5 = 1.5% faster.", -20, 20),
                ["duration_ms"] = Int("Nudge length 20-5000 ms.", 20, 5000)
            }, "track_id", "percent")),

        Tool("varispeed_track",
            "On-the-fly varispeed: sets a track's playback sample-rate factor immediately (fast, no offline render). speed_factor 1.02 = 2% faster/higher, 0.98 = slower/lower. Use hold_ms to auto-restore, or 0 to keep it until changed. This is the fastest tempo tool.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["speed_factor"] = Num("Playback rate factor, 0.5-2.0.", 0.5, 2),
                ["hold_ms"] = Int("Auto-restore after this many ms; 0 = keep until reset.", 0, 600000),
                ["ramp_ms"] = Int("Optional smooth ramp over ms; 0 = instant.", 0, 5000)
            }, "track_id", "speed_factor")),

        Tool("sync_tracks",
            "Aligns several tracks to a master. mode 'nudge' uses the rate-nudging syncer, 'pausing' uses the pulse-pause syncer, 'both' enables both briefly. align_to 'downbeat' aligns bar starts, 'current' aligns current phase. Runs for duration_ms then stops temporary syncers.",
            Schema(new JsonObject
            {
                ["master_track_id"] = Str("Reference track id (usually the currently playing track)."),
                ["target_track_ids"] = Arr("Tracks to align to the master.", Str("Track id")),
                ["mode"] = Str("nudge, pausing or both.", ["nudge", "pausing", "both"]),
                ["align_to"] = Str("downbeat, start or current.", ["downbeat", "start", "current"]),
                ["offset_ms"] = Int("Intentional offset of targets after the master, ms.", -4000, 4000),
                ["duration_ms"] = Int("How long to run temporary sync, 100-60000 ms.", 100, 60000)
            }, "master_track_id", "target_track_ids")),

        Tool("set_syncer",
            "Turns the persistent nudging or pausing playback syncer ON or OFF for all active tracks, like the app's syncer hotkey. Use 'auto' for all currently playing tracks or pass explicit track ids.",
            Schema(new JsonObject
            {
                ["mode"] = Str("Which syncer to control.", ["nudging", "pausing"]),
                ["enabled"] = Bool("True = start, false = stop."),
                ["track_ids"] = Arr("Optional explicit track ids; empty = all playing tracks.", Str("Track id")),
                ["max_nudge_factor"] = Num("For nudging: max correction factor (default 0.05).", 0.001, 0.2)
            }, "mode", "enabled")),

        Tool("set_crossfade",
            "Sets the playlist crossfade duration in seconds (0 disables crossfade).",
            Schema(new JsonObject { ["seconds"] = Num("Crossfade duration 0-30 s.", 0, 30) }, "seconds")),

        Tool("set_countdown",
            "Enables or disables the 5-second countdown before a playlist track starts.",
            Schema(new JsonObject { ["enabled"] = Bool("True = countdown on.") }, "enabled")),

        Tool("reorder_queue",
            "Rewrites the upcoming playlist order to the given sequence of track ids. The currently playing track stays protected. Use this to build and continuously refine the DJ set order.",
            Schema(new JsonObject
            {
                ["ordered_track_ids"] = Arr("Full desired order of upcoming tracks (ids, short ids or file names).", Str("Track id"))
            }, "ordered_track_ids")),

        Tool("set_next_track",
            "Moves one specific queued or preloaded track into the next-play slot without starting playback yet.",
            Schema(new JsonObject { ["track_id"] = Str("Track to play next.") }, "track_id")),

        Tool("enqueue_track",
            "Adds a track to the playlist (from the loaded tracks / prepared cache) either next or at the end.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id, file name or path to enqueue."),
                ["position"] = Str("next or last.", ["next", "last"])
            }, "track_id")),

        Tool("schedule_play",
            "Starts a track at a precise future time: either after delay_ms or at a UTC ISO timestamp. Use for timed sync of a mix-in; combine with seek_track and varispeed_track.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to start."),
                ["delay_ms"] = Int("Delay from now in ms (ignored when at_utc is given).", 0, 600000),
                ["at_utc"] = Str("Optional ISO-8601 UTC timestamp."),
                ["at_seconds"] = Num("Seek to this position when it starts.", 0)
            }, "track_id")),

        Tool("preload_track",
            "Prepares (preloads) a queued track into the playlist cache so it can start instantly later. Call this ahead of time for tracks you plan to mix in.",
            Schema(new JsonObject { ["track_id"] = Str("Track to preload.") }, "track_id")),

        // ── Offline DSP ────────────────────────────────────────────────────────
        Tool("stretch_track",
            "TIME STRETCH (NOT varispeed/pitch change) via TimeStretcher V1 channel-parallel pipeline, using HALF the system threads by default. Provide EITHER target_bpm (recommended; override initial_bpm if the track BPM is stale) OR factor (duration multiplier: <1 faster/shorter, >1 slower/longer). 'v' is only varispeed and must be reset to 1.0 separately. mode 'queue' = non-destructive preprocessing at next playback (best for DJing); 'now' = immediate clone+swap; 'preview'/'clone' = render without touching the original. Exact ms timings are returned in result.timing_ms and as an execution_report.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to stretch."),
                ["target_bpm"] = Num("Desired BPM. Ignored when factor is given.", 20, 400),
                ["initial_bpm"] = Num("Optional override for the source BPM (default: track BPM or scanned BPM).", 20, 400),
                ["factor"] = Num("Optional duration multiplier instead of target_bpm, e.g. 0.923 = +8.3% tempo.", 0.25, 4),
                ["chunk_size"] = Int("FFT chunk size, 8192 recommended.", 1024, 65536),
                ["overlap"] = Num("Window overlap 0.2-0.9, 0.5 recommended.", 0.1, 0.95),
                ["channeled"] = Bool("Use V1 channeled async pipeline. Default true."),
                ["offload"] = Bool("Disk-backed offload for very long tracks. Default false."),
                ["threads"] = Int("V1 worker threads. Default = half of system cores.", 1, 128),
                ["normalize"] = Num("Normalize amplitude 0..1; 0 disables.", 0, 1),
                ["rms_match"] = Bool("Preserve RMS loudness. Default true."),
                ["mode"] = Str("queue = next playback (default), now = immediate swap, preview/clone = render only.", ["queue", "now", "preview", "clone"])
            }, "track_id"), "ts", "time", "timestretch"),

        Tool("set_import_target_bpm",
            "Sets a persistent target BPM policy for IMPORTED/loaded tracks. Tag BPM is preferred by default; if missing, scanned BPM is used, and optionally a runtime BeatScanner scan. Uses the SAME V1 channeled time stretcher with half the system threads. This is a TIME stretch and does NOT touch live varispeed: v TRACK FACTOR remains an independent, immediate sample-rate change. Existing tracks are only affected if you pass 'apply_to'. Release timing defaults can also be set here.",
            Schema(new JsonObject
            {
                ["target_bpm"] = Num("Target playback BPM 20-400.", 20, 400),
                ["use_tag_bpm"] = Bool("Prefer the BPM tag when present. Default true."),
                ["scan_fallback"] = Bool("If tag/scanned BPM is missing, scan at runtime. Default true."),
                ["threads"] = Int("V1 worker threads. Default = half of system cores.", 1, 128),
                ["channeled"] = Bool("V1 channeled async pipeline. Default true."),
                ["chunk_size"] = Int("FFT chunk size, 8192 recommended.", 1024, 65536),
                ["overlap"] = Num("Window overlap, 0.5 recommended.", 0.1, 0.95),
                ["offload"] = Bool("Disk-backed V1 offload. Default false."),
                ["apply_to"] = Arr("Optional track refs to install this policy on now.", Str("Track ref/id from list_playlist_tracks.")),
                ["release_delay_ms"] = Int("Default fixed release delay in ms.", 0, 600000),
                ["release_step_ms"] = Int("Default ms per release cycle.", 0, 60000),
                ["release_offset_ms"] = Int("Default release offset in ms (may be negative).", -60000, 600000)
            }, "target_bpm"), "itb", "importbpm", "targetbpm"),

        Tool("load_and_release",
            "Prepares a track, optionally V1-time-stretches it to the configured import target BPM, preloads it, then releases playback on an exact ms timeline: delay + cycles*step + offset. Returns planned/started/timing ms as an execution_report.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track to prepare and release."),
                ["stretch"] = Bool("Apply the current import target BPM with V1 time stretch. Default true when a target is set."),
                ["target_bpm"] = Num("Override the configured target BPM once.", 20, 400),
                ["preload"] = Bool("Preload into the playlist cache before release. Default true."),
                ["release_delay_ms"] = Int("Fixed delay before playback, ms.", 0, 600000),
                ["release_cycles"] = Int("Number of step multiples to add.", 0, 1000),
                ["release_step_ms"] = Int("Ms per cycle.", 0, 60000),
                ["release_offset_ms"] = Int("Final offset in ms (may be negative).", -60000, 600000)
            }, "track_id"), "rel", "release"),

        Tool("pitch_shift_track",
            "Shifts a track's pitch by semitones without changing its duration (FFT phase-vocoder). Use for harmonic mixing (e.g. +2 semitones to match keys).",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["semitones"] = Num("Semitones, e.g. -2 or +3.", -24, 24),
                ["use_fft_pv"] = Bool("Use FFT phase vocoder. Default true."),
                ["mode"] = Str("now = apply immediately, clone = preview only.", ["now", "clone"])
            }, "track_id", "semitones")),

        Tool("apply_effect",
            "Applies one offline DSP effect to a track. Available effects: Gain, Normalize, FadeIn, FadeOut, Compressor, Limiter, Gate, Expander, DeEsser, Bitcrusher, Overdrive, Saturation, TapeSaturation, Chorus, Flanger, Phaser, Tremolo, StereoWidth, ConvertToMono, Reverse, HumRemoval, NoiseReduction, RoomReverb, HallReverb, PlateReverb, SpringReverb, ChamberReverb, ShimmerReverb, SingleDelay, SlapbackDelay, PingPongDelay, MultiTapDelay, PitchShift, TimeStretch, VarispeedShift. Use describe_tool('apply_effect_parameters') for parameter hints.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["effect"] = Str("Effect name (case-insensitive)."),
                ["parameters"] = Obj("Effect parameter dictionary, e.g. {\"Gain\": -3}. Leave empty for defaults."),
                ["mode"] = Str("now = apply to track, clone = preview only.", ["now", "clone"])
            }, "track_id", "effect")),

        Tool("apply_effect_parameters",
            "Returns the parameter names and default values for a given DSP effect so you can call apply_effect precisely. Call this when you need exact parameter names.",
            Schema(new JsonObject { ["effect"] = Str("Effect name.") }, "effect")),

        Tool("scan_bpm",
            "Runs the beat scan on a track and stores the detected BPM in ScannedBpm. Returns old and new BPM.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["set_as_bpm"] = Bool("Also overwrite the track's main BPM. Default false."),
                ["min_bpm"] = Int("Lower search bound (default 60).", 20, 400),
                ["max_bpm"] = Int("Upper search bound (default 200).", 20, 400)
            }, "track_id")),

        Tool("scan_key",
            "Runs the musical key scan on a track and stores the result in ScannedKey. Returns the detected key.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["set_as_key"] = Bool("Also overwrite the track's main Key. Default false.")
            }, "track_id")),

        Tool("normalize_track",
            "Normalizes a track to a target peak amplitude (offline).",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["target_peak"] = Num("Target peak 0.1-1.0 (default 1.0).", 0.1, 1)
            }, "track_id")),

        Tool("fade_track",
            "Applies an offline fade-in or fade-out to a track.",
            Schema(new JsonObject
            {
                ["track_id"] = Str("Track id."),
                ["direction"] = Str("in or out.", ["in", "out"]),
                ["seconds"] = Num("Fade length 0.05-60 s.", 0.05, 60)
            }, "track_id", "direction", "seconds"))
    };

    public static DjToolDefinition? Find(string? name)
    {
        string canonical = Resolve(name);
        if (canonical.Length == 0) return null;
        return All.FirstOrDefault(t => string.Equals(t.Name, canonical, StringComparison.OrdinalIgnoreCase));
    }
}
