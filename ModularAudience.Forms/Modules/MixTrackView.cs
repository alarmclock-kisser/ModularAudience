using ModularAudience.Audio;
using ModularAudience.Audio.Arrangement;
using ModularAudience.Audio.Effects;
using System.Drawing.Drawing2D;
using ModularAudience.Forms.Modules.Dialogs;
using ModularAudience.Forms.Theming;
using ModularAudience.Audio.Processing;
using ModularAudience.Video;
using System.Linq;

namespace ModularAudience.Forms.Modules;

/// <summary>Modular non-destructive audio arrangement, using one clock for every lane.</summary>
public sealed partial class MixTrackView : Form
{
    public static IReadOnlyList<MixTrackView> OpenMixes => open.Where(m => !m.IsDisposed).ToArray();
    private static readonly List<MixTrackView> open = [];
    public MixArrangement Arrangement { get; private set; } = new();
    private readonly Dictionary<Guid, TrackView> joined = [];
    private readonly Stack<string> undo = new(), redo = new();
    private string committed = "";
    private string committedAudioKey = "", committedProject = "";
    private readonly MixWindowGroup windowGroup;
    private bool restoring, busy, closing, allowClose, dirty;
    private readonly Canvas canvas = new() { Dock = DockStyle.Fill, AllowDrop = true, TabStop = true };
    private readonly TextHistoryTextBox laneNameEditor = new() { BorderStyle = BorderStyle.FixedSingle, Visible = false };
    private readonly ToolTip interactionHints = new();
    private readonly HScrollBar scroll = new() { Dock = DockStyle.Bottom, Minimum = 0, Maximum = 100000, LargeChange = 100 };
    private readonly VScrollBar vertical = new() { Dock = DockStyle.Right, Minimum = 0, Maximum = 100, LargeChange = 1 };
    private readonly NumericUpDown bpm = new() { Minimum = 10, Maximum = 400, Value = 100, DecimalPlaces = 4, Width = 95 };
    private readonly ComboBox division = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 65 };
    private readonly CheckBox snap = new() { Text = "Snap", AutoSize = true };
    private readonly CheckBox loop = new() { Text = "Loop", AutoSize = true };
    private readonly CheckBox autoScroll = new() { Text = "No Scroll", Name = "autoScroll", ThreeState = true, AutoSize = true, AutoCheck = false };
    private readonly Button play = new() { Text = "Play", AutoSize = true };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 24, Text = "Drop audio here. Shift = snap. Drag ruler = loop. Right-click for actions." };
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer tempoDebounce = new() { Interval = 2000 };
    private readonly System.Windows.Forms.Timer hueTimer = new() { Interval = 33 };
    private readonly System.Diagnostics.Stopwatch hueClock = System.Diagnostics.Stopwatch.StartNew();
    private double animatedHue;
    private AudioObj? playback;
    private CancellationTokenSource? operation;
    private Task renderWork = Task.CompletedTask;
    private Task playbackWork = Task.CompletedTask;
    private AudioObj? cachedMix;
    private string? cachedMixState;
    private long playbackGeneration;
    private bool released;
    private readonly System.Windows.Forms.Timer liveUpdateTimer = new() { Interval = 180 };
    private Task liveUpdateWork = Task.CompletedTask;
    private readonly MixPreparationCache preparationCache = new();
    private string? requestedPreparation;
    private CancellationTokenSource? liveUpdateCancellation;
    private readonly Dictionary<(Guid Source, int Channels), float[][]> wavePeaks = [];
    private readonly HashSet<(Guid Source, int Channels)> wavePeakBuilds = [];
    private CancellationTokenSource wavePeakCancellation = new();
    private int wavePeakGeneration;
    private double pixelsPerSecond = 90, caret;
    private Guid? selectedClip, selectedLane;
    private MixClip? copiedClip;
    private readonly HashSet<Guid> selectedClips = [];
    private double selectionStart, selectionEnd;
    private readonly List<(double Time, double Row)> lassoPolygon = [];
    private int selectionFirstRow = -1, selectionLastRow = -1;
    private Guid? selectionClickCandidate, editingLaneId, laneNameClickCandidate;
    private bool selectionClickWasSelected, selectionGestureMoved;
    private Guid? draggedLane;
    private int reorderTarget = -1;
    private bool reorderMoved;
    private int dragMode; // 1 move, 2 left trim, 3 right trim, 4 ruler, 5 range, 6 reorder, 7 gain
    private Point down;
    private string? dragBefore;
    private double originalStart, originalOffset, originalDuration, originalPointerTime;
    private double originalLinkedAudioOffset, originalLinkedAudioDuration, originalLinkedAudioStart;
    private string? videoDragBefore;
    private readonly CheckBox overlapModeBox;
    private static double lastRepeatSelectionMultiplier = 4.0;
    private readonly Dictionary<Guid, double> dragOriginalStarts = [];
    private bool dragOverActive;
    private int dragOverRow;
    private double dragOverTime;
    private double dragOverDuration;
    private double rulerOriginalLoopStart, rulerOriginalLoopEnd;
    private int resizeOriginalLaneHeight;
    private const int Header = 190, Ruler = 30;
    private const double DropEndFadeSeconds = 0.005;
    private const string TimelineHint = "Mix timeline: drop audio to create clips; drag clips to move them and their edges to trim. Drag the ruler to set a loop. Shift enables temporary snapping; Ctrl+wheel zooms. Right-click a segment boundary to merge connected clips, including complete overlap groups; right-click elsewhere for context-specific actions.";
    private const string VideoHint = "Video track: drop video files to create segments. Drag edges to trim, right-click to cut or extract audio. Video and audio stay in RAM only — not saved to .mamix.";
    private int LaneHeight = 100;
    private double preciseLaneHeight = 100;
    private bool laneHeightCustomized;

    // Video track state (RAM only — never persisted to .mamix)
    private MixLane? _videoLane;
    private string? _lastVideoFolder;
    private MixClip? _hoveredVideoClip;
    private double _hoveredVideoTime;
    private Point _videoHoverPoint;
    private CancellationTokenSource? _videoHoverCancellation;
    private readonly Stack<string> _videoUndo = [];
    private readonly Stack<string> _videoRedo = [];
    private const int MaxVideoUndo = 16;

    private readonly Dictionary<(Guid SourceId, int FrameBucket), Bitmap> _videoThumbCache = [];
    private readonly List<(Guid SourceId, int FrameBucket)> _videoThumbCacheOrder = [];
    private readonly HashSet<(Guid SourceId, int FrameBucket)> _videoThumbPending = [];
    private readonly Dictionary<Guid, List<double>> _videoThumbSampleFractions = [];
    private readonly Dictionary<Guid, VideoObj> _videoDecoders = [];
    private readonly object _videoDecoderLock = new();
    private readonly SemaphoreSlim _videoThumbGate = new(Math.Clamp(Environment.ProcessorCount - 2, 1, 2));
    private readonly CancellationTokenSource _videoWorkCancellation = new();
    private const int MaxVideoThumbCache = 96;
    private const double VideoThumbFrameStep = 0.25;
    private const int VideoThumbDecodeWidth = 320;
    private bool automaticSizing;
    private int previousClientHeight;
    private double playbackViewStart;
    private bool updatingPlaybackScroll;
    private double ViewStart => playback is not null && Arrangement.Visual.ScrollMode == MixScrollMode.Follow
        ? playbackViewStart : scroll.Value / 100.0;
    private bool PlaybackLocksEdits => playback is not null;
    private double XTime(int x) => ViewStart + (x - Header) / pixelsPerSecond;
    private int TimeX(double time) => Header + (int)Math.Round((time - ViewStart) * pixelsPerSecond);
    private int RowAt(int y) => y < Ruler ? -1 : (y - Ruler) / LaneHeight + vertical.Value;
    private MixClip? Clip => Arrangement.Lanes.SelectMany(l => l.Clips).FirstOrDefault(c => c.Id == selectedClip);
    private MixLane? Lane => Arrangement.Lanes.FirstOrDefault(l => l.Id == selectedLane);

    public MixTrackView()
    {
        double initialBpm = WorkingBpmResolver.GetWorkingBpm();
        Arrangement.Bpm = initialBpm;
        bpm.Value = (decimal)initialBpm;
        Activated += (_, _) => WorkingBpmResolver.RecordFocus(this);
        GotFocus += (_, _) => WorkingBpmResolver.RecordFocus(this);
        MouseDown += (_, _) => WorkingBpmResolver.RecordFocus(this);
        this.windowGroup = new MixWindowGroup(this);
        this.InitializeLiveMixer();
        Name = "MixTrackView"; Arrangement.Name = "Mix " + (open.Count + 1); Text = Arrangement.Name;
        ClientSize = new Size(1100, 360); MinimumSize = new Size(700, 260); StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = true;
        MaximumSize = Size.Empty;
        KeyPreview = true; AllowDrop = true;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        toolbar.Controls.Add(play); play.Click += async (_, _) => await TogglePlayAsync();
        Button Tool(string name, Action action)
        {
            var b = new Button { Text = name, AutoSize = true }; b.Click += (_, _) => action(); toolbar.Controls.Add(b);
            this.interactionHints.SetToolTip(b, name switch
            {
                "Stop" => "Stop the mix transport and return its caret to the beginning. Source samples and clip positions are unchanged.",
                "Render ..." => "Render the audible arrangement. Right-click for additional render scopes, including individual tracks and video rendering. Muting, clip gain and effects are included in audio rendering.",
                "Save project…" => "Save the non-destructive arrangement, sources, clip edits and mixer settings as a project. This is separate from rendering a final audio file.",
                "Open project…" => "Open a saved mix project. Source audio and arrangement settings are restored together; use Render for a finished audio object.",
                "View Settings…" => "Configure timeline appearance and display options. Display changes do not alter source audio.",
                "+ Track" => "Add an empty arrangement lane. Drop audio into it, or double-click its empty timeline area to choose an open source.",
                "+ Video" => "Add a video track and import a video file. Video segments and extracted audio exist in RAM only — not saved to .mamix projects.",
                "Undo" => "Undo the most recent arrangement edit. Display-only navigation does not rewrite audio.",
                "Redo" => "Reapply an undone arrangement edit. A new edit starts a new history branch.",
                _ => "Change timeline magnification without changing clip timing or source audio."
            });
            return b;
        }
        Tool("Stop", () => { operation?.Cancel(); StopPlayback(); caret = 0; canvas.Invalidate(); });
        toolbar.Controls.Add(new Label { Text = "BPM", AutoSize = true, Margin = new Padding(3, 8, 3, 3) }); toolbar.Controls.Add(bpm);
        division.Items.AddRange(new object[] { "1/1", "1/2", "1/4", "1/8", "1/16", "1/32", "1/64", "1/128", "1/256" }); division.SelectedIndex = 3;
        toolbar.Controls.Add(division); toolbar.Controls.Add(snap); toolbar.Controls.Add(loop); toolbar.Controls.Add(autoScroll);
        autoScroll.Click += (_, _) =>
        {
            Arrangement.Visual.ScrollMode = (MixScrollMode)(((int)Arrangement.Visual.ScrollMode + 1) % 3);
            UpdateScrollModeControl(); canvas.Invalidate(); Changed();
        };
        this.overlapModeBox = new CheckBox { Text = "Dock (no overlap)", AutoSize = true, ThreeState = true, AutoCheck = false, CheckState = CheckState.Unchecked };
        toolbar.Controls.Add(this.overlapModeBox);
        this.overlapModeBox.Click += (_, _) =>
        {
            this.overlapModeBox.CheckState = this.overlapModeBox.CheckState switch
            {
                CheckState.Unchecked => CheckState.Checked,
                CheckState.Checked => CheckState.Indeterminate,
                _ => CheckState.Unchecked
            };
            Arrangement.OverlapMode = this.overlapModeBox.CheckState switch
            {
                CheckState.Unchecked => MixOverlapMode.DockNoOverlap,
                CheckState.Checked => MixOverlapMode.AllowOverlapOverwrite,
                _ => MixOverlapMode.MixOverlap
            };
            this.overlapModeBox.Text = Arrangement.OverlapMode switch
            {
                MixOverlapMode.DockNoOverlap => "Dock (no overlap)",
                MixOverlapMode.AllowOverlapOverwrite => "Allow overlap (overwrite)",
                _ => "Mix overlap"
            };
            Changed();
        };
        // Initialize from arrangement.
        this.overlapModeBox.CheckState = Arrangement.OverlapMode switch
        {
            MixOverlapMode.DockNoOverlap => CheckState.Unchecked,
            MixOverlapMode.AllowOverlapOverwrite => CheckState.Checked,
            _ => CheckState.Indeterminate
        };
        this.overlapModeBox.Text = Arrangement.OverlapMode switch
        {
            MixOverlapMode.DockNoOverlap => "Dock (no overlap)",
            MixOverlapMode.AllowOverlapOverwrite => "Allow overlap (overwrite)",
            _ => "Mix overlap"
        };
        Tool("− Zoom", () => Zoom(0.8)); Tool("+ Zoom", () => Zoom(1.25));
        Tool("View Settings…", ShowViewSettings);
        Tool("+ Track", AddEmptyTrack);
        Tool("+ Video", AddVideoTrack);
        Tool("Undo", Undo); Tool("Redo", Redo);
        Tool("Save project…", async () => await SaveProjectAsync());
        Tool("Open project…", async () => await OpenProjectAsync());
        var renderButton = Tool("Render ...", async () => await ExportAsync());
        renderButton.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) { ShowRenderMenuWithVideo(renderButton, e.Location); } };
        toolbar.Controls.Add(autoSave);
        autoSave.CheckedChanged += (_, _) => { if (!restoring) { Arrangement.AutoSave = autoSave.Checked; Changed(); QueueProjectSave(force: true); } };
        Controls.Add(canvas); Controls.Add(vertical); Controls.Add(scroll); Controls.Add(status); Controls.Add(toolbar);
        canvas.Controls.Add(laneNameEditor);
        laneNameEditor.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; EndLaneNameEdit(commit: true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; EndLaneNameEdit(commit: false); }
        };
        laneNameEditor.Leave += (_, _) => EndLaneNameEdit(commit: true);
        UpdateVerticalScrollbar();
        this.interactionHints.SetToolTip(canvas, TimelineHint);
        this.interactionHints.SetToolTip(play, "Play or pause the mix on its shared transport. All lanes follow one clock; non-destructive edits leave source audio intact.");
        this.interactionHints.SetToolTip(bpm, "Mix tempo. Changes are applied after the tempo edit debounce and use the arrangement's tempo handling; original source audio remains available.");
        this.interactionHints.SetToolTip(snap, "Snap clip edits to the selected musical grid. Shift temporarily enables snapping during a gesture.");
        this.interactionHints.SetToolTip(division, "Musical grid division for snap operations. A finer division permits smaller timing changes without altering the source recording.");
        this.interactionHints.SetToolTip(loop, "Repeat the ruler's selected time range during mix playback. Drag the ruler to change the loop boundaries.");
        this.interactionHints.SetToolTip(autoScroll, "Cycle the timeline's playback-follow modes. This changes scrolling behavior, not audio timing or clip positions.");
        bpm.ValueChanged += (_, _) =>
        {
            if (restoring)
            {
                return;
            }

            tempoDebounce.Stop();
            tempoDebounce.Start();
        };
        tempoDebounce.Tick += async (_, _) =>
        {
            tempoDebounce.Stop();
            try { await RequestMixTempoChangeAsync((double)bpm.Value); }
            catch (Exception ex) { LogManager.Log("Mix tempo change failed:", ex); }
        };
        division.SelectedIndexChanged += (_, _) => { if (!restoring) { Arrangement.SnapDivision = 1 << division.SelectedIndex; Changed(); } };
        snap.CheckedChanged += (_, _) => { if (!restoring) { Arrangement.Snap = snap.Checked; Changed(); } };
        loop.CheckedChanged += (_, _) => { if (!restoring) { Arrangement.Loop = loop.Checked; Changed(); } };
        scroll.ValueChanged += (_, _) =>
        {
            if (PlaybackLocksEdits && Arrangement.Visual.ScrollMode == MixScrollMode.Follow)
            {
                if (!updatingPlaybackScroll)
                {
                    playbackViewStart = scroll.Value / 100.0;
                }
            }
            if (!updatingPlaybackScroll)
            {
                canvas.Invalidate();
            }

            Arrangement.Visual.HorizontalScrollSeconds = ViewStart;
        };
        vertical.ValueChanged += (_, _) => { canvas.Invalidate(); Arrangement.Visual.FirstVisibleTrack = vertical.Value; };
        projectSaveTimer.Tick += async (_, _) =>
        {
            projectSaveTimer.Stop();
            try { await FlushProjectSaveAsync(); }
            catch (Exception ex) { LogManager.Log("Project save flush failed:", ex); }
        };
        pasteHoldTimer.Tick += (_, _) => ShowClipboardHistory(); KeyUp += PasteKeyUp;
        Deactivate += (_, _) => { pasteHoldTimer.Stop(); pasteHoldTracking = false; pasteKeyDown = false; };
        canvas.Paint += PaintTimeline; canvas.MouseDown += MouseDownTimeline; canvas.MouseMove += MouseMoveTimeline; canvas.MouseUp += MouseUpTimeline;
        canvas.KeyDown += (_, e) =>
        {
            if (dragMode != 5 || e.KeyCode != Keys.ControlKey)
            {
                return;
            }

            UpdateSelectionMode(ModifierKeys.HasFlag(Keys.Control)); e.Handled = true;
        };
        canvas.KeyUp += (_, e) =>
        {
            if (dragMode != 5 || e.KeyCode != Keys.ControlKey)
            {
                return;
            }

            UpdateSelectionMode(ModifierKeys.HasFlag(Keys.Control)); e.Handled = true;
        };
        canvas.MouseCaptureChanged += (_, _) =>
        {
            if (!canvas.Capture && dragMode == 7 && !closing && !released)
            { dragMode = 0; dragBefore = null; Changed(); }
        };
        canvas.MouseDoubleClick += (_, e) =>
        {
            if (busy || e.Button != MouseButtons.Left || e.X < Header)
            {
                return;
            }

            int row = RowAt(e.Y);
            if (row < 0 || row >= Arrangement.Lanes.Count)
            {
                return;
            }

            var lane = Arrangement.Lanes[row];
            if (lane.Clips.Any(c => ClipRect(row, c).Contains(e.Location)))
            {
                return;
            }

            double time = Arrangement.SnapTime(XTime(e.X), ModifierKeys.HasFlag(Keys.Shift));
            ShowSourcePicker(lane, time, e.Location);
        };
        canvas.MouseWheel += (_, e) =>
        {
            if (ModifierKeys.HasFlag(Keys.Control))
            {
                Zoom(e.Delta > 0 ? 1.15 : 1 / 1.15);
            }
            else
            {
                ScrollTimelineByWheel(e.Delta);
            }
        };
        foreach (Control target in new Control[] { this, canvas })
        {
            target.DragEnter += (_, e) =>
            {
                if (Dragged(e.Data).Length == 0)
                { dragOverActive = false; e.Effect = DragDropEffects.None; canvas.Invalidate(); return; }
                e.Effect = DragDropEffects.Copy;
                var p = canvas.PointToClient(new Point(e.X, e.Y));
                var audios = Dragged(e.Data);
                dragOverActive = true; dragOverRow = Arrangement.Lanes.Count > 0 ? Math.Clamp(RowAt(p.Y), 0, Arrangement.Lanes.Count - 1) : 0;
                dragOverTime = Arrangement.SnapTime(XTime(p.X), (e.KeyState & 4) != 0);
                dragOverDuration = audios.Length > 0 ? Math.Max(0.05, audios[0].Duration.TotalSeconds) : 0.5;
                canvas.Invalidate();
            };
            target.DragOver += (_, e) =>
            {
                if (Dragged(e.Data).Length == 0) { e.Effect = DragDropEffects.None; dragOverActive = false; canvas.Invalidate(); return; }
                e.Effect = DragDropEffects.Copy;
                var p = canvas.PointToClient(new Point(e.X, e.Y));
                var audios2 = Dragged(e.Data);
                dragOverRow = Arrangement.Lanes.Count > 0 ? Math.Clamp(RowAt(p.Y), 0, Arrangement.Lanes.Count - 1) : 0;
                dragOverTime = Arrangement.SnapTime(XTime(p.X), (e.KeyState & 4) != 0);
                dragOverDuration = audios2.Length > 0 ? Math.Max(0.05, audios2[0].Duration.TotalSeconds) : dragOverDuration;
                dragOverActive = true;
                canvas.Invalidate();
            };
            target.DragLeave += (_, _) => { dragOverActive = false; canvas.Invalidate(); };
            target.DragDrop += DropAudio;
        }
        clock.Tick += (_, _) => UpdatePlaybackFrame();
        hueTimer.Tick += (_, _) =>
        {
            double elapsed = hueClock.Elapsed.TotalSeconds;
            hueClock.Restart();
            if (!Arrangement.Visual.HueCycle || !Visible)
            {
                return;
            }

            animatedHue = ((animatedHue + elapsed * Arrangement.Visual.HueSpeed) % 360 + 360) % 360;
            if (playback is null)
            {
                canvas.Invalidate();
            }
        };
        hueTimer.Start();
        FormClosing += CloseMix;
        FormClosed += (_, _) => ReleaseResources();
        committed = MixAudioHistory.Capture(Arrangement); committedAudioKey = MixAudioHistory.Key(Arrangement);
        committedProject = Arrangement.CaptureProject(); open.Add(this);
        previousClientHeight = ClientSize.Height;
        ResizeBegin += (_, _) => { resizeOriginalLaneHeight = LaneHeight; };
        ResizeEnd += (_, _) =>
        {
            if (resizeOriginalLaneHeight != LaneHeight)
            {
                laneHeightCustomized = true;
                canvas.Invalidate();
            }
        };
        SizeChanged += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                return;
            }

            if (!automaticSizing && previousClientHeight > 0 && Arrangement.Lanes.Count > 0)
            {
                if (Arrangement.Visual.AutoTrackHeight)
                {
                    ApplyAutoTrackHeight();
                }
                else
                {
                    laneHeightCustomized = true;
                    preciseLaneHeight = Math.Clamp(preciseLaneHeight + (ClientSize.Height - previousClientHeight) / (double)Arrangement.Lanes.Count, 32, 600);
                    LaneHeight = (int)Math.Round(preciseLaneHeight);
                    int needed = Arrangement.Lanes.Count * LaneHeight;
                    int avail = Math.Max(0, canvas.ClientSize.Height - Ruler);
                    vertical.Visible = needed > avail;
                }
            }
            UpdateVerticalScrollbar();
            previousClientHeight = ClientSize.Height;
            canvas.Invalidate();
        };
        UpdateVerticalScrollbar();
    }
    private static AudioObj[] Dragged(IDataObject? data) => data?.GetData(typeof(AudioObj[])) as AudioObj[]
        ?? (data?.GetData(typeof(IEnumerable<AudioObj>)) as IEnumerable<AudioObj>)?.ToArray() ?? [];
    public void Join(TrackView view)
    {
        _ = JoinAsync(view);
    }
    private async Task JoinAsync(TrackView view)
    {
        if (busy || closing || released || this.windowGroup.IsBlocked) { view.SetJoinedMix(view.JoinedMix); return; }
        var existing = joined.FirstOrDefault(p => ReferenceEquals(p.Value, view) && Arrangement.Lanes.Any(l => l.Id == p.Key));
        if (existing.Value != null) { Show(); Activate(); return; }
        float sourceBpm = view.OriginalAudio.Bpm > 0 ? view.OriginalAudio.Bpm : view.OriginalAudio.ScannedBpm;
        bool firstTrack = !Arrangement.Lanes.Any(l => l.Clips.Count > 0);
        if (firstTrack)
        {
            InitializeTempoFromFirstTrack(sourceBpm);
        }

        ClipTempoMode? tempo = ClipTempoMode.Original;
        if (!firstTrack && NeedsTempoMatchPrompt(sourceBpm))
        {
            tempo = await ChooseTempoAsync(sourceBpm);
        }

        if (tempo == null) { view.SetJoinedMix(view.JoinedMix); return; }
        PlaylistStretchSettings? stretchSettings = null;
        if (tempo == ClipTempoMode.TimeStretch)
        {
            stretchSettings = await ConfigureImportStretchAsync(view.OriginalAudio);
            if (stretchSettings == null) { view.SetJoinedMix(view.JoinedMix); return; }
        }
        MixSource source;
        if (tempo.Value == ClipTempoMode.Original)
        {
            source = new MixSource { Name = view.OriginalAudio.Name, Data = (float[])view.OriginalAudio.Data.Clone(),
                SampleRate = view.OriginalAudio.SampleRate, Channels = view.OriginalAudio.Channels, Bpm = sourceBpm };
        }
        else
        {
            using var snapshot = view.OriginalAudio.Clone();
            var input = new MixSource { Name = snapshot.Name, Data = snapshot.Data, SampleRate = snapshot.SampleRate,
                Channels = snapshot.Channels, Bpm = sourceBpm };
            Arrangement.Sources.Add(input.Id, input);
            MixSource? prepared = null;
            Show(); status.Text = $"Importing: {tempo.Value} to {Arrangement.Bpm:0.##} BPM…";
            await RunAsync(async token => prepared = await MixTempoOrigins.PrepareAsync(Arrangement, input, stretchSettings?.TargetBpm ?? Arrangement.Bpm,
                Arrangement.Bpm, tempo.Value, stretchSettings, token));
            if (prepared == null || closing || released || view.IsDisposed) { Arrangement.Sources.Remove(input.Id); if (!view.IsDisposed) { view.SetJoinedMix(view.JoinedMix); } return; }
            source = prepared;
        }
        this.AttachJoinedTrack(view, source);
        this.FinishJoiningTracks();
    }
    private void AttachJoinedTrack(TrackView view, MixSource source)
    {
        view.LeaveCurrentMix();
        foreach (var old in joined.Where(p => ReferenceEquals(p.Value, view)).Select(p => p.Key).ToArray())
        {
            joined.Remove(old);
        }

        Arrangement.Sources.TryAdd(source.Id, source);
        var lane = new MixLane { Name = source.Name, Mute = view.Muted, Solo = view.Soloed };
        Arrangement.Lanes.Add(lane); Arrangement.AddClip(lane, source, 0); joined[lane.Id] = view;
        this.RememberJoinedOrigin(lane.Id, view);
        view.SetJoinedMix(this); view.Hide(); view.Settings.Hide();
        _ = view.OriginalAudio.StopAsync();
    }
    private void FinishJoiningTracks()
    {
        Changed();
        automaticSizing = true;
        if (!laneHeightCustomized)
        {
            Height = Math.Min(Screen.FromControl(this).WorkingArea.Height - 40, 180 + Arrangement.Lanes.Count * LaneHeight);
        }

        automaticSizing = false;
        Show(); Activate();
    }
    private void InitializeTempoFromFirstTrack(float sourceBpm)
    {
        if (Arrangement.Lanes.Any(l => l.Clips.Count > 0) || !float.IsFinite(sourceBpm) || sourceBpm is < 10 or > 400)
        {
            return;
        }

        Arrangement.Bpm = sourceBpm;
        restoring = true;
        try { bpm.Value = (decimal)sourceBpm; }
        finally { restoring = false; }
    }
    internal static bool AreTemposBeatCompatible(double mixBpm, double sourceBpm)
    {
        if (!double.IsFinite(mixBpm) || !double.IsFinite(sourceBpm) || mixBpm <= 0 || sourceBpm <= 0)
        {
            return false;
        }

        double lower = Math.Min(mixBpm, sourceBpm), higher = Math.Max(mixBpm, sourceBpm);
        double multiple = Math.Round(higher / lower, MidpointRounding.AwayFromZero);
        return double.IsFinite(multiple) && multiple >= 1 && Math.Abs(higher - lower * multiple) <= 0.1;
    }
    private bool NeedsTempoMatchPrompt(float sourceBpm) =>
        float.IsFinite(sourceBpm) && sourceBpm > 0 && Math.Abs(sourceBpm - Arrangement.Bpm) > 0.1 &&
        !AreTemposBeatCompatible(Arrangement.Bpm, sourceBpm);
    private async Task<PlaylistStretchSettings?> ConfigureImportStretchAsync(AudioObj audio, bool matchMixTempo = false)
    {
        using var snapshot = audio.Clone();
        float sourceBpm = audio.Bpm > 0 ? audio.Bpm : audio.ScannedBpm;
        using var dialog = new TimeStretchDialog(null, [snapshot]) { IsConfigureMode = true };
        if (matchMixTempo) { dialog.LimitConfigurationTarget((decimal)Arrangement.Bpm, (decimal)Arrangement.Bpm); }
        dialog.SetConfigurationTempo(sourceBpm, (float)Arrangement.Bpm);
        return await this.ShowMixDialogAsync(dialog) == DialogResult.OK ? dialog.ConfirmedSettings : null;
    }
    private async Task<ClipTempoMode?> ChooseTempoAsync(float sourceBpm)
    {
        using var dialog = new Form { Text = "Join track — tempo matching", ClientSize = new Size(540, 145),
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterParent };
        var text = new Label { Dock = DockStyle.Top, Height = 65, Padding = new Padding(12),
            Text = $"Track: {sourceBpm:0.##} BPM    Mix grid: {Arrangement.Bpm:0.##} BPM\nHow should this track be added? Original audio is preserved." };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 65, Padding = new Padding(8) };
        ClipTempoMode? result = null;
        foreach (var choice in new[] { ("Time-stretch", ClipTempoMode.TimeStretch), ("Varispeed", ClipTempoMode.Varispeed), ("Keep original tempo", ClipTempoMode.Original) })
        {
            var button = new Button { Text = choice.Item1, AutoSize = true, Height = 30 };
            button.Click += (_, _) => { result = choice.Item2; dialog.DialogResult = DialogResult.OK; dialog.Close(); }; buttons.Controls.Add(button);
        }
        dialog.Controls.Add(text); dialog.Controls.Add(buttons); await this.ShowMixDialogAsync(dialog); return result;
    }
    public void Detach(TrackView view)
    {
        var pair = joined.FirstOrDefault(p => ReferenceEquals(p.Value, view));
        if (pair.Value == null)
        {
            return;
        }

        Arrangement.Lanes.RemoveAll(l => l.Id == pair.Key); Changed();
    }
    private void ReconcileJoined()
    {
        foreach (var pair in joined.ToArray())
        {
            if (pair.Value.IsDisposed || pair.Value.Disposing)
            {
                continue;
            }

            if (Arrangement.Lanes.Any(l => l.Id == pair.Key))
            {
                if (pair.Value.JoinedMix != null && !ReferenceEquals(pair.Value.JoinedMix, this))
                { Arrangement.Lanes.RemoveAll(l => l.Id == pair.Key); continue; }
                pair.Value.SetJoinedMix(this); pair.Value.Hide();
            }
            else if (ReferenceEquals(pair.Value.JoinedMix, this)) { pair.Value.SetJoinedMix(null); pair.Value.Show(); }
        }
    }
    private void ApplyAutoTrackHeight()
    {
        if (!Arrangement.Visual.AutoTrackHeight)
        {
            // Manual track height: keep a vertical scrollbar only when the lanes
            // do not fit into the current view.
            int needed = Arrangement.Lanes.Count * LaneHeight;
            int available = Math.Max(0, canvas.ClientSize.Height - Ruler);
            vertical.Visible = needed > available;
            vertical.Maximum = Math.Max(0, Arrangement.Lanes.Count - 1);
            vertical.Value = Math.Min(vertical.Value, vertical.Maximum);
            return;
        }

        int count = Math.Max(1, Arrangement.Lanes.Count);
        int avail = canvas.ClientSize.Height - Ruler - 4;
        if (avail < count * 32)
        {
            avail = count * 32;
        }

        LaneHeight = Math.Clamp(avail / count, 32, 600);
        preciseLaneHeight = LaneHeight;
        UpdateVerticalScrollbar();
    }
    private void UpdateVerticalScrollbar()
    {
        bool autoFit = Arrangement.Visual.AutoTrackHeight;
        vertical.Visible = !autoFit;
        vertical.Maximum = Math.Max(0, Arrangement.Lanes.Count - 1);
        int visibleRows = Math.Max(1, (canvas.ClientSize.Height - Ruler) / Math.Max(1, LaneHeight));
        vertical.LargeChange = autoFit ? 1 : Math.Max(1, Math.Min(Arrangement.Lanes.Count, visibleRows));
        int maximumValue = Math.Max(0, vertical.Maximum - vertical.LargeChange + 1);
        vertical.Value = autoFit ? 0 : Math.Min(vertical.Value, maximumValue);
        if (autoFit)
        {
            Arrangement.Visual.FirstVisibleTrack = 0;
        }
    }
    private void ScrollTimelineByWheel(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        double visibleSeconds = Math.Max(1, canvas.ClientSize.Width - Header) / pixelsPerSecond;
        int step = Math.Max(1, (int)Math.Round(visibleSeconds * 0.15 * 100));
        int notches = Math.Max(1, (int)Math.Ceiling(Math.Abs((double)delta) / 120));
        int maximumValue = Math.Max(scroll.Minimum, scroll.Maximum - scroll.LargeChange + 1);
        long next = (long)scroll.Value - Math.Sign(delta) * (long)step * notches;
        scroll.Value = (int)Math.Clamp(next, (long)scroll.Minimum, (long)maximumValue);
    }
    private string NextLaneName()
    {
        var used = new HashSet<int>();
        foreach (MixLane lane in Arrangement.Lanes)
        {
            string value = lane.Name.Trim();
            if (!value.StartsWith("Track", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string suffix = value["Track".Length..].Trim();
            if (suffix.StartsWith('#'))
            {
                suffix = suffix[1..].Trim();
            }

            if (int.TryParse(suffix, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index) && index > 0)
            {
                used.Add(index);
            }
        }
        int candidate = 1;
        while (used.Contains(candidate))
        {
            candidate++;
        }

        return $"Track #{candidate}";
    }
    private async void RepeatSelection()
    {
        if (busy || closing)
        {
            return;
        }

        double value = lastRepeatSelectionMultiplier;
        using var form = new Form { Text = "Repeat selection", ClientSize = new Size(300, 100), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var label = new Label { Text = "Repeat count (N):", Location = new Point(12, 14), AutoSize = true };
        var num = new NumericUpDown { Location = new Point(140, 12), Width = 120, Minimum = 1m, Maximum = 64m, DecimalPlaces = 2, Increment = 0.25m, Value = (decimal)Math.Max(1, value) };
        var ok = new Button { Text = "OK", Location = new Point(140, 56), Size = new Size(60, 26), DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Location = new Point(210, 56), Size = new Size(60, 26), DialogResult = DialogResult.Cancel };
        form.Controls.AddRange(new Control[] { label, num, ok, cancel });
        form.AcceptButton = null; form.CancelButton = cancel;
        if (form.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        double n = (double)num.Value;
        lastRepeatSelectionMultiplier = n;

        // Collect target clips (original clips, possibly trimmed to the active selection).
        var targets = new List<(int Row, MixClip Clip)>();
        if (selectedClips.Count > 0)
        {
            for (int row = 0; row < Arrangement.Lanes.Count; row++)
            {
                foreach (var clip in Arrangement.Lanes[row].Clips)
                {
                    if (!selectedClips.Contains(clip.Id))
                    {
                        continue;
                    }

                    var copy = System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(clip))!;
                    if (!fullSelectedClips.Contains(clip.Id) && selectionFirstRow >= 0 && selectionEnd > selectionStart)
                    {
                        double start = Math.Max(clip.Start, selectionStart), end = Math.Min(clip.Start + Arrangement.ClipDuration(clip), selectionEnd);
                        if (end <= start)
                        {
                            continue;
                        }

                        copy.SourceOffset += (start - clip.Start) * Arrangement.Rate(clip);
                        copy.SourceDuration = (end - start) * Arrangement.Rate(clip); copy.Start = start;
                        if (start > clip.Start)
                        {
                            copy.FadeIn = 0;
                        }

                        if (end < clip.Start + Arrangement.ClipDuration(clip))
                        {
                            copy.FadeOut = 0;
                        }
                    }
                    targets.Add((row, copy));
                }
            }
        }
        else if (Clip is { } c)
        {
            for (int row = 0; row < Arrangement.Lanes.Count; row++)
            {
                if (Arrangement.Lanes[row].Clips.Contains(c))
                { targets.Add((row, System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(c))!)); break; }
            }
        }
        if (targets.Count == 0)
        {
            return;
        }

        bool rangeOnly = selectionFirstRow >= 0 && selectionEnd > selectionStart && fullSelectedClips.Count == 0;
        double groupStart = rangeOnly ? selectionStart : targets.Min(target => target.Clip.Start);
        foreach (var (row, copy) in BuildRepeatCopies(Arrangement, targets, groupStart, n))
        {
            Arrangement.Lanes[row].Clips.Add(copy);
        }

        Changed();
    }

    internal static IReadOnlyList<(int Row, MixClip Clip)> BuildRepeatCopies(MixArrangement arrangement,
        IReadOnlyList<(int Row, MixClip Clip)> targets, double groupStart, double totalCopies)
    {
        ArgumentNullException.ThrowIfNull(arrangement); ArgumentNullException.ThrowIfNull(targets);
        if (!double.IsFinite(groupStart))
        {
            throw new ArgumentOutOfRangeException(nameof(groupStart));
        }

        if (!double.IsFinite(totalCopies) || totalCopies < 1 || totalCopies > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(totalCopies));
        }

        if (targets.Count == 0)
        {
            return [];
        }

        double groupEnd = targets.Max(target => target.Clip.Start + arrangement.ClipDuration(target.Clip));
        double groupDuration = groupEnd - groupStart;
        if (!double.IsFinite(groupDuration) || groupDuration <= 0)
        {
            return [];
        }

        int fullCopies = (int)Math.Floor(totalCopies);
        double remainder = totalCopies - fullCopies;
        var copies = new List<(int Row, MixClip Clip)>();
        static MixClip Clone(MixClip clip) =>
            System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(clip))!;

        for (int repeat = 1; repeat < fullCopies; repeat++)
        {
            foreach ((int row, MixClip clip) in targets)
            {
                MixClip copy = Clone(clip);
                copy.Id = Guid.NewGuid(); copy.Start = clip.Start + repeat * groupDuration;
                copies.Add((row, copy));
            }
        }

        if (remainder > 0.001)
        {
            double repeatStart = groupStart + fullCopies * groupDuration;
            double repeatEnd = repeatStart + remainder * groupDuration;
            foreach ((int row, MixClip clip) in targets)
            {
                double clipDuration = arrangement.ClipDuration(clip);
                double clipStart = clip.Start + fullCopies * groupDuration;
                double clipEnd = clipStart + clipDuration;
                double visibleStart = Math.Max(clipStart, repeatStart), visibleEnd = Math.Min(clipEnd, repeatEnd);
                if (visibleEnd <= visibleStart)
                {
                    continue;
                }

                MixClip copy = Clone(clip);
                double rate = arrangement.Rate(clip);
                copy.Id = Guid.NewGuid(); copy.Start = visibleStart;
                copy.SourceOffset += (visibleStart - clipStart) * rate;
                copy.SourceDuration = (visibleEnd - visibleStart) * rate;
                if (visibleStart > clipStart)
                {
                    copy.FadeIn = 0;
                }

                if (visibleEnd < clipEnd)
                {
                    copy.FadeOut = 0;
                }

                copies.Add((row, copy));
            }
        }

        return copies;
    }

    private void Changed()
    {
        if (restoring)
        {
            return;
        }

        string state = MixAudioHistory.Capture(Arrangement), key = MixAudioHistory.Key(Arrangement);
        if (key != committedAudioKey) { undo.Push(MixAudioHistory.Create(committed, state)); redo.Clear(); }
        committed = state; committedAudioKey = key;
        string project = Arrangement.CaptureProject();
        Text = Arrangement.Name;
        if (project != committedProject) { committedProject = project; dirty = true; QueueProjectSave(); }
        foreach (var clip in Arrangement.Lanes.SelectMany(l => l.Clips))
        {
            if (clip.TempoMode != ClipTempoMode.Original && Arrangement.Sources.TryGetValue(clip.SourceId, out var source) && source.Bpm <= 0)
            {
                status.Text = "A tempo-matched clip has no source BPM. Right-click it → Set source BPM.";
            }
        }

        ReconcileJoined();
        UpdateVerticalScrollbar();
        this.UpdateTimelineScrollBounds();
        canvas.Invalidate();
        this.UpdateTransportLoop();
        SchedulePreparation();
        EnsureTrackLayout();
    }
    private void ChangedVideo()
    {
        PruneVideoThumbnailSamples();
        Changed();
    }
    private void Restore(string state)
    {
        tempoDebounce.Stop();
        ClearRangeSelection();
        Arrangement.Restore(state); _videoLane = Arrangement.Lanes.FirstOrDefault(lane => lane.IsVideo);
        committed = MixAudioHistory.Capture(Arrangement); committedAudioKey = MixAudioHistory.Key(Arrangement);
        committedProject = Arrangement.CaptureProject(); restoring = true;
        bpm.Value = (decimal)Arrangement.Bpm; division.SelectedIndex = (int)Math.Log2(Arrangement.SnapDivision);
        snap.Checked = Arrangement.Snap; loop.Checked = Arrangement.Loop; restoring = false; dirty = true;
        LaneHeight = Arrangement.DisplayLaneHeight; preciseLaneHeight = LaneHeight;
        if (Arrangement.Visual.AutoTrackHeight)
        {
            ApplyAutoTrackHeight();
        }

        UpdateVerticalScrollbar();
        pixelsPerSecond = Arrangement.Visual.PixelsPerSecond;
        this.overlapModeBox.CheckState = Arrangement.OverlapMode switch
        {
            MixOverlapMode.DockNoOverlap => CheckState.Unchecked,
            MixOverlapMode.AllowOverlapOverwrite => CheckState.Checked,
            _ => CheckState.Indeterminate
        };
        this.overlapModeBox.Text = Arrangement.OverlapMode switch
        {
            MixOverlapMode.DockNoOverlap => "Dock (no overlap)",
            MixOverlapMode.AllowOverlapOverwrite => "Allow overlap (overwrite)",
            _ => "Mix overlap"
        };
        UpdateScrollModeControl();
        restoring = true;
        try { autoSave.Checked = Arrangement.AutoSave; RestoreViewport(); }
        finally { restoring = false; }
        ReconcileJoined(); Text = Arrangement.Name; canvas.Invalidate(); SchedulePreparation(); EnsureTrackLayout(); QueueProjectSave(force: true);
    }
    private bool PreferVideoHistory => selectedClip is Guid id && Arrangement.Lanes.Any(lane => lane.IsVideo && lane.Clips.Any(clip => clip.Id == id))
        || selectedLane is Guid laneId && Arrangement.Lanes.Any(lane => lane.Id == laneId && lane.IsVideo);
    private void Undo()
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        if (PreferVideoHistory && _videoUndo.Count > 0) { UndoVideo(); return; }
        if (undo.Count > 0) { string edit = undo.Pop(); MixAudioHistory.Apply(Arrangement, edit, undo: true); redo.Push(edit); this.RefreshAfterHistory(); }
        else if (_videoUndo.Count > 0)
        {
            UndoVideo();
        }
    }
    private void Redo()
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        if (PreferVideoHistory && _videoRedo.Count > 0) { RedoVideo(); return; }
        if (redo.Count > 0) { string edit = redo.Pop(); MixAudioHistory.Apply(Arrangement, edit, undo: false); undo.Push(edit); this.RefreshAfterHistory(); }
        else if (_videoRedo.Count > 0)
        {
            RedoVideo();
        }
    }
    private void Zoom(double factor)
    {
        pixelsPerSecond = Math.Clamp(pixelsPerSecond * factor, 8, 2000);
        canvas.Invalidate();
    }
    private Color VisualColor(string value) => ThemeFiles.ParseColor(value);
    private Color ClipColor(string value, int row)
    {
        Color color = VisualColor(value);
        double hue = (color.GetHue() + Arrangement.Visual.Hue + (Arrangement.Visual.HueCycle ? animatedHue : 0)
            + (Arrangement.Visual.ColorTracks ? row * 37 : 0)) % 360;
        double saturation = color.GetSaturation(), lightness = color.GetBrightness();
        double chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        double x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1)), m = lightness - chroma / 2;
        (double r, double g, double b) = hue switch
        {
            < 60 => (chroma, x, 0d), < 120 => (x, chroma, 0d), < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma), < 300 => (x, 0d, chroma), _ => (chroma, 0d, x)
        };
        return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
    }
    private async void ShowViewSettings()
    {
        if (busy || this.windowGroup.IsBlocked)
        {
            return;
        }

        tempoDebounce.Stop();
        string before = Arrangement.Capture();
        using var dialog = new MixOptionsDialog(Arrangement, PreviewViewOptions, this.PickMixColorAsync);
        DialogResult answer = await this.ShowMixDialogAsync(dialog);
        if (closing || released)
        {
            return;
        }

        if (answer == DialogResult.OK)
        {
            double oldBpm = System.Text.Json.JsonSerializer.Deserialize<MixArrangement>(before)!.Bpm;
            double targetBpm = dialog.Options.Bpm;
            PreviewViewOptions(dialog.Options);
            Arrangement.Bpm = oldBpm;
            await RequestMixTempoChangeAsync(targetBpm);
            Arrangement.Validate();
            laneHeightCustomized = true;
            Changed();
        }
        else
        {
            Arrangement.Restore(before);
            PreviewViewOptions(Arrangement);
            canvas.Invalidate();
        }
    }
    private void PreviewViewOptions(MixArrangement options)
    {
        Arrangement.Visual = System.Text.Json.JsonSerializer.Deserialize<MixVisualOptions>(System.Text.Json.JsonSerializer.Serialize(options.Visual))!;
        Arrangement.DisplayLaneHeight = options.DisplayLaneHeight;
        Arrangement.Bpm = options.Bpm; Arrangement.SnapDivision = options.SnapDivision; Arrangement.Snap = options.Snap;
        LaneHeight = options.DisplayLaneHeight; preciseLaneHeight = LaneHeight; if (options.Visual.AutoTrackHeight)
        {
            ApplyAutoTrackHeight();
        }

        UpdateVerticalScrollbar();
        pixelsPerSecond = options.Visual.PixelsPerSecond;
        restoring = true;
        try { bpm.Value = (decimal)Arrangement.Bpm; division.SelectedIndex = (int)Math.Log2(Arrangement.SnapDivision); snap.Checked = Arrangement.Snap; }
        finally { restoring = false; }
        canvas.Invalidate();
    }
    private void UpdateScrollModeControl()
    {
        autoScroll.CheckState = Arrangement.Visual.ScrollMode switch
        {
            MixScrollMode.Follow => CheckState.Checked, MixScrollMode.Page => CheckState.Indeterminate, _ => CheckState.Unchecked
        };
        autoScroll.Text = Arrangement.Visual.ScrollMode switch
        { MixScrollMode.Follow => "Auto-Scroll", MixScrollMode.Page => "Auto-Skip", _ => "No Scroll" };
    }
    private void FollowPlaybackCaret()
    {
        if (Arrangement.Visual.ScrollMode == MixScrollMode.None || dragMode != 0)
        {
            return;
        }

        double widthSeconds = Math.Max(1, canvas.ClientSize.Width - Header - 8) / pixelsPerSecond;
        double target;
        if (Arrangement.Visual.ScrollMode == MixScrollMode.Follow)
        {
            target = Math.Max(0, caret - widthSeconds * 0.25);
        }
        else
        {
            // Stay on the current page until the caret reaches an edge. On loop wrap,
            // select the page containing the new (earlier) position as well.
            if (caret >= ViewStart && caret < ViewStart + widthSeconds)
            {
                return;
            }

            target = Math.Floor(Math.Max(0, caret) / widthSeconds) * widthSeconds;
        }
        if (playback is not null && Arrangement.Visual.ScrollMode == MixScrollMode.Follow)
        {
            if (Math.Abs(target - playbackViewStart) > 1e-9)
            {
                playbackViewStart = target;
                canvas.Invalidate();
            }
        }
        int value = (int)Math.Min(int.MaxValue - 100, Math.Round(target * 100));
        scroll.Maximum = Math.Max(scroll.Maximum, value + scroll.LargeChange);
        value = Math.Clamp(value, scroll.Minimum, scroll.Maximum - scroll.LargeChange + 1);
        if (scroll.Value != value)
        {
            updatingPlaybackScroll = playback is not null && Arrangement.Visual.ScrollMode == MixScrollMode.Follow;
            try { scroll.Value = value; }
            finally { updatingPlaybackScroll = false; }
        }
    }
    private void UpdatePlaybackFrame()
    {
        if (playback is not { } audio)
        {
            return;
        }

        double previousCaret = caret, previousViewStart = ViewStart;
        caret = audio.CurrentTime.TotalSeconds;
        FollowPlaybackCaret();
        if (Math.Abs(ViewStart - previousViewStart) <= 1e-9)
        {
            InvalidatePlayhead(previousCaret, caret);
        }

        if (!audio.Playing && !busy)
        {
            StopPlayback();
        }
    }
    private void InvalidatePlayhead(double previousTime, double currentTime)
    {
        int previousX = TimeX(previousTime), currentX = TimeX(currentTime);
        int left = Math.Max(Header, Math.Min(previousX, currentX) - 1);
        int right = Math.Min(canvas.Width, Math.Max(previousX, currentX) + 2);
        if (right <= left)
        {
            return;
        }

        if (right - left > Math.Max(1, canvas.Width / 3))
        {
            canvas.Invalidate();
        }
        else
        {
            canvas.Invalidate(new Rectangle(left, 0, right - left, canvas.Height));
        }
    }
    private void PaintTimeline(object? sender, PaintEventArgs e)
    {
        var visual = Arrangement.Visual;
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.None;
        using (var backgroundBrush = new SolidBrush(VisualColor(visual.Background)))
        {
            g.FillRectangle(backgroundBrush, e.ClipRectangle);
        }

        double step = 240.0 / Arrangement.Bpm / Arrangement.SnapDivision;
        if (step * pixelsPerSecond < 5)
        {
            step *= Math.Ceiling(5 / (step * pixelsPerSecond));
        }

        using var gridPen = new Pen(VisualColor(visual.Grid));
        double firstPaintTime = ViewStart + Math.Max(0, e.ClipRectangle.Left - Header - 100) / pixelsPerSecond;
        for (double t = Math.Floor(firstPaintTime / step) * step; TimeX(t) <= e.ClipRectangle.Right; t += step)
        {
            int x = TimeX(t); if (x < Header)
            {
                continue;
            }

            if (visual.ShowGrid)
            {
                g.DrawLine(gridPen, x, 0, x, canvas.Height);
            }

            double bar = t / (240.0 / Arrangement.Bpm);
            if (Math.Abs(bar - Math.Round(bar)) < 0.0001)
            {
                TextRenderer.DrawText(g, (1 + (int)Math.Round(bar)).ToString(), Font, new Point(x + 2, 4), VisualColor(visual.Text));
            }
        }
        if (Arrangement.LoopEnd > Arrangement.LoopStart)
        { using var brush = new SolidBrush(Color.FromArgb(80, VisualColor(visual.LoopRange))); g.FillRectangle(brush, TimeX(Arrangement.LoopStart), 0, TimeX(Arrangement.LoopEnd) - TimeX(Arrangement.LoopStart), Ruler); }
        for (int row = vertical.Value; row < Arrangement.Lanes.Count; row++)
        {
            int y = Ruler + (row - vertical.Value) * LaneHeight; if (y > canvas.Height)
            {
                break;
            }

            var lane = Arrangement.Lanes[row];
            using var headerBrush = new SolidBrush(VisualColor(lane.Id == selectedLane ? visual.SelectedHeader : visual.TrackHeader));
            g.FillRectangle(headerBrush, 0, y, Header, LaneHeight);
            Rectangle nameBounds = LaneNameRect(row);
            TextRenderer.DrawText(g, $"{row + 1}. {lane.Name}", Font, nameBounds,
                lane.Mute ? Color.Gray : VisualColor(visual.Text), TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
            Rectangle details = new(5, nameBounds.Bottom + 2, Header - 8, Math.Max(1, LaneHeight - (nameBounds.Bottom - y) - 29));
            TextRenderer.DrawText(g, $"{lane.Gain:P0}  {(lane.Solo ? "SOLO " : "")}{(lane.Mute ? "MUTE" : "")}", Font, details,
                lane.Mute ? Color.Gray : VisualColor(visual.Text), TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
            DrawLaneButton(g, row, 0, "S", lane.Solo ? Color.LightGreen : Color.FromArgb(65, 69, 76));
            DrawLaneButton(g, row, 1, "M", lane.Mute ? Color.FromArgb(32, 32, 32) : Color.FromArgb(65, 69, 76));
            Rectangle volume = LaneVolumeRect(row);
            using (var trackPen = new Pen(Color.Gray, 3))
            {
                g.DrawLine(trackPen, volume.Left, volume.Top + volume.Height / 2, volume.Right, volume.Top + volume.Height / 2);
            }

            int vx = volume.Left + (int)(Math.Clamp(lane.Gain, 0, 2) / 2 * volume.Width);
            g.FillRectangle(Brushes.LightGray, vx - 3, volume.Top + 2, 6, Math.Max(2, volume.Height - 4));
            var previousClipRects = new List<Rectangle>();
            foreach (var clip in lane.Clips.OrderBy(clip => clip.Start).ThenBy(clip => clip.Id))
            {
                Rectangle rect = ClipRect(row, clip);
                if (rect.Right < Header || rect.Left > canvas.Width || !rect.IntersectsWith(e.ClipRectangle))
                {
                    continue;
                }

                var saved = g.Save(); g.SetClip(new Rectangle(Header, y, canvas.Width - Header, LaneHeight));
                bool selected = clip.Id == selectedClip || selectedClips.Contains(clip.Id);

                if (clip.IsVideo)
                {
                    DrawVideoClip(g, row, clip, rect, selected);
                }
                else
                {
                    Color clipColor = ClipColor(selected ? visual.SelectedClip : visual.Clip, row);
                    bool overlaps = false;
                    if (Arrangement.OverlapMode == MixOverlapMode.MixOverlap)
                    {
                        using var overlapRegion = new Region(); overlapRegion.MakeEmpty();
                        foreach (Rectangle previous in previousClipRects)
                        {
                            Rectangle intersection = Rectangle.Intersect(rect, previous);
                            if (intersection.Width <= 0 || intersection.Height <= 0)
                            {
                                continue;
                            }

                            overlaps = true; overlapRegion.Union(intersection);
                        }
                        using var solidRegion = new Region(rect); solidRegion.Exclude(overlapRegion);
                        using var solidBrush = new SolidBrush(clipColor);
                        using var overlapBrush = new SolidBrush(Color.FromArgb(150, clipColor));
                        g.FillRegion(solidBrush, solidRegion); g.FillRegion(overlapBrush, overlapRegion);
                    }
                    else
                    {
                        using var brush = new SolidBrush(clipColor); g.FillRectangle(brush, rect);
                    }
                    using var edge = new Pen(selected ? Color.White : Color.FromArgb(110, 150, 165)); g.DrawRectangle(edge, rect);
                    using var handleBrush = new SolidBrush(Color.FromArgb(65, Color.Black)) { };
                    g.FillRectangle(handleBrush, rect.X, rect.Y, rect.Width, Math.Min(21, rect.Height));
                    int labelX = Math.Max(Header + 4, rect.X + 4);
                    int labelWidth = Math.Max(1, rect.Right - labelX);
                    TextRenderer.DrawText(g, clip.Name, Font, new Rectangle(labelX, rect.Y + 2, labelWidth, 18), VisualColor(visual.Text), TextFormatFlags.EndEllipsis);
                    if (visual.ShowWaveforms && Arrangement.Sources.TryGetValue(clip.SourceId, out var source))
                    {
                        DrawWave(g, rect, clip, source, overlaps && Arrangement.OverlapMode == MixOverlapMode.MixOverlap);
                    }
                }
                previousClipRects.Add(rect);
                g.Restore(saved);
            }
            g.DrawLine(Pens.DimGray, 0, y + LaneHeight - 1, canvas.Width, y + LaneHeight - 1);
        }
        // Ghost outline on the hovered target lane while dragging clips onto another lane.
        if (dragMode == 1 && Clip is { } dragged && Arrangement.Lanes.Count > 0)
        {
            int targetRow = Math.Clamp(RowAt(lastPointer.Y), 0, Arrangement.Lanes.Count - 1);
            var group = dragOriginalStarts.Count > 0
                ? Arrangement.Lanes.SelectMany(l => l.Clips).Where(c => dragOriginalStarts.ContainsKey(c.Id)).ToList()
                : new List<MixClip> { dragged };
            int draggedRow = Arrangement.Lanes.FindIndex(l => l.Clips.Contains(dragged));
            if (targetRow != draggedRow)
            {
                using var ghostBrush = new SolidBrush(Color.FromArgb(45, VisualColor(visual.Clip)));
                using var ghostPen = new Pen(Color.FromArgb(180, VisualColor(visual.SelectedClip))) { DashStyle = DashStyle.Dash };
                foreach (var gc in group)
                {
                    int x = TimeX(gc.Start);
                    int w = Math.Max(2, (int)Math.Round(Arrangement.ClipDuration(gc) * pixelsPerSecond));
                    int y = Ruler + (targetRow - vertical.Value) * LaneHeight + 3;
                    var rect = new Rectangle(x, y, w, LaneHeight - 7);
                    g.FillRectangle(ghostBrush, Rectangle.Intersect(rect, new Rectangle(Header, Ruler, Math.Max(0, canvas.Width - Header), Math.Max(0, canvas.Height - Ruler))));
                    g.DrawRectangle(ghostPen, rect);
                }
            }
        }
        // Ghost preview while dragging audio from a collection into the mix.
        if (dragOverActive)
        {
            int row = Arrangement.Lanes.Count > 0 ? Math.Clamp(dragOverRow, 0, Arrangement.Lanes.Count - 1) : 0;
            int y = Arrangement.Lanes.Count > 0 ? Ruler + (row - vertical.Value) * LaneHeight : Ruler + 3;
            using var ghostBrush = new SolidBrush(Color.FromArgb(45, VisualColor(visual.Clip)));
            using var ghostPen = new Pen(Color.FromArgb(180, VisualColor(visual.SelectedClip))) { DashStyle = DashStyle.Dash };
            int x = TimeX(dragOverTime);
            int w = Math.Max(8, (int)Math.Round((dragOverDuration > 0 ? dragOverDuration : 0.5) * pixelsPerSecond));
            var rect = new Rectangle(x, y + 3, w, LaneHeight - 7);
            var clipRect = Rectangle.Intersect(rect, new Rectangle(Header, Ruler, Math.Max(0, canvas.Width - Header), Math.Max(0, canvas.Height - Ruler)));
            g.FillRectangle(ghostBrush, clipRect);
            g.DrawRectangle(ghostPen, rect);
        }
        if (selectionAdditive && lassoPolygon.Count > 1)
        {
            Point[] points = lassoPolygon.Select(point => new Point(
                TimeX(point.Time), Ruler + (int)Math.Round((point.Row - vertical.Value) * LaneHeight))).ToArray();
            using var brush = new SolidBrush(Color.FromArgb(65, VisualColor(visual.LoopRange)));
            using var pen = new Pen(VisualColor(visual.Text)) { DashStyle = DashStyle.Dash };
            var saved = g.Save();
            g.SetClip(new Rectangle(Header, Ruler, Math.Max(0, canvas.Width - Header), Math.Max(0, canvas.Height - Ruler)));
            if (points.Length >= 3)
            {
                using var path = new GraphicsPath();
                path.AddPolygon(points);
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }
            else if (points.Length == 2)
            {
                g.DrawLine(pen, points[0], points[1]);
            }

            g.Restore(saved);
        }
        else if (!selectionAdditive && selectionFirstRow >= 0 && selectionEnd > selectionStart)
        {
            int y = Ruler + (Math.Max(0, selectionFirstRow) - vertical.Value) * LaneHeight;
            var selection = Rectangle.Intersect(new Rectangle(Header, Ruler, Math.Max(0, canvas.Width - Header), Math.Max(0, canvas.Height - Ruler)),
                new Rectangle(TimeX(selectionStart), y, Math.Max(1, TimeX(selectionEnd) - TimeX(selectionStart)),
                    (Math.Min(Arrangement.Lanes.Count - 1, selectionLastRow) - Math.Max(0, selectionFirstRow) + 1) * LaneHeight));
            using var brush = new SolidBrush(Color.FromArgb(65, VisualColor(visual.LoopRange)));
            using var pen = new Pen(VisualColor(visual.Text)) { DashStyle = DashStyle.Dash };
            g.FillRectangle(brush, selection);
            g.DrawRectangle(pen, selection);
        }
        if (dragMode == 6 && reorderTarget >= 0)
        {
            int y = Ruler + (reorderTarget - vertical.Value) * LaneHeight;
            using var pen = new Pen(Color.LightGreen, 3); g.DrawLine(pen, 0, y, canvas.Width, y);
        }
        int cx = TimeX(caret); if (cx >= Header) { using var caretPen = new Pen(VisualColor(visual.Playhead)); g.DrawLine(caretPen, cx, 0, cx, canvas.Height); }

        // Video hover preview (frame under cursor).
        if (_hoveredVideoClip is { } hoverClip && _hoveredVideoTime >= 0)
        {
            int hoverRow = Arrangement.Lanes.FindIndex(l => l.Clips.Contains(hoverClip));
            if (hoverRow >= 0)
            {
                DrawVideoHoverPreview(g, hoverClip, _hoveredVideoTime);
            }
        }

        PaintPastePreview(g);
    }
    private Rectangle LaneNameRect(int row)
    {
        int y = Ruler + (row - vertical.Value) * LaneHeight;
        return new(5, y + 3, Header - 10, Math.Max(1, Math.Min(20, LaneHeight - 30)));
    }
    private Rectangle LaneButtonRect(int row, int button) => new(5 + button * 25,
        Ruler + (row - vertical.Value + 1) * LaneHeight - 25, 21, 21);
    private Rectangle LaneVolumeRect(int row) => new(62, Ruler + (row - vertical.Value + 1) * LaneHeight - 25, Header - 74, 21);
    private void SetLaneGain(int row, int x)
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        if (row < 0 || row >= Arrangement.Lanes.Count)
        {
            return;
        }

        Rectangle bounds = LaneVolumeRect(row);
        Arrangement.Lanes[row].Gain = Math.Clamp((x - bounds.Left) / (double)bounds.Width * 2, 0, 2);
        status.Text = $"{Arrangement.Lanes[row].Name}: {Arrangement.Lanes[row].Gain:P0} (slider: 0–200%)";
        canvas.Invalidate(new Rectangle(0, bounds.Top - LaneHeight + 25, Header, LaneHeight));
        if (canvas.IsHandleCreated)
        {
            canvas.Update();
        }

        this.RequestLiveGainMix();
    }
    private void BeginLaneNameEdit(int row)
    {
        if (row < 0 || row >= Arrangement.Lanes.Count)
        {
            return;
        }

        EndLaneNameEdit(commit: true);
        MixLane lane = Arrangement.Lanes[row];
        editingLaneId = lane.Id;
        laneNameEditor.Bounds = LaneNameRect(row);
        laneNameEditor.Text = lane.Name;
        laneNameEditor.ResetHistory();
        laneNameEditor.Visible = true;
        laneNameEditor.BringToFront();
        laneNameEditor.SelectAll();
        laneNameEditor.Focus();
    }
    private void EndLaneNameEdit(bool commit)
    {
        if (editingLaneId is not Guid id)
        {
            return;
        }

        string value = laneNameEditor.Text.Trim();
        editingLaneId = null;
        laneNameEditor.Visible = false;
        laneNameEditor.ResetHistory();
        if (commit && Arrangement.Lanes.FirstOrDefault(lane => lane.Id == id) is { } lane)
        {
            if (value.Length == 0)
            {
                status.Text = "Track name cannot be empty.";
            }
            else if (lane.Name != value) { lane.Name = value; Changed(); }
        }
        canvas.Focus();
        canvas.Invalidate();
    }
    private void ClearRangeSelection()
    {
        selectedClips.Clear(); fullSelectedClips.Clear(); additiveSelection.Clear();
        selectionFirstRow = selectionLastRow = -1; selectionStart = selectionEnd = 0;
        selectionAdditive = selectingWhole = selectionGestureMoved = selectionClickWasSelected = false;
        selectionClickCandidate = null; lassoPolygon.Clear();
    }
    private void SelectAllClips()
    {
        ClearRangeSelection();
        selectedClip = null;
        selectedClips.UnionWith(Arrangement.Lanes.SelectMany(lane => lane.Clips).Select(clip => clip.Id));
        fullSelectedClips.UnionWith(selectedClips);
        status.Text = selectedClips.Count == 0
            ? "No segments to select."
            : $"Selected all {selectedClips.Count} segments.";
        canvas.Invalidate();
    }
    private void UpdateSelectionMode(bool ctrlNow)
    {
        if (ctrlNow == selectionAdditive)
        {
            return;
        }

        selectionAdditive = selectingWhole = ctrlNow;
        additiveSelection.Clear();
        if (ctrlNow)
        {
            additiveSelection.UnionWith(selectedClips);
            fullSelectedClips.UnionWith(additiveSelection);
        }
        else
        {
            lassoPolygon.Clear();
        }

        UpdateRangeSelection(lastPointer);
    }
    private void UpdateRangeSelection(Point point)
    {
        selectionStart = Arrangement.SnapTime(Math.Min(XTime(down.X), XTime(point.X)), ModifierKeys.HasFlag(Keys.Shift));
        selectionEnd = Arrangement.SnapTime(Math.Max(XTime(down.X), XTime(point.X)), ModifierKeys.HasFlag(Keys.Shift));
        selectionFirstRow = Math.Clamp(Math.Min(RowAt(down.Y), RowAt(point.Y)), 0, Math.Max(0, Arrangement.Lanes.Count - 1));
        selectionLastRow = Math.Clamp(Math.Max(RowAt(down.Y), RowAt(point.Y)), 0, Math.Max(0, Arrangement.Lanes.Count - 1));
        if (selectionAdditive)
        {
            UpdateLassoSelection();
        }
        else
        {
            selectedClips.Clear();
            fullSelectedClips.Clear();
            for (int row = Math.Max(0, selectionFirstRow); row <= Math.Min(Arrangement.Lanes.Count - 1, selectionLastRow); row++)
            {
                foreach (var clip in Arrangement.Lanes[row].Clips)
                {
                    if (clip.Start < selectionEnd && clip.Start + Arrangement.ClipDuration(clip) > selectionStart)
                    {
                        selectedClips.Add(clip.Id);
                        if (selectingWhole)
                        {
                            fullSelectedClips.Add(clip.Id);
                        }
                    }
                }
            }
        }
        status.Text = $"Selection: {selectionStart:0.000}–{selectionEnd:0.000}s; tracks {selectionFirstRow + 1}–{selectionLastRow + 1}; {selectedClips.Count} segments";
        canvas.Invalidate();
    }
    private void UpdateLassoSelection()
    {
        selectedClips.Clear();
        fullSelectedClips.Clear();
        selectedClips.UnionWith(additiveSelection);
        if (selectingWhole)
        {
            fullSelectedClips.UnionWith(additiveSelection);
        }

        lassoPolygon.Clear();
        if (selectionEnd <= selectionStart || Arrangement.Lanes.Count == 0 ||
            selectionFirstRow >= Arrangement.Lanes.Count || selectionLastRow < selectionFirstRow)
        {
            return;
        }

        var rowBounds = new List<(double Left, double Right)>();
        for (int row = selectionFirstRow; row <= selectionLastRow; row++)
        {
            double left = selectionStart, right = selectionEnd;
            foreach (MixClip clip in Arrangement.Lanes[row].Clips)
            {
                double clipEnd = clip.Start + Arrangement.ClipDuration(clip);
                if (clip.Start > selectionEnd || clipEnd < selectionStart)
                {
                    continue;
                }

                left = Math.Min(left, clip.Start);
                right = Math.Max(right, clipEnd);
                selectedClips.Add(clip.Id);
                if (selectingWhole)
                {
                    fullSelectedClips.Add(clip.Id);
                }
            }
            rowBounds.Add((left, right));
        }
        lassoPolygon.AddRange(BuildMagneticLassoPolygon(selectionFirstRow, rowBounds));
    }
    private static List<(double Time, double Row)> BuildMagneticLassoPolygon(int firstRow, IReadOnlyList<(double Left, double Right)> rowBounds)
    {
        var polygon = new List<(double Time, double Row)>();
        if (rowBounds.Count == 0)
        {
            return polygon;
        }

        void Add(double time, double row)
        {
            var point = (time, row);
            if (polygon.Count == 0 || polygon[^1] != point)
            {
                polygon.Add(point);
            }
        }
        Add(rowBounds[0].Left, firstRow);
        Add(rowBounds[0].Right, firstRow);
        for (int index = 0; index < rowBounds.Count; index++)
        {
            int boundary = firstRow + index + 1;
            Add(rowBounds[index].Right, boundary);
            if (index + 1 < rowBounds.Count)
            {
                Add(rowBounds[index + 1].Right, boundary);
            }
        }
        Add(rowBounds[^1].Left, firstRow + rowBounds.Count);
        for (int index = rowBounds.Count - 1; index > 0; index--)
        {
            int boundary = firstRow + index;
            Add(rowBounds[index].Left, boundary);
            Add(rowBounds[index - 1].Left, boundary);
        }
        Add(rowBounds[0].Left, firstRow);
        return polygon;
    }
    private void DrawLaneButton(Graphics g, int row, int button, string text, Color color)
    {
        Rectangle bounds = LaneButtonRect(row, button);
        using var brush = new SolidBrush(color); g.FillRectangle(brush, bounds);
        TextRenderer.DrawText(g, text, Font, bounds, color == Color.LightGreen ? Color.Black : Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
    private Rectangle ClipRect(int row, MixClip c) => new(TimeX(c.Start), Ruler + (row - vertical.Value) * LaneHeight + 3,
        Math.Max(2, (int)Math.Round(Arrangement.ClipDuration(c) * pixelsPerSecond)), LaneHeight - 7);
    private void DrawWave(Graphics g, Rectangle rect, MixClip clip, MixSource source, bool translucent = false)
    {
        int channels = source.Channels; int top = rect.Top + 23, height = rect.Height - 25;
        if (!wavePeaks.TryGetValue((source.Id, channels), out var peaks))
        {
            QueueWavePeakBuild(source, channels);
            return;
        }
        Color waveform = VisualColor(Arrangement.Visual.Waveform);
        using var pen = new Pen(translucent ? Color.FromArgb(175, waveform) : waveform);
        RectangleF visible = g.VisibleClipBounds;
        int first = Math.Max(Math.Max(rect.Left, Header), (int)Math.Floor(visible.Left));
        int last = Math.Min(Math.Min(rect.Right, canvas.Width), (int)Math.Ceiling(visible.Right));
        for (int x = first; x < last; x++)
        {
            double fraction = (x - rect.Left) / (double)Math.Max(1, rect.Width);
            int frame = (int)((clip.SourceOffset + fraction * clip.SourceDuration) * source.SampleRate);
            int span = Math.Max(1, (int)(clip.SourceDuration * source.SampleRate / Math.Max(1, rect.Width)));
            for (int ch = 0; ch < Math.Min(channels, 8); ch++)
            {
                float peak = 0;
                if (span >= 256)
                {
                    for (int block = frame / 256; block <= Math.Min(peaks[ch].Length - 1, (frame + span) / 256); block++)
                    {
                        peak = Math.Max(peak, peaks[ch][block]);
                    }
                }
                else
                {
                    for (int f = frame; f < Math.Min(source.Data.Length / channels, frame + span); f++)
                    {
                        peak = Math.Max(peak, Math.Abs(source.Data[f * channels + ch]));
                    }
                }

                float band = height / (float)Math.Min(channels, 8), mid = top + band * (ch + 0.5f);
                g.DrawLine(pen, x, mid - Math.Min(1, peak) * band * 0.45f, x, mid + Math.Min(1, peak) * band * 0.45f);
            }
        }
    }
    private void QueueWavePeakBuild(MixSource source, int channels)
    {
        var key = (source.Id, channels);
        if (!wavePeakBuilds.Add(key))
        {
            return;
        }

        int generation = wavePeakGeneration;
        CancellationToken token = wavePeakCancellation.Token;
        Task<float[][]> build = Task.Run(() => CalculateWavePeaks(source, channels, token), token);
        _ = build.ContinueWith(task =>
        {
            if (released || IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (generation != wavePeakGeneration)
                    {
                        return;
                    }

                    wavePeakBuilds.Remove(key);
                    if (task.IsCanceled)
                    {
                        return;
                    }

                    if (task.IsFaulted)
                    {
                        Exception error = task.Exception?.GetBaseException() ?? new InvalidOperationException("Waveform preparation failed.");
                        LogManager.Log(error);
                        status.Text = "Waveform preparation failed: " + error.Message;
                        return;
                    }
                    if (Arrangement.Sources.TryGetValue(source.Id, out MixSource? current) && ReferenceEquals(current, source))
                    {
                        wavePeaks[key] = task.Result;
                        canvas.Invalidate();
                    }
                }));
            }
            catch (InvalidOperationException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private static float[][] CalculateWavePeaks(MixSource source, int channels, CancellationToken token)
    {
        int frames = source.Data.Length / channels;
        int blocks = (frames + 255) / 256;
        var peaks = Enumerable.Range(0, Math.Min(channels, 8)).Select(_ => new float[blocks]).ToArray();
        for (int frame = 0; frame < frames; frame++)
        {
            if ((frame & 65535) == 0)
            {
                token.ThrowIfCancellationRequested();
            }

            for (int channel = 0; channel < peaks.Length; channel++)
            {
                peaks[channel][frame / 256] = Math.Max(peaks[channel][frame / 256], Math.Abs(source.Data[frame * channels + channel]));
            }
        }
        return peaks;
    }
    private void ResetWavePeakCache()
    {
        wavePeakCancellation.Cancel();
        wavePeakCancellation.Dispose();
        wavePeakCancellation = new();
        wavePeakGeneration++;
        wavePeakBuilds.Clear();
        wavePeaks.Clear();
    }
    private void MouseDownTimeline(object? sender, MouseEventArgs e)
    {
        canvas.Focus();
        bool rulerSeek = e.Button == MouseButtons.Left && e.Y < Ruler && e.X >= Header;
        if (busy || PlaybackLocksEdits && !rulerSeek)
        {
            return;
        }

        Guid? previousSelectedClip = selectedClip;
        lastPointer = e.Location;
        if (pastePreview) { if (e.Button == MouseButtons.Left && e.X >= Header && e.Y >= Ruler)
            {
                PlacePastePreview();
            }
            else if (e.Button == MouseButtons.Right)
            {
                CancelPastePreview();
            }
            return; }
        // A right click must not collapse an existing range/multiselection or
        // silently retarget it to the segment/empty space under the pointer.
        int row = RowAt(e.Y);
        if (e.Button == MouseButtons.Right)
        {
            if (this.TryMergeSegmentBoundary(e.Location))
            {
                return;
            }
            // Right-click on a video clip → video-specific context menu.
            if (row >= 0 && row < Arrangement.Lanes.Count && e.X >= Header && e.Y >= Ruler)
            {
                var videoClip = Arrangement.Lanes[row].Clips.LastOrDefault(c => ClipRect(row, c).Contains(e.Location));
                if (videoClip is { } vc && vc.IsVideo)
                {
                    var lane = Arrangement.Lanes[row];
                    selectedLane = lane.Id;
                    selectedClip = vc.Id;
                    ShowVideoContextMenu(e.Location, vc, lane);
                    return;
                }
            }
            ShowMenu(e.Location); return;
        }
        selectedLane = row >= 0 && row < Arrangement.Lanes.Count ? Arrangement.Lanes[row].Id : null;
        selectedClip = row >= 0 && row < Arrangement.Lanes.Count
            ? Arrangement.Lanes[row].Clips.LastOrDefault(c => e.X >= Header && ClipRect(row, c).Contains(e.Location))?.Id : null;
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        down = e.Location; originalPointerTime = XTime(e.X); dragBefore = Arrangement.Capture();
        selectionAdditive = ModifierKeys.HasFlag(Keys.Control); selectingWhole = selectionAdditive;
        selectionGestureMoved = false;
        laneNameClickCandidate = null;
        selectionClickCandidate = selectionAdditive && e.X >= Header && e.Y >= Ruler ? selectedClip : null;
        selectionClickWasSelected = selectionClickCandidate is { } candidate && selectedClips.Contains(candidate);
        lassoPolygon.Clear();
        additiveSelection.Clear();
        if (selectionAdditive)
        {
            if (previousSelectedClip is { } previousId) { selectedClips.Add(previousId); fullSelectedClips.Add(previousId); }
            additiveSelection.UnionWith(selectedClips);
        }
        if (row >= 0 && row < Arrangement.Lanes.Count)
        {
            var lane = Arrangement.Lanes[row];
            if (LaneButtonRect(row, 0).Contains(e.Location)) { lane.Solo = !lane.Solo; Changed(); return; }
            if (LaneButtonRect(row, 1).Contains(e.Location)) { lane.Mute = !lane.Mute; Changed(); return; }
            if (e.X < Header)
            {
                if (LaneVolumeRect(row).Contains(e.Location)) { dragMode = 7; SetLaneGain(row, e.X); }
                else if (LaneNameRect(row).Contains(e.Location))
                {
                    laneNameClickCandidate = lane.Id; dragMode = 6; draggedLane = lane.Id;
                    reorderTarget = row; reorderMoved = false; canvas.Cursor = Cursors.SizeNS;
                }
                else { dragMode = 6; draggedLane = lane.Id; reorderTarget = row; reorderMoved = false; canvas.Cursor = Cursors.SizeNS; }
                canvas.Capture = true; return;
            }
        }
        if (e.Y < Ruler && e.X >= Header)
        {
            rulerOriginalLoopStart = Arrangement.LoopStart; rulerOriginalLoopEnd = Arrangement.LoopEnd;
            caret = manualCaret = Arrangement.SnapTime(XTime(e.X), ModifierKeys.HasFlag(Keys.Shift)); dragMode = 4;
        }
        else if (selectionAdditive && e.X >= Header && row >= 0 && row < Arrangement.Lanes.Count && Clip is not { IsVideo: true })
        {
            dragMode = 5;
        }
        else if (Clip is { } clip)
        {
            var rect = ClipRect(row, clip);
            if (clip.IsVideo)
            {
                SelectWholeClip(clip.Id, selectionAdditive);
                dragMode = e.X - rect.Left < 7 ? 2 : rect.Right - e.X < 7 ? 3 : 1;
                videoDragBefore = CaptureVideoUndoState();
            }
            else
            {
                // Only the title handle moves clips. Waveforms are for selecting audio regions.
                dragMode = e.Y < rect.Top + 21 ? (e.X - rect.Left < 7 ? 2 : rect.Right - e.X < 7 ? 3 : 1) : 5;
                videoDragBefore = null;
            }
            originalStart = clip.Start; originalOffset = clip.SourceOffset; originalDuration = clip.SourceDuration;
            originalLinkedAudioOffset = 0;
            originalLinkedAudioDuration = 0;
            originalLinkedAudioStart = 0;
            if (clip.IsVideo && clip.LinkedClipId is Guid linkedAudioId)
            {
                MixClip? linkedAudio = Arrangement.Lanes.SelectMany(lane => lane.Clips).FirstOrDefault(candidate => candidate.Id == linkedAudioId);
                if (linkedAudio != null)
                {
                    originalLinkedAudioOffset = linkedAudio.SourceOffset;
                    originalLinkedAudioDuration = linkedAudio.SourceDuration;
                    originalLinkedAudioStart = linkedAudio.Start;
                }
            }
            dragOriginalStarts.Clear();
            if (dragMode == 1)
            {
                MixClip[] moving = !clip.IsVideo && selectedClips.Count > 1 && selectedClips.Contains(clip.Id)
                    ? Arrangement.Lanes.SelectMany(lane => lane.Clips).Where(value => selectedClips.Contains(value.Id)).ToArray()
                    : [clip];
                foreach (MixClip grouped in moving)
                {
                    dragOriginalStarts[grouped.Id] = grouped.Start;
                }
            }
            if (dragMode != 5 && !clip.IsVideo)
            {
                ClearRangeSelection();
            }
        }
        else if (e.X >= Header && row >= 0 && row < Arrangement.Lanes.Count)
        {
            dragMode = 5;
        }

        if (dragMode == 5)
        {
            if (!selectionAdditive)
            {
                ClearRangeSelection();
            }

            selectedClip = null;
            UpdateRangeSelection(e.Location);
        }
        canvas.Capture = dragMode != 0; canvas.Invalidate();
    }
    private sealed record SegmentBoundary(
        Guid LaneId,
        IReadOnlyList<Guid> ClipIds,
        double Time,
        bool IsOverlapGroup)
    {
        public Guid LeftClipId => this.ClipIds[0];
        public Guid RightClipId => this.ClipIds[1];
    }

    private SegmentBoundary? FindSegmentBoundary(Point point)
    {
        if (point.X < Header)
        {
            return null;
        }

        int row = RowAt(point.Y);
        if (row < 0 || row >= Arrangement.Lanes.Count)
        {
            return null;
        }

        MixLane lane = Arrangement.Lanes[row];
        if (Arrangement.OverlapMode != MixOverlapMode.DockNoOverlap)
        {
            return this.FindOverlapSegmentBoundary(point, lane);
        }

        SegmentBoundary? closest = null; double closestDistance = 5.01;
        foreach (MixClip left in lane.Clips)
        {
            double leftEnd = left.Start + Arrangement.ClipDuration(left);
            foreach (MixClip right in lane.Clips)
            {
                if (left.Id == right.Id || right.Start < left.Start ||
                    Math.Abs(leftEnd - right.Start) > 0.5 / MixEffectEditSession.SampleRate)
                {
                    continue;
                }

                int boundaryX = TimeX((leftEnd + right.Start) * 0.5);
                double distance = Math.Abs(point.X - boundaryX);
                if (distance < closestDistance)
                {
                    closestDistance = distance; closest = new(lane.Id, [left.Id, right.Id],
                        leftEnd, false);
                }
            }
        }
        return closest;
    }

    private SegmentBoundary? FindOverlapSegmentBoundary(Point point, MixLane lane)
    {
        SegmentBoundary? closest = null;
        double closestDistance = 5.01;
        foreach (List<MixClip> group in this.ConnectedSegmentGroups(lane))
        {
            if (group.Count < 2)
            {
                continue;
            }

            double groupStart = group.Min(clip => clip.Start);
            double groupEnd = group.Max(clip => clip.Start + Arrangement.ClipDuration(clip));
            bool hasOverlap = group.Any(left => group.Any(right =>
                left.Id != right.Id
                && left.Start < right.Start + Arrangement.ClipDuration(right)
                && left.Start + Arrangement.ClipDuration(left) > right.Start));
            double[] boundaries = group.SelectMany(clip =>
                    new[] { clip.Start, clip.Start + Arrangement.ClipDuration(clip) })
                .Where(boundary => boundary > groupStart + 0.5 / MixEffectEditSession.SampleRate
                    && boundary < groupEnd - 0.5 / MixEffectEditSession.SampleRate)
                .Distinct()
                .ToArray();
            foreach (double boundaryTime in boundaries)
            {
                double distance = Math.Abs(point.X - TimeX(boundaryTime));
                if (distance < closestDistance)
                {
                    closestDistance = distance;
                    closest = new SegmentBoundary(
                        lane.Id,
                        group.Select(clip => clip.Id).ToArray(),
                        boundaryTime,
                        hasOverlap);
                }
            }
        }

        return closest;
    }

    private List<List<MixClip>> ConnectedSegmentGroups(MixLane lane)
    {
        var groups = new List<List<MixClip>>();
        List<MixClip> ordered = lane.Clips.OrderBy(clip => clip.Start).ToList();
        double groupEnd = double.NegativeInfinity;
        foreach (MixClip clip in ordered)
        {
            double clipEnd = clip.Start + Arrangement.ClipDuration(clip);
            if (groups.Count == 0
                || clip.Start > groupEnd + 0.5 / MixEffectEditSession.SampleRate)
            {
                groups.Add([clip]);
                groupEnd = clipEnd;
                continue;
            }

            groups[^1].Add(clip);
            groupEnd = Math.Max(groupEnd, clipEnd);
        }

        return groups;
    }

    private bool TryFindSegmentBoundary(Point point, out SegmentBoundary boundary)
    {
        boundary = this.FindSegmentBoundary(point)!;
        return boundary is not null;
    }

    private bool TryMergeSegmentBoundary(Point point)
    {
        if (!this.TryFindSegmentBoundary(point, out SegmentBoundary boundary))
        {
            return false;
        }

        MixLane lane = Arrangement.Lanes.Single(value => value.Id == boundary.LaneId);
        MixClip[] clips = boundary.ClipIds.Select(id => lane.Clips.Single(value => value.Id == id)).ToArray();
        MixClip left = clips[0], right = clips[1];
        if (clips.Length == 2 && !boundary.IsOverlapGroup
            && this.CanMergeWithoutRendering(lane, left, right))
        {
            this.CommitSegmentMerge(lane, left, right);
        }
        else
        {
            _ = this.MergeSegmentBoundaryAsync(boundary);
        }

        return true;
    }

    private bool CanMergeWithoutRendering(MixLane lane, MixClip left, MixClip right)
    {
        if (left.SourceId != right.SourceId || left.TempoMode != right.TempoMode || left.Gain != right.Gain ||
            left.FadeOut != 0 || right.FadeIn != 0 || lane.AutoCrossfade ||
            left.HasRenderedEnvelope != right.HasRenderedEnvelope)
        {
            return false;
        }

        MixSource source = Arrangement.Sources[left.SourceId];
        return Math.Abs(left.SourceOffset + left.SourceDuration - right.SourceOffset) <= 0.5 / source.SampleRate;
    }

    private Task MergeSegmentBoundaryAsync(SegmentBoundary boundary) => this.RunAsync(async token =>
    {
        string originalAudioKey = MixAudioHistory.Key(Arrangement);
        using var snapshot = new MixArrangement();
        snapshot.Restore(Arrangement.Capture());
        foreach (var source in Arrangement.Sources)
        {
            snapshot.Sources.Add(source.Key, source.Value);
        }

        MixLane lane = snapshot.Lanes.Single(value => value.Id == boundary.LaneId);
        MixClip[] clips = boundary.ClipIds.Select(id => lane.Clips.Single(value => value.Id == id)).ToArray();
        MixSource merged = clips.Length == 2 && !boundary.IsOverlapGroup
            ? await MixRenderer.RenderAdjacentClipsAsync(snapshot, lane, clips[0], clips[1], token)
            : await MixRenderer.RenderClipGroupAsync(snapshot, lane, boundary.ClipIds, token);
        token.ThrowIfCancellationRequested();
        if (MixAudioHistory.Key(Arrangement) != originalAudioKey)
        {
            throw new InvalidOperationException("The mix changed while its segments were being merged. Please retry.");
        }

        MixLane currentLane = Arrangement.Lanes.Single(value => value.Id == boundary.LaneId);
        MixClip[] current = boundary.ClipIds.Select(id => currentLane.Clips.Single(value => value.Id == id)).ToArray();
        if (current.Length != clips.Length)
        {
            throw new InvalidOperationException("The segment boundary changed while rendering. Please retry.");
        }

        this.CommitSegmentGroup(currentLane, current, merged);
    });

    private void CommitSegmentMerge(MixLane lane, MixClip left, MixClip right, MixSource? rendered = null)
    {
        if (rendered is null)
        {
            left.SourceDuration = right.SourceOffset + right.SourceDuration - left.SourceOffset;
            left.FadeOut = right.FadeOut;
        }
        else
        {
            Arrangement.Sources.Add(rendered.Id, rendered);
            left.SourceId = rendered.Id; left.SourceOffset = 0; left.SourceDuration = rendered.Duration;
            left.Gain = 1; left.FadeIn = left.FadeOut = 0; left.TempoMode = ClipTempoMode.Original;
            left.HasRenderedEnvelope = true;
        }
        lane.Clips.Remove(right);
        if (selectedClip == right.Id)
        {
            selectedClip = left.Id;
        }

        if (selectedClips.Remove(right.Id))
        {
            selectedClips.Add(left.Id);
        }

        if (fullSelectedClips.Remove(right.Id))
        {
            fullSelectedClips.Add(left.Id);
        }

        if (additiveSelection.Remove(right.Id))
        {
            additiveSelection.Add(left.Id);
        }

        Changed();
        status.Text = "Adjacent segments merged. Ctrl+Z / Ctrl+Y available.";
    }

    private void CommitSegmentGroup(MixLane lane, IReadOnlyList<MixClip> clips, MixSource rendered)
    {
        MixClip anchor = clips.OrderBy(clip => clip.Start)
            .ThenBy(clip => lane.Clips.IndexOf(clip))
            .First();
        double start = clips.Min(clip => clip.Start);
        HashSet<Guid> removed = clips.Where(clip => clip.Id != anchor.Id)
            .Select(clip => clip.Id)
            .ToHashSet();
        Arrangement.Sources.Add(rendered.Id, rendered);
        anchor.Start = start;
        anchor.SourceId = rendered.Id;
        anchor.SourceOffset = 0;
        anchor.SourceDuration = rendered.Duration;
        anchor.Gain = 1;
        anchor.FadeIn = anchor.FadeOut = 0;
        anchor.TempoMode = ClipTempoMode.Original;
        anchor.HasRenderedEnvelope = true;
        lane.Clips.RemoveAll(clip => removed.Contains(clip.Id));
        if (selectedClip is Guid selected && removed.Contains(selected))
        {
            selectedClip = anchor.Id;
        }

        if (selectedClips.Overlaps(removed))
        {
            selectedClips.ExceptWith(removed);
            selectedClips.Add(anchor.Id);
        }
        if (fullSelectedClips.Overlaps(removed))
        {
            fullSelectedClips.ExceptWith(removed);
            fullSelectedClips.Add(anchor.Id);
        }
        if (additiveSelection.Overlaps(removed))
        {
            additiveSelection.ExceptWith(removed);
            additiveSelection.Add(anchor.Id);
        }
        Changed();
        status.Text = $"{clips.Count} connected segments merged. Ctrl+Z / Ctrl+Y available.";
    }

    private void MouseMoveTimeline(object? sender, MouseEventArgs e)
    {
        lastPointer = e.Location;
        if (PlaybackLocksEdits && dragMode != 4)
        {
            return;
        }

        if (pastePreview) { canvas.Invalidate(); return; }
        if (dragMode == 0)
        {
            int row = RowAt(e.Y);
            var hit = row >= 0 && row < Arrangement.Lanes.Count
                ? Arrangement.Lanes[row].Clips.LastOrDefault(c => ClipRect(row, c).Contains(e.Location)) : null;
            if (hit is { IsVideo: true })
            {
                this.interactionHints.SetToolTip(canvas, string.Empty);
                UpdateVideoHoverPreview(hit, e.Location);
            }
            else
            {
                ClearVideoHoverPreview();
                if (this.TryFindSegmentBoundary(e.Location, out SegmentBoundary boundary))
                {
                    canvas.Cursor = boundary.IsOverlapGroup || boundary.ClipIds.Count > 2
                        ? Cursors.SizeAll
                        : Cursors.Hand;
                    this.interactionHints.SetToolTip(canvas, boundary.ClipIds.Count > 2
                        ? $"Right-click to merge all {boundary.ClipIds.Count} connected segments."
                        : "Right-click this boundary to remove it and merge the connected segments.");
                    return;
                }
                this.interactionHints.SetToolTip(canvas, TimelineHint);
            }
            if (hit != null && e.X >= Header)
            {
                var rect = ClipRect(row, hit);
                canvas.Cursor = e.Y >= rect.Top + 21 ? Cursors.Cross : e.X - rect.Left < 7 || rect.Right - e.X < 7 ? Cursors.SizeWE : Cursors.Hand;
            }
            else
            {
                canvas.Cursor = e.X >= Header ? Cursors.Cross : row >= 0 && row < Arrangement.Lanes.Count
                ? LaneVolumeRect(row).Contains(e.Location) ? Cursors.Hand : Cursors.SizeNS : Cursors.Default;
            }

            return;
        }
        if (dragMode == 5)
        {
            UpdateSelectionMode(ModifierKeys.HasFlag(Keys.Control));
            if (Math.Abs(e.X - down.X) + Math.Abs(e.Y - down.Y) > 3)
            {
                selectionGestureMoved = true;
                selectionClickCandidate = null;
            }
            if (!selectionAdditive || selectionGestureMoved)
            {
                UpdateRangeSelection(e.Location);
            }

            return;
        }
        if (dragMode == 6)
        {
            if (Math.Abs(e.Y - down.Y) < SystemInformation.DragSize.Height / 2)
            {
                return;
            }

            reorderMoved = true;
            laneNameClickCandidate = null;
            int maximumValue = Math.Max(0, vertical.Maximum - vertical.LargeChange + 1);
            if (e.Y < Ruler + 12 && vertical.Value > 0)
            {
                vertical.Value--;
            }
            else if (e.Y > canvas.Height - 12 && vertical.Value < maximumValue)
            {
                vertical.Value++;
            }

            reorderTarget = Math.Clamp((int)Math.Floor((e.Y - Ruler) / (double)LaneHeight + 0.5) + vertical.Value, 0, Arrangement.Lanes.Count);
            canvas.Invalidate(); return;
        }
        if (dragMode == 7) { SetLaneGain(Arrangement.Lanes.FindIndex(l => l.Id == selectedLane), e.X); return; }
        if (dragMode == 4)
        {
            Arrangement.LoopStart = Math.Max(0, Arrangement.SnapTime(Math.Min(XTime(down.X), XTime(e.X)), ModifierKeys.HasFlag(Keys.Shift)));
            Arrangement.LoopEnd = Math.Max(0, Arrangement.SnapTime(Math.Max(XTime(down.X), XTime(e.X)), ModifierKeys.HasFlag(Keys.Shift)));
        }
        else if (Clip is { } c && Arrangement.Sources.TryGetValue(c.SourceId, out var s))
        {
            this.AutoPanClipDrag(e.X);
            double delta = XTime(e.X) - originalPointerTime, factor = Arrangement.Rate(c);
            if (dragMode == 1)
            {
                var group = Arrangement.Lanes.SelectMany(lane => lane.Clips)
                    .Where(clip => dragOriginalStarts.ContainsKey(clip.Id)).ToList();
                if (group.Count == 0)
                {
                    group.Add(c);
                }

                int currentRow = Arrangement.Lanes.FindIndex(lane => lane.Clips.Contains(c));
                int targetRow = Arrangement.Lanes.Count > 0 ? Math.Clamp(RowAt(e.Y), 0, Arrangement.Lanes.Count - 1) : currentRow;
                if (c.IsVideo)
                {
                    targetRow = currentRow;
                    double desired = Arrangement.SnapTime(originalStart + delta, ModifierKeys.HasFlag(Keys.Shift));
                    c.Start = FindVideoDropStart(_videoLane ?? Arrangement.Lanes.First(lane => lane.IsVideo), desired,
                        Arrangement.ClipDuration(c), c.Id);
                    SyncLinkedVideoAudio(c, originalOffset, originalDuration, originalStart,
                        originalLinkedAudioOffset, originalLinkedAudioDuration, originalLinkedAudioStart);
                    canvas.Invalidate();
                    return;
                }
                Dictionary<Guid, double> starts = group.ToDictionary(clip => clip.Id,
                    clip => dragOriginalStarts.TryGetValue(clip.Id, out double start) ? start : clip.Start);
                double requestedDelta = Arrangement.SnapTime(originalStart + delta, ModifierKeys.HasFlag(Keys.Shift)) - originalStart;
                double moveDelta = delta;
                if (Arrangement.OverlapMode == MixOverlapMode.DockNoOverlap && currentRow >= 0 && targetRow >= 0)
                {
                    MixLane targetLane = Arrangement.Lanes[targetRow];
                    moveDelta = this.ClampDockedMoveDelta(targetLane, group, starts, requestedDelta);
                    if (!this.CanPlaceDockedGroup(targetLane, group, starts, moveDelta) && targetRow != currentRow)
                    {
                        targetRow = currentRow; targetLane = Arrangement.Lanes[currentRow];
                        moveDelta = this.ClampDockedMoveDelta(targetLane, group, starts, requestedDelta);
                    }
                    if (!this.CanPlaceDockedGroup(targetLane, group, starts, moveDelta))
                    {
                        moveDelta = 0;
                    }
                }
                else if (Arrangement.OverlapMode != MixOverlapMode.DockNoOverlap)
                {
                    moveDelta = requestedDelta;
                }
                if (currentRow >= 0 && targetRow >= 0 && targetRow != currentRow)
                {
                    MixLane targetLane = Arrangement.Lanes[targetRow];
                    foreach (MixClip grouped in group)
                    {
                        MixLane? oldLane = Arrangement.Lanes.FirstOrDefault(lane => lane.Clips.Contains(grouped));
                        if (oldLane is not null && oldLane != targetLane)
                        { oldLane.Clips.Remove(grouped); targetLane.Clips.Add(grouped); }
                    }
                    selectedLane = targetLane.Id;
                }
                if (Arrangement.OverlapMode == MixOverlapMode.DockNoOverlap)
                {
                    foreach (MixClip grouped in group)
                    {
                        grouped.Start = starts[grouped.Id] + moveDelta;
                    }
                }
                else
                {
                    c.Start = Arrangement.SnapTime(originalStart + delta, ModifierKeys.HasFlag(Keys.Shift));
                    foreach (MixClip grouped in group)
                    {
                        if (grouped.Id != c.Id)
                        {
                            double groupStart = starts[grouped.Id];
                            grouped.Start = Arrangement.SnapTime(groupStart + delta, ModifierKeys.HasFlag(Keys.Shift));
                        }
                    }
                }
            }
            else if (dragMode == 2)
            {
                double start = Arrangement.SnapTime(originalStart + delta, ModifierKeys.HasFlag(Keys.Shift));
                double sourceLength = c.IsVideo ? s.VideoDuration : s.Duration;
                double offset = Math.Clamp(originalOffset + (start - originalStart) * factor, 0, originalOffset + originalDuration - 0.001);
                offset = Math.Min(offset, sourceLength - 0.001);
                c.Start = originalStart + (offset - originalOffset) / factor; c.SourceOffset = offset; c.SourceDuration = originalDuration - offset + originalOffset;
                if (c.IsVideo)
                {
                    SyncLinkedVideoAudio(c, originalOffset, originalDuration, originalStart,
                    originalLinkedAudioOffset, originalLinkedAudioDuration, originalLinkedAudioStart);
                }
            }
            else if (dragMode == 3)
            {
                double end = Arrangement.SnapTime(originalStart + originalDuration / factor + delta, ModifierKeys.HasFlag(Keys.Shift));
                double sourceLength = c.IsVideo ? s.VideoDuration : s.Duration;
                c.SourceDuration = Math.Clamp((end - c.Start) * factor, 0.001, sourceLength - c.SourceOffset);
                if (c.IsVideo)
                {
                    SyncLinkedVideoAudio(c, originalOffset, originalDuration, originalStart,
                    originalLinkedAudioOffset, originalLinkedAudioDuration, originalLinkedAudioStart);
                }
            }
        }
        canvas.Invalidate();
    }
    private double ClampDockedMoveDelta(MixLane targetLane, IReadOnlyList<MixClip> moving,
        IReadOnlyDictionary<Guid, double> originalStarts, double requestedDelta)
    {
        if (Math.Abs(requestedDelta) < 1e-12)
        {
            return 0;
        }

        var movingIds = moving.Select(clip => clip.Id).ToHashSet();
        var blocked = new List<(double Start, double End)>();
        foreach (MixClip clip in moving)
        {
            double start = originalStarts[clip.Id], end = start + Arrangement.ClipDuration(clip);
            foreach (MixClip obstacle in targetLane.Clips.Where(other => !movingIds.Contains(other.Id)))
            {
                double obstacleStart = obstacle.Start, obstacleEnd = obstacleStart + Arrangement.ClipDuration(obstacle);
                double blockedStart = obstacleStart - end, blockedEnd = obstacleEnd - start;
                if (blockedEnd > blockedStart)
                {
                    blocked.Add((blockedStart, blockedEnd));
                }
            }
        }

        if (requestedDelta > 0)
        {
            double escape = blocked.Where(interval => interval.Start < 0 && interval.End > 0)
                .Select(interval => interval.End).DefaultIfEmpty(0).Max();
            if (escape > 0)
            {
                double previous;
                do
                {
                    previous = escape;
                    foreach ((double start, double end) in blocked)
                    {
                        if (start < escape && end > escape)
                        {
                            escape = end;
                        }
                    }
                } while (escape > previous);
                return requestedDelta <= escape ? escape : blocked
                    .Where(interval => interval.Start >= escape && interval.Start < requestedDelta)
                    .Select(interval => interval.Start).DefaultIfEmpty(requestedDelta).Min();
            }
            return blocked.Where(interval => interval.Start >= 0 && interval.Start < requestedDelta && interval.End > 0)
                .Select(interval => interval.Start).DefaultIfEmpty(requestedDelta).Min();
        }

        double leftEscape = blocked.Where(interval => interval.Start < 0 && interval.End > 0)
            .Select(interval => interval.Start).DefaultIfEmpty(0).Min();
        if (leftEscape < 0)
        {
            double previous;
            do
            {
                previous = leftEscape;
                foreach ((double start, double end) in blocked)
                {
                    if (end > leftEscape && start < leftEscape)
                    {
                        leftEscape = start;
                    }
                }
            } while (leftEscape < previous);
            return requestedDelta >= leftEscape ? leftEscape : blocked
                .Where(interval => interval.End <= leftEscape && interval.End > requestedDelta)
                .Select(interval => interval.End).DefaultIfEmpty(requestedDelta).Max();
        }
        return blocked.Where(interval => interval.End <= 0 && interval.End > requestedDelta)
            .Select(interval => interval.End).DefaultIfEmpty(requestedDelta).Max();
    }

    private bool CanPlaceDockedGroup(MixLane targetLane, IReadOnlyList<MixClip> moving,
        IReadOnlyDictionary<Guid, double> originalStarts, double delta)
    {
        for (int first = 0; first < moving.Count; first++)
        {
            MixClip clip = moving[first];
            double start = originalStarts[clip.Id] + delta, end = start + Arrangement.ClipDuration(clip);
            for (int second = first + 1; second < moving.Count; second++)
            {
                MixClip other = moving[second];
                double otherStart = originalStarts[other.Id] + delta, otherEnd = otherStart + Arrangement.ClipDuration(other);
                if (start < otherEnd && end > otherStart)
                {
                    return false;
                }
            }
            foreach (MixClip obstacle in targetLane.Clips.Where(other => moving.All(value => value.Id != other.Id)))
            {
                double obstacleEnd = obstacle.Start + Arrangement.ClipDuration(obstacle);
                if (start < obstacleEnd && end > obstacle.Start)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private double FindDockedDropStart(MixLane lane, double desiredStart, double duration)
    {
        double candidate = desiredStart;
        for (int attempt = 0; attempt <= lane.Clips.Count; attempt++)
        {
            MixClip? collision = lane.Clips.OrderBy(clip => clip.Start).FirstOrDefault(clip =>
                candidate < clip.Start + Arrangement.ClipDuration(clip) && candidate + duration > clip.Start);
            if (collision is null)
            {
                return candidate;
            }

            candidate = collision.Start + Arrangement.ClipDuration(collision);
        }
        throw new InvalidOperationException("The audio could not be docked without overlapping another segment.");
    }
    private void MouseUpTimeline(object? sender, MouseEventArgs e)
    {
        if (PlaybackLocksEdits && dragMode != 4)
        {
            return;
        }

        if (dragMode == 0)
        {
            return;
        }

        lastPointer = e.Location;
        if (dragMode == 6 && Math.Abs(e.Y - down.Y) >= SystemInformation.DragSize.Height / 2)
        { reorderMoved = true; laneNameClickCandidate = null; }
        Guid? renameLane = dragMode == 6 && !reorderMoved ? laneNameClickCandidate : null;
        if (dragMode == 6 && draggedLane is { } laneId && reorderMoved)
        {
            reorderTarget = Math.Clamp((int)Math.Floor((e.Y - Ruler) / (double)LaneHeight + 0.5) + vertical.Value, 0, Arrangement.Lanes.Count);
            MoveLane(laneId, reorderTarget);
            draggedLane = null; reorderTarget = -1;
        }
        if (dragMode == 1 && Clip is { } clip && !clip.IsVideo)
        {
            int target = RowAt(e.Y);
            var group = dragOriginalStarts.Count > 0
                ? Arrangement.Lanes.SelectMany(l => l.Clips).Where(c => dragOriginalStarts.ContainsKey(c.Id)).ToList()
                : new List<MixClip> { clip };
            if (Arrangement.OverlapMode == MixOverlapMode.DockNoOverlap && target >= 0 && target < Arrangement.Lanes.Count)
            {
                var currentStarts = group.ToDictionary(value => value.Id, value => value.Start);
                if (!this.CanPlaceDockedGroup(Arrangement.Lanes[target], group, currentStarts, 0))
                {
                    target = Arrangement.Lanes.FindIndex(lane => lane.Clips.Contains(clip));
                }
            }
            if (target >= 0 && target < Arrangement.Lanes.Count)
            {
                foreach (var grouped in group)
                {
                    var oldLane = Arrangement.Lanes.FirstOrDefault(l => l.Clips.Contains(grouped));
                    if (oldLane != null && oldLane != Arrangement.Lanes[target])
                    { oldLane.Clips.Remove(grouped); Arrangement.Lanes[target].Clips.Add(grouped); }
                }
                selectedLane = Arrangement.Lanes[target].Id;
            }
        }
        dragOriginalStarts.Clear();
        bool rulerDrag = dragMode == 4;
        bool rangeDrag = dragMode == 5;
        string? completedVideoDrag = videoDragBefore;
        videoDragBefore = null;
        if (rangeDrag)
        {
            if (Math.Abs(e.X - down.X) + Math.Abs(e.Y - down.Y) > 3)
            {
                selectionGestureMoved = true;
                selectionClickCandidate = null;
            }
            if (!selectionAdditive || selectionGestureMoved)
            {
                UpdateRangeSelection(e.Location);
            }

            if (selectionAdditive && !selectionGestureMoved && selectionClickCandidate is { } clicked)
            {
                if (selectionClickWasSelected) { selectedClips.Remove(clicked); fullSelectedClips.Remove(clicked); selectedClip = null; }
                else { selectedClips.Add(clicked); fullSelectedClips.Add(clicked); selectedClip = clicked; }
                selectionStart = selectionEnd = 0;
                selectionFirstRow = selectionLastRow = -1;
            }
            selectionClickCandidate = null;
            selectionGestureMoved = selectionClickWasSelected = false;
        }
        dragMode = 0; canvas.Capture = false; dragBefore = null;
        if (rulerDrag && Math.Abs(e.X - down.X) < 3)
        {
            Arrangement.LoopStart = rulerOriginalLoopStart; Arrangement.LoopEnd = rulerOriginalLoopEnd;
            if (playback != null)
            {
                playback.SetPosition((long)(caret * playback.SampleRate));
            }

            canvas.Invalidate(); return;
        }
        if (rulerDrag)
        {
            this.UpdateTransportLoop();
        }
        else if (!rangeDrag)
        {
            if (completedVideoDrag is not null)
            {
                CommitVideoEdit(completedVideoDrag);
                ChangedVideo();
            }
            else
            {
                Changed();
            }
        }
        draggedLane = null; reorderTarget = -1; reorderMoved = false;
        canvas.Cursor = Cursors.Default; canvas.Invalidate();
        laneNameClickCandidate = null;
        if (renameLane is { } renameId)
        {
            int row = Arrangement.Lanes.FindIndex(lane => lane.Id == renameId);
            if (row >= 0)
            {
                BeginLaneNameEdit(row);
            }
        }
    }
    private void MoveLane(Guid id, int insertion)
    {
        int old = Arrangement.Lanes.FindIndex(l => l.Id == id);
        if (old < 0)
        {
            return;
        }

        string? videoBefore = Arrangement.Lanes[old].IsVideo ? CaptureVideoUndoState() : null;
        var lane = Arrangement.Lanes[old]; Arrangement.Lanes.RemoveAt(old);
        int target = Math.Clamp(insertion > old ? insertion - 1 : insertion, 0, Arrangement.Lanes.Count);
        Arrangement.Lanes.Insert(target, lane); selectedLane = lane.Id;
        if (videoBefore != null)
        {
            CommitVideoEdit(videoBefore);
        }

        ClearRangeSelection();
    }
    private async void DropAudio(object? sender, DragEventArgs e)
    {
        dragOverActive = false;
        canvas.Invalidate();
        if (busy || PlaybackLocksEdits)
        {
            status.Text = "Stop playback before adding audio.";
            return;
        }
        if (busy || this.windowGroup.IsBlocked)
        {
            return;
        }

        Point p = canvas.PointToClient(new Point(e.X, e.Y)); int row = RowAt(p.Y);
        if (row >= 0 && row < Arrangement.Lanes.Count && Arrangement.Lanes[row].IsVideo)
        {
            status.Text = "Audio clips cannot be placed on the video lane.";
            return;
        }
        var audios = Dragged(e.Data); double start = Arrangement.SnapTime(XTime(p.X), (e.KeyState & 4) != 0);
        foreach (var audio in audios)
        {
            InitializeTempoFromFirstTrack(audio.Bpm > 0 ? audio.Bpm : audio.ScannedBpm);
            bool firstTrack = !Arrangement.Lanes.Any(l => l.Clips.Count > 0);
            float sourceBpm = audio.Bpm > 0 ? audio.Bpm : audio.ScannedBpm;
            ClipTempoMode? mode = ClipTempoMode.Original;
            if (!firstTrack && NeedsTempoMatchPrompt(sourceBpm))
            {
                mode = await ChooseTempoAsync(sourceBpm);
            }

            if (mode == null)
            {
                continue;
            }

            PlaylistStretchSettings? stretchSettings = mode == ClipTempoMode.TimeStretch ? await ConfigureImportStretchAsync(audio) : null;
            if (mode == ClipTempoMode.TimeStretch && stretchSettings == null)
            {
                continue;
            }

            var source = new MixSource { Name = audio.Name, Data = (float[])audio.Data.Clone(), SampleRate = audio.SampleRate,
                Channels = audio.Channels, Bpm = sourceBpm };
            if (mode != ClipTempoMode.Original)
            {
                MixSource original = source; Arrangement.Sources.Add(original.Id, original);
                MixSource? prepared = null;
                status.Text = $"Importing: {mode} to {Arrangement.Bpm:0.##} BPM…";
                await RunAsync(async token => prepared = await MixTempoOrigins.PrepareAsync(Arrangement, original, stretchSettings?.TargetBpm ?? Arrangement.Bpm,
                    Arrangement.Bpm, mode.Value, stretchSettings, token));
                if (prepared == null || closing || released) { Arrangement.Sources.Remove(original.Id); break; }
                source = prepared;
            }
            Arrangement.Sources.Add(source.Id, source);
            MixLane lane;
            if (row >= 0 && row < Arrangement.Lanes.Count)
            {
                lane = Arrangement.Lanes[row];
            }
            else { lane = new() { Name = NextLaneName() }; Arrangement.Lanes.Add(lane); }
            // Honor the overlap mode when placing the dropped audio.
            double clipDur = Math.Max(0.001, source.Duration);
            if (Arrangement.OverlapMode == MixOverlapMode.DockNoOverlap && row >= 0 && row < Arrangement.Lanes.Count)
            {
                double candidate = Arrangement.SnapTime(start, (e.KeyState & 4) != 0);
                start = this.FindDockedDropStart(lane, candidate, clipDur);
            }
            else if (Arrangement.OverlapMode == MixOverlapMode.AllowOverlapOverwrite && row >= 0 && row < Arrangement.Lanes.Count)
            {
                foreach (var existing in lane.Clips.Where(c => c.Start < start + clipDur && c.Start + Arrangement.ClipDuration(c) > start).ToList())
                {
                    lane.Clips.Remove(existing);
                }
            }
            MixClip added = Arrangement.AddClip(lane, source, start);
            added.FadeOut = Math.Min(DropEndFadeSeconds, Arrangement.ClipDuration(added));
            added.FadeOutToSilence = true;
            row++;
        }
        Changed();
    }
    private void ShowMenu(Point point)
    {
        this.timelineContextMenu?.Close();
        var menu = this.CreateTimelineContextMenu(point); this.timelineContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(this.timelineContextMenu, menu))
            {
                this.timelineContextMenu = null;
            }

            if (!IsDisposed && !Disposing && IsHandleCreated)
            {
                BeginInvoke((Action)menu.Dispose);
            }
            else
            {
                menu.Dispose();
            }
        };
        menu.Show(canvas, point);
    }
    internal ContextMenuStrip CreateTimelineContextMenu(Point point)
    {
        if (!this.HasAudioEffectSelection)
        {
            int row = RowAt(point.Y);
            selectedLane = row >= 0 && row < Arrangement.Lanes.Count ? Arrangement.Lanes[row].Id : null;
            selectedClip = row >= 0 && row < Arrangement.Lanes.Count ? Arrangement.Lanes[row].Clips.LastOrDefault(clip =>
                point.X >= Header && ClipRect(row, clip).Contains(point))?.Id : null;
        }
        return this.HasAudioEffectSelection ? this.CreateAudioContextMenu() : this.CreateGeneralContextMenu(point);
    }
    private ContextMenuStrip CreateAudioContextMenu()
    {
        var menu = new ContextMenuStrip { Name = "mixAudioContextMenu", ShowItemToolTips = true };
        void Item(string text, Action action, bool enabled = true) { var item = new ToolStripMenuItem(text) { Enabled = enabled }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        Item("Undo (Ctrl+Z)", Undo, undo.Count > 0); Item("Redo (Ctrl+Y)", Redo, redo.Count > 0);
        ToolStripMenuItem effects = ModularAudience.Forms.Effects.EffectMenuFactory.CreateApplyMenu(this.OpenMixEffect);
        effects.Enabled = !busy && !closing && !this.mixEffectOpening; menu.Items.Add(effects);
        if (this.lastSelectedMixEffect is AudioEffectKind recentEffect)
        {
            menu.Items.Add(new ToolStripSeparator());
            AudioEffectDefinition definition = AudioEffectCatalog.Get(recentEffect);
            ToolStripMenuItem recent = ModularAudience.Forms.Effects.EffectMenuFactory.Create(
                definition.Name, definition.OpensOptions, (_, _) => this.OpenMixEffect(recentEffect));
            recent.Name = "menuItem_lastMixEffect"; recent.Tag = recentEffect;
            recent.ToolTipText = "Quick access to the most recently selected effect.";
            recent.Enabled = !busy && !closing && !this.mixEffectOpening;
            menu.Items.Add(recent);
        }
        menu.Items.Add(new ToolStripSeparator());
        if (selectionFirstRow >= 0 && selectionEnd > selectionStart)
        {
            Item("Set loop to selection", () => { Arrangement.LoopStart = Math.Max(0, selectionStart); Arrangement.LoopEnd = Math.Max(0, selectionEnd); this.UpdateTransportLoop(); });
            Item("Delete selected audio range", DeleteSelectedRange);
            Item("Render selected range → Collection", async () => await ExportSelectedRangeAsync(), SelectedParts().Count > 0);
        }
        else
        {
            Item("Render selection → Collection", async () => await ExportSelectionAsync(), SelectedParts().Count > 0);
        }

        Item("Open selection in Breakbeat Pattern Editor…", async () =>
            await OpenSelectionInBreakbeatPatternEditorAsync(), SelectedParts().Count > 0);
        Item("Copy selection (Ctrl+C)", CopySelection, SelectedParts().Count > 0);
        Item("Cut selection (Ctrl+X)", CutSelection, SelectedParts().Count > 0);
        Item("Repeat selection…", RepeatSelection, SelectedParts().Count > 0 || Clip != null);
        Item("Delete selection (Delete)", DeleteSelection, SelectedParts().Count > 0);
        Item("Clear selection", this.ClearAudioEffectSelection);
        if (Clip is { } clip && SelectedParts().Count <= 1)
        {
            Item("Clip properties…", async () => await EditPropertiesAsync(clip));
            Item("Split at playhead (S)", Split);
            Item("Duplicate (Ctrl+D)", Duplicate);
            foreach (var mode in Enum.GetValues<ClipTempoMode>())
            {
                Item("Tempo: " + mode, () => { clip.TempoMode = mode; Changed(); });
            }

            Item("Set source BPM…", async () =>
            {
                var source = Arrangement.Sources[clip.SourceId];
                string? value = await PromptAsync("Source BPM (0 = unknown)", source.Bpm.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed) && float.IsFinite(parsed) && parsed is >= 0 and <= 400)
                {
                    // Copy source metadata so undo does not mutate an older snapshot's asset.
                    var copy = new MixSource { Name = source.Name, Data = source.Data, SampleRate = source.SampleRate, Channels = source.Channels, Bpm = parsed,
                        TempoOriginId = source.TempoOriginId, TempoOriginScale = source.TempoOriginScale,
                        TempoOriginBpm = source.TempoOriginBpm, TempoRecipe = source.TempoRecipe };
                    Arrangement.Sources.Add(copy.Id, copy); clip.SourceId = copy.Id; Changed();
                }
            });
            Item("Align start to nearest beat", () => { double beat = 60 / Arrangement.Bpm; clip.Start = Math.Round(clip.Start / beat) * beat; Changed(); });
        }
        return menu;
    }
    private ContextMenuStrip CreateGeneralContextMenu(Point point)
    {
        var menu = new ContextMenuStrip { Name = "mixGeneralContextMenu" };
        void Item(string text, Action action, bool enabled = true) { var item = new ToolStripMenuItem(text) { Enabled = enabled }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        Item("Undo (Ctrl+Z)", Undo, undo.Count > 0 || _videoUndo.Count > 0); Item("Redo (Ctrl+Y)", Redo, redo.Count > 0 || _videoRedo.Count > 0);
        Item("View Settings…", ShowViewSettings);
        if (Lane is { } lane)
        {
            Item("Track properties (gain / solo / mute / crossfade)…", async () => await EditPropertiesAsync(lane));
            Item(lane.Mute ? "Unmute track" : "Mute track", () => { lane.Mute = !lane.Mute; Changed(); });
            Item(lane.Solo ? "Unsolo track" : "Solo track", () => { lane.Solo = !lane.Solo; Changed(); });
            Item("Move track up", () => { int index = Arrangement.Lanes.IndexOf(lane); if (index > 0) { Arrangement.Lanes.RemoveAt(index); Arrangement.Lanes.Insert(index - 1, lane); Changed(); } });
            Item("Move track down", () => { int index = Arrangement.Lanes.IndexOf(lane); if (index + 1 < Arrangement.Lanes.Count) { Arrangement.Lanes.RemoveAt(index); Arrangement.Lanes.Insert(index + 1, lane); Changed(); } });
        }
        Item("Remove Track", () =>
        {
            // Direct click: remove the track under the context menu point and, when a
            // multi-selection exists, every affected selected track too. Unlike the
            // chooser below, this does not reopen the removed tracks as TrackViews.
            var lanes = new HashSet<Guid>();
            int row = RowAt(point.Y);
            if (row >= 0 && row < Arrangement.Lanes.Count)
            {
                lanes.Add(Arrangement.Lanes[row].Id);
            }

            foreach (var clipId in selectedClips)
            {
                var lane = Arrangement.Lanes.FirstOrDefault(l => l.Clips.Any(c => c.Id == clipId));
                if (lane != null)
                {
                    lanes.Add(lane.Id);
                }
            }
            if (lanes.Count == 0 && Lane is { } fallback)
            {
                lanes.Add(fallback.Id);
            }

            RemoveTracks(lanes, openTrackView: false);
            menu.Close();
        });
        var remove = new ToolStripMenuItem("Remove Track…");
        var combo = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250 };
        foreach (var option in Arrangement.Lanes)
        {
            combo.Items.Add(new LaneItem(option.Id, option.Name));
        }

        combo.SelectedIndexChanged += (_, _) => { if (combo.SelectedItem is LaneItem item) { RemoveLane(item.Id); menu.Close(); } };
        remove.DropDownItems.Add(combo); menu.Items.Add(remove);
        Item("Add empty track", AddEmptyTrack);
        Item("Paste preview (Ctrl+V)", StartPastePreview, clipboardHistory.Count > 0);
        if (Lane is { } targetLane)
        {
            var insert = new ToolStripMenuItem("Place source audio here");
            var sources = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
            foreach (var source in Arrangement.Sources.Values)
            {
                sources.Items.Add(new LaneItem(source.Id, source.Name));
            }

            double time = Arrangement.SnapTime(XTime(point.X), ModifierKeys.HasFlag(Keys.Shift));
            sources.SelectedIndexChanged += (_, _) =>
            {
                if (sources.SelectedItem is LaneItem item) { Arrangement.AddClip(targetLane, Arrangement.Sources[item.Id], time); Changed(); menu.Close(); }
            };
            insert.DropDownItems.Add(sources); menu.Items.Add(insert);
        }
        Item("Select loop range…", () => EditLoop());
        Item("Fit arrangement horizontally", () => { pixelsPerSecond = Math.Clamp((canvas.Width - Header - 24) / Math.Max(1, Arrangement.Duration), 8, 2000); scroll.Value = 0; canvas.Invalidate(); });
        Item("Rename mix…", RenameMix);
        return menu;
    }
    private sealed record LaneItem(Guid Id, string Name) { public override string ToString() => Name; }
    private void DeleteSelectedRange()
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        if (fullSelectedClips.Count > 0) { DeleteSelection(); return; }
        if (selectionFirstRow < 0 || selectionEnd <= selectionStart)
        {
            return;
        }

        int firstRow = Math.Max(0, selectionFirstRow);
        int lastRow = Math.Min(Arrangement.Lanes.Count - 1, selectionLastRow);
        MixLane[] targetLanes = Arrangement.Lanes.Skip(firstRow).Take(lastRow - firstRow + 1).ToArray();
        MixClip[] overlappingVideo = targetLanes.Where(lane => lane.IsVideo).SelectMany(lane => lane.Clips)
            .Where(clip => clip.Start < selectionEnd && clip.Start + Arrangement.ClipDuration(clip) > selectionStart).ToArray();
        if (overlappingVideo.Length > 0)
        {
            string before = CaptureVideoUndoState();
            HashSet<Guid> linkedAudioIds = overlappingVideo.Where(clip => clip.LinkedClipId.HasValue)
                .Select(clip => clip.LinkedClipId!.Value).ToHashSet();
            foreach (MixLane lane in Arrangement.Lanes)
            {
                lane.Clips.RemoveAll(clip => linkedAudioIds.Contains(clip.Id));
            }

            foreach (MixClip clip in overlappingVideo)
            {
                _videoLane?.Clips.Remove(clip);
            }

            CommitVideoEdit(before);
        }
        foreach (MixLane lane in targetLanes)
        {
            if (lane.IsVideo || !Arrangement.Lanes.Contains(lane))
            {
                continue;
            }

            foreach (var clip in lane.Clips.ToArray())
            {
                double end = clip.Start + Arrangement.ClipDuration(clip);
                if (clip.Start >= selectionEnd || end <= selectionStart)
                {
                    continue;
                }

                double factor = Arrangement.Rate(clip), originalStart = clip.Start, originalOffset = clip.SourceOffset;
                lane.Clips.Remove(clip);
                if (originalStart < selectionStart)
                {
                    var left = System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(clip))!;
                    left.Id = Guid.NewGuid(); left.SourceDuration = (selectionStart - originalStart) * factor; left.FadeOut = 0;
                    lane.Clips.Add(left);
                }
                if (end > selectionEnd)
                {
                    var right = System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(clip))!;
                    right.Id = Guid.NewGuid(); right.Start = selectionEnd;
                    right.SourceOffset = originalOffset + (selectionEnd - originalStart) * factor;
                    right.SourceDuration = (end - selectionEnd) * factor; right.FadeIn = 0;
                    lane.Clips.Add(right);
                }
            }
        }
        ClearRangeSelection(); selectedClip = null; Changed();
    }
    private Task ExportSelectedRangeAsync() => ExportSelectionAsync();
    private void ShowSourcePicker(MixLane lane, double time, Point location)
    {
        if (lane.IsVideo)
        {
            status.Text = "Audio sources cannot be placed on the video lane.";
            return;
        }
        var menu = new ContextMenuStrip();
        if (Arrangement.Sources.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem("Drop audio from an Audio Collection to add a source") { Enabled = false });
        }

        foreach (var source in Arrangement.Sources.Values)
        {
            var item = new ToolStripMenuItem(source.Name);
            item.Click += (_, _) => { Arrangement.AddClip(lane, source, time); Changed(); };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => { if (!IsDisposed) { BeginInvoke((Action)menu.Dispose); } };
        menu.Show(canvas, location);
    }
    private void CopyClip()
    {
        CopySelection();
    }
    private void PasteClip()
    {
        StartPastePreview();
    }
    private void RemoveLane(Guid id)
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        RemoveTracks(new[] { id }, openTrackView: true);
    }
    private void RemoveTracks(IEnumerable<Guid> ids, bool openTrackView)
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        foreach (var id in ids.ToArray())
        {
        var lane = Arrangement.Lanes.FirstOrDefault(l => l.Id == id);
        if (lane == null)
            {
                continue;
            }

            if (lane.IsVideo)
        {
            string before = CaptureVideoUndoState();
            HashSet<Guid> videoClipIds = lane.Clips.Select(clip => clip.Id).ToHashSet();
            HashSet<Guid> linkedAudioIds = Arrangement.Lanes.Where(value => !value.IsVideo).SelectMany(value => value.Clips)
                .Where(clip => clip.LinkedClipId is Guid linkedId && videoClipIds.Contains(linkedId)).Select(clip => clip.Id).ToHashSet();
            foreach (MixLane value in Arrangement.Lanes)
                {
                    value.Clips.RemoveAll(clip => linkedAudioIds.Contains(clip.Id));
                }

                Arrangement.Lanes.Remove(lane);
            _videoLane = null;
            if (selectedLane == lane.Id)
                {
                    selectedLane = null;
                }

                if (selectedClip is Guid selectedId && videoClipIds.Contains(selectedId))
                {
                    selectedClip = null;
                }

                CommitVideoEdit(before);
            ChangedVideo();
            continue;
        }
        if (openTrackView && !joined.ContainsKey(id) && lane.Clips.FirstOrDefault(clip => !clip.IsVideo) is { } clip && Arrangement.Sources.TryGetValue(clip.SourceId, out var source))
        {
            using var audio = new AudioObj { Name = source.Name, Data = source.Data, SampleRate = source.SampleRate, Channels = source.Channels,
                Bpm = source.Bpm, Length = source.Data.Length, Duration = TimeSpan.FromSeconds(source.Duration) };
            joined[id] = new TrackView(audio);
            joined[id].SetJoinedMix(this);
        }
        MixClip[] linkedClips = lane.Clips.Where(clip => clip.LinkedClipId != null).ToArray();
        string? videoBefore = linkedClips.Length > 0 ? CaptureVideoUndoState() : null;
        if (linkedClips.Length > 0)
        {
            HashSet<Guid> removedIds = linkedClips.Select(clip => clip.Id).ToHashSet();
            foreach (MixClip videoClip in Arrangement.Lanes.Where(value => value.IsVideo).SelectMany(value => value.Clips))
                {
                    if (videoClip.LinkedClipId is Guid linkedId && removedIds.Contains(linkedId))
                    {
                        videoClip.LinkedClipId = null;
                    }
                }
            }
        Arrangement.Lanes.Remove(lane); Changed();
        if (videoBefore != null)
            {
                CommitVideoEdit(videoBefore);
            }
        }
    }
    private void Duplicate()
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        if (Clip is not { } clip || Lane == null)
        {
            return;
        }

        var copy = System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(clip))!;
        copy.Id = Guid.NewGuid(); copy.Start += Arrangement.ClipDuration(clip); Lane.Clips.Add(copy); selectedClip = copy.Id; Changed();
    }
    private void Split()
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        if (Clip is not { } clip || Lane == null)
        {
            return;
        }

        double split = Arrangement.SnapTime(caret, ModifierKeys.HasFlag(Keys.Shift));
        double left = (split - clip.Start) * Arrangement.Rate(clip);
        if (left <= 0.001 || left >= clip.SourceDuration - 0.001)
        {
            return;
        }

        var copy = System.Text.Json.JsonSerializer.Deserialize<MixClip>(System.Text.Json.JsonSerializer.Serialize(clip))!;
        copy.Id = Guid.NewGuid(); copy.Start = split; copy.SourceOffset += left; copy.SourceDuration -= left; copy.FadeIn = 0;
        clip.SourceDuration = left; clip.FadeOut = 0; Lane.Clips.Add(copy); Changed();
    }
    private async Task<bool> EditPropertiesAsync(object value)
    {
        string before = Arrangement.Capture();
        using var form = new Form { Text = "Arrangement properties", Size = new Size(430, 500), StartPosition = FormStartPosition.CenterParent };
        var grid = new PropertyGrid { Dock = DockStyle.Fill, SelectedObject = value, ToolbarVisible = false };
        var ok = new Button { Text = "Apply", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        form.Controls.Add(grid); form.Controls.Add(ok); form.AcceptButton = ok;
        DialogResult answer = await this.ShowMixDialogAsync(form);
        if (closing || released)
        {
            return false;
        }

        if (answer != DialogResult.OK) { Arrangement.Restore(before); canvas.Invalidate(); return false; }
        try { Arrangement.Validate(); Changed(); return true; } catch (Exception ex) { Arrangement.Restore(before); await this.ErrorAsync(ex); return false; }
    }
    private async void EditLoop()
    {
        var range = new LoopRange { Start = Arrangement.LoopStart, End = Arrangement.LoopEnd };
        if (await EditPropertiesAsync(range) && double.IsFinite(range.End) && double.IsFinite(range.Start) && range.End > range.Start && range.Start >= 0)
        { Arrangement.LoopStart = range.Start; Arrangement.LoopEnd = range.End; this.UpdateTransportLoop(); }
    }
    private sealed class LoopRange { public double Start { get; set; } public double End { get; set; } }
    private async void RenameMix()
    {
        if (closing)
        {
            return;
        }
        // Wait for any in-flight operation instead of silently dropping the rename.
        while (busy) { await Task.Delay(50); if (closing)
            {
                return;
            }
        }
        string? text = await PromptAsync("Mix / project name", Arrangement.Name);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Arrangement.Name = text.Trim();
        Changed();
        Text = Arrangement.Name;
        // Force the title bar to reflect the new name immediately.
        try { this.Update(); this.Refresh(); } catch { }
    }
    protected override void WndProc(ref Message message)
    {
        // WM_STYLECHANGING: Windows/WinForms can rewrite styles after CreateParams.
        if (message.Msg == 0x007C && message.WParam.ToInt64() == -16 && message.LParam != IntPtr.Zero)
        {
            int style = System.Runtime.InteropServices.Marshal.ReadInt32(message.LParam, 4);
            System.Runtime.InteropServices.Marshal.WriteInt32(message.LParam, 4, style | 0x00010000 | 0x00040000);
        }
        // WM_NCLBUTTONDBLCLK / HTCAPTION: rename rather than the standard maximize toggle.
        if (message.Msg == 0x00A3 && message.WParam.ToInt64() == 2)
        {
            RenameMix();
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
    }
    protected override CreateParams CreateParams
    {
        get { var parameters = base.CreateParams; parameters.Style |= 0x00010000 | 0x00040000; return parameters; }
    }
    private async Task<string?> PromptAsync(string title, string initial)
    {
        using var form = new Form { Text = title, ClientSize = new Size(350, 80), StartPosition = FormStartPosition.CenterParent };
        var text = new TextBox { Text = initial, Dock = DockStyle.Top }; var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom };
        form.Controls.Add(text); form.Controls.Add(ok); form.AcceptButton = ok; return await this.ShowMixDialogAsync(form) == DialogResult.OK ? text.Text : null;
    }
    private async Task TogglePlayAsync()
    {
        if (busy) { operation?.Cancel(); return; }
        if (playback != null) { StopPlayback(); return; }
        if (dragMode != 0 || pastePreview)
        {
            status.Text = "Finish or cancel the current edit before playback.";
            return;
        }
        await RunAsync(async token =>
        {
            long generation = ++playbackGeneration;
            SchedulePreparation();
            await liveUpdateWork;
            await this.FlushLiveGainMixAsync();
            if (cachedMix == null || cachedMixState != MixPreparationCache.AudioKey(Arrangement))
            {
                throw new InvalidOperationException($"Audio preparation did not produce the current mix. {status.Text}");
            }

            var preparedAudio = new AudioObj { Name = Arrangement.Name, Data = cachedMix.Data, SampleRate = cachedMix.SampleRate,
                Channels = cachedMix.Channels, Length = cachedMix.Length, Duration = cachedMix.Duration, Bpm = cachedMix.Bpm };
            if (token.IsCancellationRequested || closing) { preparedAudio.Dispose(); return; }
            playback = preparedAudio;
            playbackViewStart = scroll.Value / 100.0;
            bpm.Enabled = false;
            ApplyPlaybackLoop(playback);
            double startSeconds = Arrangement.Loop ? Math.Clamp(caret, Arrangement.LoopStart, Math.Max(Arrangement.LoopStart, Arrangement.LoopEnd - 0.0001)) : caret;
            startSeconds = Math.Clamp(startSeconds, 0, Math.Max(0, playback.Duration.TotalSeconds - 1.0 / playback.SampleRate));
            playback.StartingOffset = (long)(startSeconds * playback.SampleRate) * playback.Channels;
            playbackWork = playback.PlayAsync(CancellationToken.None, initialVolume: 1);
            await playbackWork;
            if (generation != playbackGeneration || !ReferenceEquals(playback, preparedAudio) || closing)
            {
                return;
            }

            clock.Start(); play.Text = "Pause / stop"; status.Text = "Playing — single shared sample clock; clips locked.";
        });
    }
    private void StopPlayback()
    {
        playbackGeneration++;
        liveUpdateTimer.Stop();
        clock.Stop(); var audio = playback;
        if (audio != null && Arrangement.Visual.ScrollMode == MixScrollMode.Follow)
        {
            int value = (int)Math.Min(int.MaxValue - 100, Math.Round(playbackViewStart * 100));
            scroll.Maximum = Math.Max(scroll.Maximum, value + scroll.LargeChange);
            value = Math.Clamp(value, scroll.Minimum, scroll.Maximum - scroll.LargeChange + 1);
            if (scroll.Value != value)
            {
                updatingPlaybackScroll = true;
                try { scroll.Value = value; }
                finally { updatingPlaybackScroll = false; }
            }
        }
        playback = null;
        bpm.Enabled = true;
        if (audio != null) { caret = audio.CurrentTime.TotalSeconds; this.playbackStopWork = FinishPlaybackAsync(audio, playbackWork); }
        play.Text = "Play";
        canvas.Invalidate();
    }
    private void ApplyPlaybackLoop(AudioObj audio)
    {
        if (!Arrangement.Loop || Arrangement.LoopEnd <= Arrangement.LoopStart)
        {
            return;
        }

        long begin = (long)(Arrangement.LoopStart * audio.SampleRate) * audio.Channels;
        long end = Math.Min(audio.Data.LongLength, (long)(Arrangement.LoopEnd * audio.SampleRate) * audio.Channels);
        if (end > begin)
        {
            audio.UpdateLoopFraction(begin, end, end - begin, true, false);
        }
    }
    private static async Task FinishPlaybackAsync(AudioObj audio, Task work)
    {
        try { await audio.StopAsync(); await work; }
        catch (OperationCanceledException) { }
        catch (Exception error) { LogManager.Log(error); }
        finally { audio.Dispose(); }
    }
    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (busy || closing || released)
        {
            return;
        }

        busy = true; operation = new();
        var source = operation;
        try { renderWork = action(source.Token); await renderWork; }
        catch (OperationCanceledException) { if (!IsDisposed)
            {
                status.Text = "Cancelled.";
            }
        }
        catch (Exception ex) { if (!IsDisposed && !closing)
            {
                await this.ErrorAsync(ex);
            }
            else
            {
                LogManager.Log(ex);
            }
        }
        finally { busy = false; source.Dispose(); if (ReferenceEquals(operation, source))
            {
                operation = null;
            }
        }
    }
    private async Task ExportAsync() => await RunAsync(async token =>
    {
        var audio = await MixRenderer.RenderAsync(Arrangement, token);
        if (token.IsCancellationRequested || released) { audio.Dispose(); return; }
        var collection = new AudioCollectionView([audio], Arrangement.Name + " - Mix"); collection.Show();
        status.Text = "Rendered mix added to an Audio Collection.";
    });
    private async Task SaveProjectAsync()
    {
        if (busy)
        {
            return;
        }

        try
        {
            string directory = DefaultProjectsDirectory;
            Directory.CreateDirectory(directory);
            string filename = string.Concat(Arrangement.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            using var dialog = new SaveFileDialog { Filter = "ModularAudience mix (*.mamix)|*.mamix", FileName = filename + ".mamix",
                InitialDirectory = directory, DefaultExt = "mamix", AddExtension = true };
            if (await this.ShowMixFileDialogAsync(dialog, "Save mix project") != DialogResult.OK)
            {
                return;
            }

            await RunAsync(async token => await SaveToPathAsync(dialog.FileName, token));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { await this.ErrorAsync(error); }
    }
    internal async Task OpenProjectAsync()
    {
        if (busy || PlaybackLocksEdits)
        {
            return;
        }

        try
        {
            string directory = DefaultProjectsDirectory;
            Directory.CreateDirectory(directory);
            using var dialog = MixProjectMenu.CreateOpenDialog();
            if (await this.ShowMixFileDialogAsync(dialog, "Open mix project") != DialogResult.OK)
            {
                // Cancelling the open dialog must not discard the (possibly empty) mix view.
                // Provide a fresh empty mix view so the user can keep working.
                try { var fresh = new MixTrackView(); fresh.Show(); } catch { }
                return;
            }
            await RunAsync(async token =>
            {
                await LoadFromPathAsync(dialog.FileName, token);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { await this.ErrorAsync(error); }
    }
    public static string DefaultProjectsDirectory => Path.Combine(AudioStoragePaths.WorkingDirectory, "_Projects");
    private async void CloseMix(object? sender, FormClosingEventArgs e)
    {
        if (allowClose)
        {
            return;
        }

        e.Cancel = true; if (closing)
        {
            return;
        }

        projectSaveTimer.Stop();
        await FlushProjectSaveAsync();
        if (dirty && projectPath != null)
        {
            DialogResult answer = await this.windowGroup.AskAsync("Save changes to the project before closing?", "Close mix", MessageBoxButtons.YesNoCancel);
            if (answer == DialogResult.Cancel)
            {
                return;
            }

            if (answer == DialogResult.Yes)
            {
                await RunAsync(async token => await SaveToPathAsync(projectPath, token));
            }
        }
        else if (dirty)
        {
            if (await this.windowGroup.AskAsync("Close this mix without saving? Unsaved changes will be lost.", "Close mix", MessageBoxButtons.YesNo) != DialogResult.Yes)
            {
                return;
            }
        }
        closing = true; operation?.Cancel();
        this.CloseMixEffectWindows();
        this.windowGroup.Dispose();
        tempoDebounce.Stop();
        liveUpdateTimer.Stop(); liveUpdateCancellation?.Cancel();
        try { await renderWork; await liveUpdateWork; } catch { }
        StopPlayback();
        this.RestoreJoinedWindowsOnClose();
        allowClose = true; Close();
    }
    private async Task ErrorAsync(Exception error)
    {
        LogManager.Log("Mix editor failed.", error);
        if (released || closing || IsDisposed)
        {
            return;
        }

        status.Text = error.Message;
        if (!this.windowGroup.IsBlocked)
        {
            await this.windowGroup.AskAsync(error.Message, "Mix editor", MessageBoxButtons.OK);
        }
    }
    private void ReleaseResources()
    {
        if (released)
        {
            return;
        }

        released = true; this.CloseMixEffectWindows(); this.windowGroup.Dispose(); this.CancelLiveGainMix(); this.timelineContextMenu?.Dispose(); open.Remove(this); operation?.Cancel(); StopPlayback(); clock.Dispose(); liveUpdateTimer.Dispose();
        DisposeVideoResources();
        this.interactionHints.Dispose();
        liveUpdateCancellation?.Cancel();
        hueTimer.Dispose(); hueClock.Stop();
        tempoDebounce.Dispose();
        projectSaveTimer.Dispose(); pasteHoldTimer.Dispose();
        this.RestoreJoinedWindowsOnClose();
        preparationCache.Dispose(); cachedMix?.Dispose(); cachedMix = null;
        wavePeakCancellation.Cancel(); wavePeakCancellation.Dispose(); wavePeakGeneration++; wavePeakBuilds.Clear(); wavePeaks.Clear();
        Arrangement.Dispose();
    }
    protected override void Dispose(bool disposing) { if (disposing) { ReleaseResources(); } base.Dispose(disposing); }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (this.windowGroup.IsBlocked)
        {
            return true;
        }

        if (busy && keyData != Keys.Space && keyData != Keys.Escape)
        {
            return base.ProcessCmdKey(ref msg, keyData);
        }

        if (laneNameEditor.Focused && keyData == (Keys.Control | Keys.Z)) { laneNameEditor.UndoText(); return true; }
        if (laneNameEditor.Focused && keyData == (Keys.Control | Keys.Y)) { laneNameEditor.RedoText(); return true; }
        if (ModularAudience.Forms.TextInputFocus.IsActive())
        {
            return base.ProcessCmdKey(ref msg, keyData);
        }

        if (PlaybackLocksEdits &&
            (keyData == (Keys.Control | Keys.Z) || keyData == (Keys.Control | Keys.Y) ||
             keyData == (Keys.Control | Keys.D) || keyData == (Keys.Control | Keys.X) ||
             keyData == (Keys.Control | Keys.V) || keyData == (Keys.Control | Keys.O) ||
             keyData == Keys.S || keyData == Keys.Delete))
        {
            return true;
        }

        if (keyData == (Keys.Control | Keys.A)) { SelectAllClips(); return true; }
        if (keyData == (Keys.Control | Keys.Z)) { Undo(); return true; }
        if (keyData == (Keys.Control | Keys.Y)) { Redo(); return true; }
        if (keyData == (Keys.Control | Keys.D)) { Duplicate(); return true; }
        // Video clipboard takes precedence when a video clip is selected.
        if (Clip is { } vc && vc.IsVideo)
        {
            if (keyData == (Keys.Control | Keys.C)) { CopyVideoClip(); return true; }
            if (keyData == (Keys.Control | Keys.X)) { CutSelection(); return true; }
            if (keyData == (Keys.Control | Keys.V)) { PasteVideoClip(); return true; }
        }
        if (keyData == (Keys.Control | Keys.C)) { CopySelection(); return true; }
        if (keyData == (Keys.Control | Keys.X)) { CutSelection(); return true; }
        if (keyData == (Keys.Control | Keys.V)) { BeginPasteHold(); return true; }
        if (keyData == (Keys.Control | Keys.S)) { _ = SaveProjectAsync(); return true; }
        if (keyData == (Keys.Control | Keys.O)) { _ = OpenProjectAsync(); return true; }
        if (keyData == Keys.S) { Split(); return true; }
        if (keyData == Keys.Delete && pastePreview) { CancelPastePreview(); return true; }
        if (keyData == Keys.Delete && (selectedClips.Count > 0 || Clip != null)) { DeleteSelection(); return true; }
        if (keyData is Keys.Back or (Keys.Control | Keys.Back)) { JumpToManualCaret(keyData.HasFlag(Keys.Control)); return true; }
        if (keyData == Keys.Space) { _ = TogglePlayAsync(); return true; }
        if (keyData == Keys.Escape && pastePreview) { CancelPastePreview(); return true; }
        if (keyData == Keys.Escape && dragBefore != null)
        {
            Arrangement.Restore(dragBefore); _videoLane = Arrangement.Lanes.FirstOrDefault(lane => lane.IsVideo);
            dragBefore = null; videoDragBefore = null; dragMode = 0; draggedLane = null; reorderTarget = -1;
            ClearRangeSelection(); selectedClip = null;
            canvas.Capture = false; RefreshPreparedMixer(); canvas.Invalidate(); return true;
        }
        if (keyData == Keys.Escape && this.HasAudioEffectSelection) { this.ClearAudioEffectSelection(); return true; }
        if (keyData == Keys.Escape && (selectedClips.Count > 0 || selectionFirstRow >= 0 || selectedClip != null))
        { ClearRangeSelection(); selectedClip = null; canvas.Invalidate(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    private sealed class Canvas : Control
    {
        public Canvas() { DoubleBuffered = true; SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable, true); }
    }
}
