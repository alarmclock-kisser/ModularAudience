using ModularAudience.Audio;
using ModularAudience.Audio.Processors_V1;
using ModularAudience.Audio.Processors_V4;
using ModularAudience.Generators;
using ModularAudience.Forms.Modules;
using ModularAudience.Forms.Modules.Dialogs;
using ModularAudience.Forms.Helpers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using NAudio.Midi;
using ModularAudience.Audio.Midi;
using ModularAudience.Forms.Modules.BeatclickerGame;

namespace ModularAudience.Forms
{
    public partial class AudioCollectionView : Form
    {
        private static bool? sharedAutoPlayState;
        private static bool? sharedPreviewState;
        private static bool synchronizingSharedCheckboxes;
        private bool synchronizingAddIndexToNamesCheck;

        internal readonly AudioCollection AudioC;
        private readonly bool ownsAudioCollection;

        // Identity is the full source directory, never the editable caption or a track's
        // (potentially changed) FilePath. Remote/mirrored collections are not import targets.
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal string? ImportDirectoryPath { get; private set; }

        internal bool CanAppendImportedAudio => this.ownsAudioCollection && !this.closeCleanupStarted &&
            !this.IsDisposed && !this.Disposing;

        internal void RememberImportDirectory(string directory) => this.ImportDirectoryPath =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

        private partial void InitializeCoOpMenu();
        private partial void UpdateCoOpMenuState();
        private partial void AdjustCoOpDrawItem(AudioObj audio, DrawItemEventArgs e, ref string nameText, ref Color textColor, ref int nameLeft);
        private partial void NotifyCoOpClosing();
        private partial bool CanShowCoOpMenu();

        internal IEnumerable<AudioObj> SelectedAudios => this.listBox_audios.SelectedItems.Cast<AudioObj>().OfType<AudioObj>();

        private const double AutoPlayMaxSeconds = 10.0;
        private readonly Lock autoPlayGate = new();
        private CancellationTokenSource? autoPlayCts;
        private AudioObj? autoPlayCurrent;
        private readonly SemaphoreSlim autoPlayLock = new(1, 1);
        private volatile bool closeCleanupStarted;
        private string? lastAppliedOrderBy;
        private bool orderByDescending;
        private bool suppressOrderBySelectionChanged;
        private static readonly HashSet<char> InvalidFileNameChars = [.. Path.GetInvalidFileNameChars()];

        public int AudioCount => this.AudioC.Audios.Count;

        private System.Windows.Forms.Timer waveformPreviewTimer;
        private int waveformPreviewIndex = -1;
        private Point lastMousePos;
        private Point contextMenuShowLocation;
        private WaveformPreview? waveformPreviewForm;
        private bool ShowPreview => this.checkBox_preview.Checked;

        private int FormListBoxClearance { get; set; } = 5;
        private int _resizeStartHeight;
        private bool _isUserResizing;
        private int _resizeStartWidth;
        private bool _lastUserResizeWasHorizontal;

        private Point _dragStartPoint;
        private bool _dragPending;
        private List<AudioObj> _stableSelection = [];
        private List<AudioObj>? _dragSelection;
        private AudioObj? _clickedAudio;
        private bool _dragStarted;
        private bool _collapseSelectionOnClick;
        // Drag-drop visual insert indicator index (0..Count), -1 when not active
        private int _dragInsertIndex = -1;
        private AtomizeSensitivity atomizeSensitivity = AtomizeSensitivity.Balanced;
        private int atomizeMinSliceMs = 80;
        private int atomizeTailPaddingMs = 30;
        private float breakbeatBpm = 100f;
        private bool breakbeatBpmCustomized;
        private int breakbeatBars = 4;
        private int breakbeatHitsPerBar = 12;
        private float breakbeatDensity = 0.45f;
        private float breakbeatComplexity = 1.15f;
        private int breakbeatResolution = 16;
        private float breakbeatSwing = 0.06f;
        private bool isPinned;

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr processHandle);

        public AudioCollectionView(IEnumerable<AudioObj> audios, string? title = null)
            : this(new AudioCollection(), audios, title, ownsAudioCollection: true)
        {
        }

        internal AudioCollectionView(AudioCollection collection, string? title = null)
            : this(collection, null, title, ownsAudioCollection: false)
        {
        }

        private AudioCollectionView(
            AudioCollection collection,
            IEnumerable<AudioObj>? initialAudios,
            string? title,
            bool ownsAudioCollection)
        {
            this.AudioC = collection;
            this.ownsAudioCollection = ownsAudioCollection;
            this.InitializeComponent();
            Hints.HintContent.Apply(this.toolTip_audios, this, Hints.HintContent.Collection);
            this.InitializeHotkeyFocusTracking();
            this.InitializeSampleModeller();
            this.checkBox_autoPlay.Checked = sharedAutoPlayState ?? this.checkBox_autoPlay.Checked;
            this.checkBox_preview.Checked = sharedPreviewState ?? this.checkBox_preview.Checked;
            this.StartPosition = FormStartPosition.Manual;

            // Ensure arrow keys reach the ListBox even when form has focus
            this.KeyPreview = true;
            this.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)
                {
                    this.listBox_audios.Focus();
                }
            };

            this.SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            this.UpdateStyles();

            WindowMain.CollectionViews.Add(this);

            this.Text = title ?? ("Audio Collection #" + (WindowMain.CollectionViews.Where(cv => !cv.IsDisposed).Count()).ToString("D2"));

            if (initialAudios != null)
            {
                this.AudioC.Audios.RaiseListChangedEvents = false;
                try
                {
                    foreach (AudioObj audio in initialAudios)
                    {
                        this.AudioC.Audios.Add(audio);
                    }
                }
                finally
                {
                    this.AudioC.Audios.RaiseListChangedEvents = true;
                }
                this.AudioC.Audios.ResetBindings();
            }

            this.listBox_audios.Items.Clear();
            this.listBox_audios.DataSource = this.AudioC.Audios;
            this.listBox_audios.DisplayMember = "Name";

            this.listBox_audios.IntegralHeight = false;
            this.listBox_audios.HorizontalScrollbar = false;

            this.AudioC.Audios.ListChanged += this.Resize_Form_CollectionChanged;
            this.Resize += this.AudioCollectionView_Resize;
            this.Move += this.AudioCollectionView_Move;
            this.ResizeBegin += this.AudioCollectionView_ResizeBegin;
            this.ResizeEnd += this.AudioCollectionView_ResizeEnd;

            this.listBox_audios.SelectedIndex = -1;
            this.listBox_audios.AllowDrop = true;
            this.AllowDrop = true;
            this.listBox_audios.DrawMode = DrawMode.OwnerDrawFixed;

            // Register the external multi-select/drag helper FIRST so its MouseDown handler
            // snapshots the selection before our own handler mutates it. The helper's
            // snapshot enumeration can throw IndexOutOfRangeException on a transiently
            // inconsistent SelectedIndices collection (notably with Auto-Hear / rapid
            // selection changes), so wrap that single handler in a try/catch instead of
            // letting the exception tear down the message loop.
            alarmclockkisser.DragNDrop.Forms.ListBoxExtensions.Register_ListBox_DragNDrop(this.listBox_audios, true);
            try
            {
                var extAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "alarmclockkisser.DragNDrop.Forms");
                var extType = extAsm?.GetType("alarmclockkisser.DragNDrop.Forms.ListBoxExtensions");
                if (extType != null)
                {
                    // Wrap MouseDown (contains SelectedIndices snapshot enumeration).
                    var mdMethod = extType.GetMethod("ListBox_MouseDown", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                    if (mdMethod != null)
                    {
                        var externalMouseDown = (MouseEventHandler)Delegate.CreateDelegate(typeof(MouseEventHandler), mdMethod);
                        this.listBox_audios.MouseDown -= externalMouseDown;
                        this.listBox_audios.MouseDown += (s, e) =>
                        {
                            try { externalMouseDown(s, e); }
                            catch (Exception ex) { try { LogManager.Log($"ListBoxExtensions.MouseDown (external) suppressed: {ex}"); } catch { } }
                        };
                    }

                    // Wrap MouseMove (also enumerates SelectedIndices when multi-select dragging).
                    var mmMethod = extType.GetMethod("ListBox_MouseMove", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                    if (mmMethod != null)
                    {
                        var externalMouseMove = (MouseEventHandler)Delegate.CreateDelegate(typeof(MouseEventHandler), mmMethod);
                        this.listBox_audios.MouseMove -= externalMouseMove;
                        this.listBox_audios.MouseMove += (s, e) =>
                        {
                            try { externalMouseMove(s, e); }
                            catch (Exception ex) { try { LogManager.Log($"ListBoxExtensions.MouseMove (external) suppressed: {ex}"); } catch { } }
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                try { LogManager.Log($"Wrapping external ListBox handlers failed: {ex}"); } catch { }
            }

            this.listBox_audios.MouseDown += this.listBox_audios_MouseDown;
            this.listBox_audios.MouseUp += this.listBox_audios_MouseUp;
            this.listBox_audios.MouseMove += this.listBox_audios_MouseMove_DragStart;
            this.listBox_audios.MouseClick += this.listBox_audios_MouseClick;
            this.listBox_audios.DoubleClick += this.listBox_audios_DoubleClick;
            this.listBox_audios.SelectedIndexChanged += this.listBox_audios_SelectedIndexChanged;
            this.listBox_audios.KeyDown += this.listBox_audios_KeyDown;
            this.checkBox_autoPlay.CheckedChanged += this.checkBox_autoPlay_CheckedChanged;
            this.checkBox_preview.CheckedChanged += this.checkBox_preview_CheckedChanged;
            this.DoubleClick += this.Form_DoubleClick;
            this.listBox_audios.DrawItem += this.listBox_audios_DrawItem;
            this.InitializeCoOpMenu();


            // Explicit DnD handlers to support inter-collection drag/drop
            this.listBox_audios.DragEnter += this.listBox_audios_DragEnter;
            this.listBox_audios.DragOver += this.listBox_audios_DragOver;
            this.listBox_audios.DragDrop += this.listBox_audios_DragDrop;
            this.listBox_audios.DragLeave += this.listBox_audios_DragLeave;
            this.DragEnter += this.listBox_audios_DragEnter;
            this.DragOver += this.listBox_audios_DragOver;
            this.DragDrop += this.listBox_audios_DragDrop;
            this.DragLeave += this.listBox_audios_DragLeave;

            this.FormClosing += this.AudioCollectionView_FormClosing;

            this.waveformPreviewTimer = new System.Windows.Forms.Timer { Interval = 333 };
            this.waveformPreviewTimer.Tick += this.WaveformPreviewTimer_Tick;
            this.listBox_audios.MouseMove += this.ListBox_audios_MouseMove_WaveformPreview;
            this.listBox_audios.MouseHover += this.ListBox_audios_MouseHover_WaveformPreview;
            this.listBox_audios.MouseLeave += this.ListBox_audios_MouseLeave_WaveformPreview;

            // Set minimum and maximum sizes
            this.MinimumSize = new Size(200, 100);
            this.MaximumSize = new Size(480, 8192);

            // Add resize event handler
            this.Resize += this.AudioCollectionView_Resize;

            // Initial layout
            this.AdjustLayout();
            this.Resize_Form_CollectionChanged(this, EventArgs.Empty);
            // this.UpdateWidthToFitContent();

            this.Show();
        }

        private void AudioCollectionView_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (this.closeCleanupStarted)
            {
                return;
            }

            this.closeCleanupStarted = true;
            this.NotifyCoOpClosing();
            this.FormClosing -= this.AudioCollectionView_FormClosing;
            this.waveformPreviewTimer.Stop();
            this.waveformPreviewTimer.Dispose();
            this.waveformPreviewForm?.ClearImage();
            this.waveformPreviewForm?.Dispose();
            this.waveformPreviewForm = null;
            this.listBox_audios.DataSource = null;
            this.AudioC.Audios.ListChanged -= this.Resize_Form_CollectionChanged;

            WindowMain.CollectionViews.Remove(this);
            WindowMain.Instance?.RefreshPlaylistAudioReferences();
            if (ReferenceEquals(WindowMain.LastSelectedCollectionView, this))
            {
                WindowMain.LastSelectedCollectionView = null;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await this.CancelAutoPlayAsync(stopCollection: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogManager.Log(ex);
                }

                if (this.ownsAudioCollection)
                {
                    try
                    {
                        this.AudioC.Dispose();
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log(ex);
                    }
                }
            });
        }

        public void listBox_audios_DrawItem(object? sender, DrawItemEventArgs e)
        {
            Theming.ThemeManager.DrawItemBackground(this.listBox_audios, e);
            if (e.Index >= 0 && e.Index < this.listBox_audios.Items.Count)
            {
                AudioObj? audio = this.listBox_audios.Items[e.Index] as AudioObj;
                if (audio != null)
                {
                    string nameText = audio.Name ?? string.Empty;
                    string durationText = AudioCollectionViewHelpers.FormatDurationText(audio);
                    string bpmText = audio.Bpm > 0 ? $"[{audio.Bpm:F1}]" : audio.ScannedBpm > 0 ? $"[{audio.ScannedBpm:F1}]" : "[ ? ]";
                    // Textfarben basierend auf Auswahlstatus
                    Color textColor = (e.State & DrawItemState.Selected) == DrawItemState.Selected
                        ? Theming.ThemeManager.GetColor(this.listBox_audios, "SelectionForeColor", SystemColors.HighlightText)
                        : this.listBox_audios.ForeColor;
                    int nameLeft = e.Bounds.Left + 2;
                    this.AdjustCoOpDrawItem(audio, e, ref nameText, ref textColor, ref nameLeft);
                    // Zeichne Namen
                    Rectangle nameRect = new(nameLeft, e.Bounds.Top, Math.Max(0, e.Bounds.Right - 98 - nameLeft), e.Bounds.Height);
                    TextRenderer.DrawText(e.Graphics, nameText, e.Font, nameRect, textColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                    // Zeichne Dauer rechtsbündig
                    Rectangle durationRect = new(e.Bounds.Right - 98, e.Bounds.Top, 96, e.Bounds.Height);
                    TextRenderer.DrawText(e.Graphics, durationText, e.Font, durationRect, textColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                }
            }

            // Draw insertion indicator line if dragging over and this item borders the insertion point
            if (this._dragInsertIndex >= 0)
            {
                try
                {
                    using var pen = new Pen(Theming.ThemeManager.GetColor(this.listBox_audios, "AccentColor", SystemColors.HotTrack), 2);
                    // Draw line above this item
                    if (this._dragInsertIndex == e.Index)
                    {
                        int y = e.Bounds.Top;
                        e.Graphics.DrawLine(pen, e.Bounds.Left + 2, y, e.Bounds.Right - 2, y);
                    }
                    // Draw line below last item (append case) or between this and next item
                    if ((e.Index == this.listBox_audios.Items.Count - 1 && this._dragInsertIndex == this.listBox_audios.Items.Count)
                        || this._dragInsertIndex == e.Index + 1)
                    {
                        int y = e.Bounds.Bottom - 1;
                        e.Graphics.DrawLine(pen, e.Bounds.Left + 2, y, e.Bounds.Right - 2, y);
                    }
                }
                catch { }
            }

            e.DrawFocusRectangle();
        }

        private void listBox_audios_MouseDown(object? sender, MouseEventArgs e)
        {
            this._dragPending = false;
            this._dragSelection = null;
            this._clickedAudio = null;
            this._dragStarted = false;
            this._collapseSelectionOnClick = false;

            if (e.Button == MouseButtons.Right)
            {
                int index = this.listBox_audios.IndexFromPoint(e.Location);
                if (index != ListBox.NoMatches)
                {
                    if (!this.listBox_audios.GetSelected(index))
                    {
                        this.listBox_audios.SelectedIndex = index;
                    }
                }

                if (index != ListBox.NoMatches || this.CanShowCoOpMenu())
                {
                    this.listBox_audios.Focus();
                    this.UpdateContextMenuState();
                    this.contextMenuShowLocation = e.Location;
                    this.contextMenuStrip_audios.Show(this.listBox_audios, e.Location);
                }
            }
            else if (e.Button == MouseButtons.Left)
            {
                // Prepare possible drag, but do not start yet (allows double-click to work)
                int index = this.listBox_audios.IndexFromPoint(e.Location);
                if (index != ListBox.NoMatches)
                {
                    this._clickedAudio = (AudioObj)this.listBox_audios.Items[index];
                    this._collapseSelectionOnClick = (ModifierKeys & (Keys.Control | Keys.Shift)) == Keys.None;
                    if (this._collapseSelectionOnClick && this._stableSelection.Contains(this._clickedAudio))
                    {
                        this._dragSelection = [.. this._stableSelection];
                        if (this._dragSelection.Count > 1)
                        {
                            this.RestoreListBoxSelection(this._dragSelection);
                        }
                    }

                    if ((ModifierKeys & (Keys.Control | Keys.Shift)) == Keys.None
                        && !this.listBox_audios.GetSelected(index))
                    {
                        this.listBox_audios.SelectedIndex = index;
                    }
                    this.listBox_audios.Focus();
                    // mark drag as pending and store start point
                    this._dragPending = true;
                    this._dragStartPoint = e.Location;
                }
            }
        }

        private void listBox_audios_MouseUp(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left
                && this._collapseSelectionOnClick
                && !this._dragStarted
                && this._clickedAudio != null)
            {
                this.RestoreListBoxSelection([this._clickedAudio]);
                this.listBox_audios.Focus();
            }

            this._dragPending = false;
            this._dragSelection = null;
            this._clickedAudio = null;
            this._collapseSelectionOnClick = false;
            this._dragStarted = false;
        }

        private void RestoreListBoxSelection(IEnumerable<AudioObj> audios)
        {
            try
            {
                for (int index = this.listBox_audios.SelectedIndices.Count - 1; index >= 0; index--)
                {
                    int selectedIndex = this.listBox_audios.SelectedIndices[index];
                    this.listBox_audios.SetSelected(selectedIndex, false);
                }
            }
            catch (Exception ex)
            {
                try { LogManager.Log($"RestoreListBoxSelection (clear) suppressed: {ex}"); } catch { }
                try { this.listBox_audios.ClearSelected(); } catch { }
            }

            foreach (AudioObj audio in audios)
            {
                try
                {
                    int index = this.listBox_audios.Items.IndexOf(audio);
                    if (index >= 0)
                    {
                        this.listBox_audios.SetSelected(index, true);
                    }
                }
                catch (Exception ex)
                {
                    try { LogManager.Log($"RestoreListBoxSelection (select) suppressed: {ex}"); } catch { }
                }
            }
        }

        private void listBox_audios_MouseMove_DragStart(object? sender, MouseEventArgs e)
        {
            if (!this._dragPending || e.Button != MouseButtons.Left)
            {
                return;
            }

            // Only start drag when movement exceeds system drag threshold
            int dx = Math.Abs(e.X - this._dragStartPoint.X);
            int dy = Math.Abs(e.Y - this._dragStartPoint.Y);
            int thresh = SystemInformation.DragSize.Width / 2; // conservative threshold
            if (dx < thresh && dy < thresh)
            {
                return;
            }

            this._dragPending = false; // avoid re-entry

            if (this._dragSelection is { Count: > 1 } dragSelection)
            {
                this.RestoreListBoxSelection(dragSelection);
            }

            if (this.listBox_audios.SelectedItems.Count > 0)
            {
                try
                {
                    var selected = this.listBox_audios.SelectedItems;
                    var list = selected.Cast<AudioObj>().OfType<AudioObj>().ToList();

                    var dataObj = new DataObject();
                    dataObj.SetData(typeof(ListBox.SelectedObjectCollection), selected);
                    dataObj.SetData(typeof(List<AudioObj>), list);
                    dataObj.SetData(typeof(IEnumerable<AudioObj>), list);
                    dataObj.SetData(typeof(AudioObj[]), list.ToArray());
                    // include source for move semantics
                    dataObj.SetData(typeof(ListBox), this.listBox_audios);
                    var srcForm = this.FindForm() as AudioCollectionView;
                    if (srcForm != null)
                    {
                        dataObj.SetData(typeof(AudioCollection), srcForm.AudioC);
                    }

                    // Allow both internal move and external copy targets
                    this._dragStarted = true;
                    this.listBox_audios.DoDragDrop(dataObj, DragDropEffects.Move | DragDropEffects.Copy);
                }
                catch { }
            }
        }

        private void listBox_audios_DragEnter(object? sender, DragEventArgs e)
        {
            if (e.Data == null)
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var items = e.Data.GetData(DataFormats.FileDrop) as string[] ?? [];
                if (items.Any(p => !string.IsNullOrWhiteSpace(p) &&
                    (Directory.Exists(p) || WindowMain.AllowedImportExtensions.Contains(Path.GetExtension(p)))))
                {
                    e.Effect = DragDropEffects.Copy;
                    return;
                }

                e.Effect = DragDropEffects.None;
                return;
            }

            bool hasAudio = e.Data.GetDataPresent(typeof(AudioObj[])) || e.Data.GetDataPresent(typeof(IEnumerable<AudioObj>));
            if (!hasAudio)
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            // Default: Move within collections unless Ctrl is held -> Copy
            bool ctrl = (ModifierKeys & Keys.Control) != 0;
            if (e.AllowedEffect.HasFlag(DragDropEffects.Move) && !ctrl)
            {
                e.Effect = DragDropEffects.Move;
            }
            else if (e.AllowedEffect.HasFlag(DragDropEffects.Copy))
            {
                e.Effect = DragDropEffects.Copy;
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        private void listBox_audios_DragOver(object? sender, DragEventArgs e)
        {
            // Keep effect updated while hovering
            this.listBox_audios_DragEnter(sender, e);

            if (e.Effect == DragDropEffects.None)
            {
                if (this._dragInsertIndex != -1)
                {
                    this._dragInsertIndex = -1;
                    this.listBox_audios.Invalidate();
                }
                return;
            }

            try
            {
                // Compute insertion index (between items) based on cursor position
                Point client = this.listBox_audios.PointToClient(new Point(e.X, e.Y));
                int index = this.listBox_audios.IndexFromPoint(client);
                int newInsertIndex;
                if (index == ListBox.NoMatches)
                {
                    newInsertIndex = this.listBox_audios.Items.Count; // append
                }
                else
                {
                    Rectangle itemRect = this.listBox_audios.GetItemRectangle(index);
                    bool before = client.Y < itemRect.Top + itemRect.Height / 2;
                    newInsertIndex = before ? index : index + 1;
                    newInsertIndex = Math.Clamp(newInsertIndex, 0, this.listBox_audios.Items.Count);
                }

                if (newInsertIndex != this._dragInsertIndex)
                {
                    this._dragInsertIndex = newInsertIndex;
                    this.listBox_audios.Invalidate();
                }
            }
            catch { }
        }

        private void listBox_audios_DragLeave(object? sender, EventArgs e)
        {
            // Clear insertion indicator
            if (this._dragInsertIndex != -1)
            {
                this._dragInsertIndex = -1;
                this.listBox_audios.Invalidate();
            }
        }

        private void listBox_audios_DragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data == null)
            {
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                this.HandleFileDrop(e);
                this._dragInsertIndex = -1;
                this.listBox_audios.Invalidate();
                return;
            }

            List<AudioObj> dragged = [];
            if (e.Data.GetDataPresent(typeof(AudioObj[])))
            {
                if (e.Data.GetData(typeof(AudioObj[])) is AudioObj[] arr && arr.Length > 0)
                {
                    dragged.AddRange(arr);
                }
            }
            else if (e.Data.GetDataPresent(typeof(IEnumerable<AudioObj>)))
            {
                if (e.Data.GetData(typeof(IEnumerable<AudioObj>)) is IEnumerable<AudioObj> en)
                {
                    dragged.AddRange(en);
                }
            }

            if (dragged.Count == 0)
            {
                this._dragInsertIndex = -1;
                this.listBox_audios.Invalidate();
                return;
            }

            // Determine drop index (prefer live indicator if available)
            int dropIndex = this._dragInsertIndex;
            if (dropIndex < 0)
            {
                Point clientPoint = this.listBox_audios.PointToClient(new Point(e.X, e.Y));
                int idx = this.listBox_audios.IndexFromPoint(clientPoint);
                dropIndex = (idx == ListBox.NoMatches) ? this.AudioC.Audios.Count : idx;
            }
            dropIndex = Math.Clamp(dropIndex, 0, this.AudioC.Audios.Count);

            // Source info (if available)
            AudioCollection? srcCollection = null;
            ListBox? srcListBox = null;
            if (e.Data.GetDataPresent(typeof(AudioCollection)))
            {
                srcCollection = e.Data.GetData(typeof(AudioCollection)) as AudioCollection;
            }
            if (e.Data.GetDataPresent(typeof(ListBox)))
            {
                srcListBox = e.Data.GetData(typeof(ListBox)) as ListBox;
            }

            bool sameList = srcListBox != null && ReferenceEquals(srcListBox, this.listBox_audios);
            bool move = e.Effect == DragDropEffects.Move;

            if (sameList)
            {
                // Reorder within same list
                foreach (var audio in dragged)
                {
                    int currentIndex = this.AudioC.Audios.IndexOf(audio);
                    if (currentIndex < 0)
                    {
                        continue;
                    }
                    if (dropIndex > currentIndex)
                    {
                        dropIndex--;
                    }
                    this.AudioC.Audios.RemoveAt(currentIndex);
                    dropIndex = Math.Clamp(dropIndex, 0, this.AudioC.Audios.Count);
                    this.AudioC.Audios.Insert(dropIndex, audio);
                    dropIndex++;
                }
            }
            else
            {
                foreach (var audio in dragged)
                {
                    if (move && srcCollection != null)
                    {
                        try
                        {
                            srcCollection.Audios.Remove(audio);
                        }
                        catch { }
                    }

                    dropIndex = Math.Clamp(dropIndex, 0, this.AudioC.Audios.Count);
                    this.AudioC.Audios.Insert(dropIndex, audio);
                    dropIndex++;
                }
            }

            try
            {
                this.listBox_audios.DataSource = null;
                this.listBox_audios.DataSource = this.AudioC.Audios;
                this.listBox_audios.DisplayMember = "Name";
            }
            catch { }
            finally
            {
                this._dragInsertIndex = -1;
                this.listBox_audios.Invalidate();
            }
        }

        private async void HandleFileDrop(DragEventArgs e)
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] dropped)
            {
                return;
            }

            var collectedPaths = new List<string>();
            foreach (var path in dropped.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        var found = Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories)
                            .Where(f => WindowMain.AllowedImportExtensions.Contains(Path.GetExtension(f)));
                        collectedPaths.AddRange(found);
                    }
                    else if (File.Exists(path) && WindowMain.AllowedImportExtensions.Contains(Path.GetExtension(path)))
                    {
                        collectedPaths.Add(path);
                    }
                }
                catch (Exception ex)
                {
                    LogManager.Log($"DragDrop ACV: error scanning '{path}': {ex.Message}");
                }
            }

            var validPaths = collectedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (validPaths.Count == 0)
            {
                LogManager.Log("DragDrop ACV: No allowed audio files found in drop.");
                return;
            }

            try
            {
                if (WindowMain.Instance == null || WindowMain.Instance.IsDisposed)
                {
                    return;
                }

                var loaded = await WindowMain.Instance.AudioC.LoadManyAsync(validPaths);
                var importedAudios = loaded.Where(a => a != null).Cast<AudioObj>().ToList();
                int collectionNumber = WindowMain.GetCollectionNumber(this);
                foreach (var audio in importedAudios)
                {
                    this.AudioC.Audios.Add(audio);
                    WindowMain.AudioCollectionTags[audio.Id] = collectionNumber;
                    WindowMain.Instance.AudioC.Audios.Remove(audio);
                    LogManager.Log($"{audio.Name} imported into {this.Text}.");
                }
            }
            catch (Exception ex)
            {
                LogManager.Log($"DragDrop ACV import failed: {ex.Message}");
            }
        }

        private async void listBox_audios_MouseClick(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            int clickedIndex = this.listBox_audios.IndexFromPoint(e.Location);
            if (clickedIndex == ListBox.NoMatches)
            {
                return;
            }

            // Ctrl+click multi-selection: audition newly selected samples; stop on deselect.
            if ((ModifierKeys & Keys.Control) != 0)
            {
                if (this.checkBox_autoPlay.Checked)
                {
                    bool nowSelected = this.listBox_audios.SelectedIndices.Contains(clickedIndex);
                    if (nowSelected && this.listBox_audios.Items[clickedIndex] is AudioObj selectedAudio)
                    {
                        await this.TriggerAutoPlayAsync(selectedAudio).ConfigureAwait(false);
                    }
                    else
                    {
                        await this.CancelAutoPlayAsync().ConfigureAwait(false);
                    }
                }
                return;
            }

            int index = this.listBox_audios.IndexFromPoint(e.Location);
            if (index == ListBox.NoMatches || index < 0 || index >= this.listBox_audios.Items.Count)
            {
                return;
            }

            // In MultiExtended mode, SelectedIndex can throw while selection is mutating.
            // Use SelectedIndices snapshot instead.
            int selectedCount = this.listBox_audios.SelectedIndices.Count;
            if (selectedCount != 1 || this.listBox_audios.SelectedIndices[0] != index)
            {
                return;
            }

            if (this.listBox_audios.Items[index] is AudioObj audio)
            {
                if (this.checkBox_autoPlay.Checked)
                {
                    await this.TriggerAutoPlayAsync(audio, toggleSameTrack: true).ConfigureAwait(false);
                }
            }

            try
            {
                WindowMainStaticHelpers.UnselectAll(WindowMain.CollectionViews, this);
            }
            catch (Exception ex)
            {
                LogManager.Log("UnselectAll after audio click failed: " + ex.Message);
            }
        }

        internal void UnselectAll()
        {
            if (this.IsDisposed || this.Disposing || !this.IsHandleCreated)
            {
                return;
            }

            try
            {
                if (this.InvokeRequired)
                {
                    this.BeginInvoke(new Action(this.UnselectAll));
                    return;
                }

                this.listBox_audios.ClearSelected();
            }
            catch (ObjectDisposedException)
            {
                // Window closing race.
            }
            catch (InvalidOperationException)
            {
                // Handle/lifecycle race.
            }
        }

        private async void Form_DoubleClick(object? sender, EventArgs e)
        {
            await this.CancelAutoPlayAsync();
            this.ToggleListBoxSelectAll();
        }

        private async void listBox_audios_DoubleClick(object? sender, EventArgs e)
        {
            int clickedIndex = this.listBox_audios.IndexFromPoint(this.listBox_audios.PointToClient(Cursor.Position));
            if (clickedIndex != ListBox.NoMatches)
            {
                await this.OpenTrackItemAsync(clickedIndex).ConfigureAwait(false);
                return;
            }
            else
            {
                this.ToggleListBoxSelectAll();
            }

            await this.AudioC.StopAllAsync();
        }

        private void ToggleListBoxSelectAll()
        {
            bool selectAll = this.listBox_audios.Items.Count > 0
                && this.listBox_audios.SelectedIndices.Count != this.listBox_audios.Items.Count;
            this.listBox_audios.BeginUpdate();
            try
            {
                if (selectAll)
                {
                    for (int index = 0; index < this.listBox_audios.Items.Count; index++)
                    {
                        this.listBox_audios.SetSelected(index, true);
                    }
                }
                else
                {
                    this.listBox_audios.ClearSelected();
                }
            }
            finally
            {
                try { WindowMainStaticHelpers.UnselectAll(WindowMain.CollectionViews, this); } catch { }
                this.listBox_audios.EndUpdate();
            }
        }

        private void Resize_Form_CollectionChanged(object? sender, EventArgs e)
        {
            if (e is ListChangedEventArgs membershipChange && membershipChange.ListChangedType != ListChangedType.ItemChanged &&
                this.IsHandleCreated && !this.closeCleanupStarted)
            {
                // Defer until a move/merge has attached the objects to their destination collection.
                this.BeginInvoke((Action)(() => WindowMain.Instance?.RefreshPlaylistAudioReferences()));
            }
            // Content edits do not change the number of rows. Ignoring them
            // avoids repeated layout work while a track is being edited.
            if (e is ListChangedEventArgs change && change.ListChangedType == ListChangedType.ItemChanged)
            {
                return;
            }

            int maxFormHeight = this.GetAvailableWorkingAreaHeight();
            if (this.MaximumSize.Height != maxFormHeight)
            {
                this.MaximumSize = new Size(this.MaximumSize.Width, maxFormHeight);
            }

            // Höhe der ListBox-Einträge
            int itemCount = this.listBox_audios.Items.Count;
            int itemHeight = this.listBox_audios.ItemHeight;

            // Anzahl zusätzlicher, frei sichtbarer Slots (1-2 gewünscht)
            const int ExtraVisibleSlots = 2;

            // Hier: Clearance mit einbeziehen (kann positiv oder negativ sein)
            int listBoxHeight = itemCount * itemHeight + ExtraVisibleSlots * itemHeight + this.FormListBoxClearance;

            // Zusätzliche Höhe für andere Controls und Padding
            int topPadding = this.button_export.Top;
            int controlsHeight = this.button_export.Height + 5; // Button + Abstand
            controlsHeight += 10; // Abstand unten
            controlsHeight += this.checkBox_autoPlay.Height + 10; // Checkbox + Abstand oben

            int totalHeight = topPadding + controlsHeight + listBoxHeight;

            // Begrenzen auf Maximum
            totalHeight = Math.Min(totalHeight, maxFormHeight);
            // mindestens MinimumHeight
            totalHeight = Math.Max(totalHeight, this.MinimumSize.Height);

            // Wenn Benutzer gerade manuell resized, NICHT durch BindingList das Height überschreiben.
            if (this._isUserResizing)
            {
                // Nur Layout anpassen (keine automatische Höhe setzen)
                this.AdjustLayout();
                return;
            }

            this.Height = Math.Max(this.MinimumSize.Height, Math.Min(totalHeight, maxFormHeight));

            // Layout ggf. anpassen
            this.AdjustLayout();
        }

        private int GetAvailableWorkingAreaHeight()
        {
            Rectangle workingArea = Screen.FromRectangle(this.Bounds).WorkingArea;
            return Math.Max(this.MinimumSize.Height, workingArea.Bottom - this.Top);
        }

        private void UpdateWidthToFitContent()
        {
            int maxWidth = this.MaximumSize.Width;
            // Designer default / Sicherheits-Minimum
            int minWidth = Math.Max(200, this.Width);
            int requiredWidth = minWidth;

            try
            {
                using (Graphics g = this.listBox_audios.CreateGraphics())
                {
                    for (int i = 0; i < this.listBox_audios.Items.Count; i++)
                    {
                        if (this.listBox_audios.Items[i] is AudioObj audio)
                        {
                            string text = audio.Name ?? string.Empty;
                            Size textSize = TextRenderer.MeasureText(g, text, this.listBox_audios.Font);
                            int itemWidth = textSize.Width + 120; // Platz für Dauer, Padding, etc.
                            if (itemWidth > requiredWidth)
                            {
                                requiredWidth = itemWidth;
                            }
                        }
                    }
                }

                // Scrollbar berücksichtigen (wenn ListBox vertikal scrollt)
                int visibleRows = this.listBox_audios.ItemHeight > 0 ? (this.listBox_audios.ClientSize.Height / this.listBox_audios.ItemHeight) : 0;
                if (visibleRows > 0 && this.listBox_audios.Items.Count > visibleRows)
                {
                    requiredWidth += SystemInformation.VerticalScrollBarWidth;
                }

                requiredWidth = Math.Min(Math.Max(requiredWidth + 40, minWidth), maxWidth);

                // WICHTIG: nur automatisch VERGRÖSSERN, nicht wenn der Benutzer zuletzt horizontal resized hat
                if (!this._lastUserResizeWasHorizontal && !this._isUserResizing && this.Width < requiredWidth)
                {
                    this.Width = requiredWidth;
                }
            }
            catch
            {
                // still silently fail during init
            }
        }


        private void listBox_audios_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (this.IsDisposed || this.Disposing)
            {
                return;
            }

            if (this.InvokeRequired)
            {
                try { this.BeginInvoke((Action)(() => this.listBox_audios_SelectedIndexChanged(sender, e))); }
                catch (InvalidOperationException) when (this.IsDisposed || !this.IsHandleCreated) { }
                return;
            }

            if (this.listBox_audios.IsHandleCreated && !this.listBox_audios.IsDisposed)
            {
                try
                {
                    this.listBox_audios.BeginInvoke((Action)(() =>
                    {
                        try
                        {
                            this._stableSelection = this.listBox_audios.SelectedItems
                                .Cast<AudioObj>()
                                .ToList();
                        }
                        catch (Exception ex)
                        {
                            try { LogManager.Log($"StableSelection capture suppressed: {ex}"); } catch { }
                        }
                    }));
                }
                catch { }
            }

            try
            {
                if (this.ContainsFocus || ReferenceEquals(Form.ActiveForm, this))
                {
                    WindowMain.FocusCollectionCommands(this);
                }
                else
                {
                    WindowMain.RefreshCommandSelection();
                }
            }
            catch (Exception ex)
            {
                try { LogManager.Log($"AudioCollectionView selection info update failed: {ex.Message}"); } catch { }
            }
        }

        private void listBox_audios_KeyDown(object? sender, KeyEventArgs e)
        {
            // Handle arrow key navigation for track selection (single selection only)
            // Important: Hide waveform preview first to ensure list box retains keyboard focus
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)
            {
                // Hide any showing waveform preview to return focus to list box
                this.waveformPreviewTimer.Stop();
                this.waveformPreviewIndex = -1;
                this.HideWaveformPreview();

                int currentIndex = this.listBox_audios.SelectedIndex;
                int newIndex = currentIndex;

                if (e.KeyCode == Keys.Up)
                {
                    newIndex = Math.Max(0, currentIndex - 1);
                }
                else if (e.KeyCode == Keys.Down)
                {
                    newIndex = Math.Min(this.listBox_audios.Items.Count - 1, currentIndex + 1);
                }

                if (newIndex != currentIndex)
                {
                    // Ensure clean single selection - clear any existing selection first
                    this.listBox_audios.ClearSelected();
                    this.listBox_audios.SelectedIndex = newIndex;
                    this.listBox_audios.SetSelected(newIndex, true);
                }

                // If auto-play is checked, play the newly selected track
                if (this.checkBox_autoPlay.Checked && newIndex >= 0 && newIndex < this.listBox_audios.Items.Count)
                {
                    AudioObj audio = (AudioObj)this.listBox_audios.Items[newIndex];
                    _ = this.TriggerAutoPlayAsync(audio);
                }

                if (this.ShowPreview && newIndex >= 0 && newIndex < this.listBox_audios.Items.Count)
                {
                    this.waveformPreviewIndex = newIndex;
                    this.ShowWaveformPreviewForIndex(newIndex);
                    this.listBox_audios.Focus();
                }

                e.Handled = true;
            }
            else
            {
                base.OnKeyDown(e);
            }
        }

        private void contextMenuStrip_audios_Opening(object sender, CancelEventArgs e)
        {
            this.UpdateContextMenuState();
            e.Cancel = this.GetContextAudios().Count == 0 && !this.CanShowCoOpMenu();
        }

        internal void UpdateContextMenuState()
        {
            if (!this.breakbeatBpmCustomized)
            {
                this.breakbeatBpm = (float)WorkingBpmResolver.GetWorkingBpm(this.SelectedAudios);
            }

            List<AudioObj> contextAudios = this.GetContextAudios();
            int selectedCount = contextAudios.Count;
            bool hasAny = selectedCount > 0;
            bool hasSingle = selectedCount == 1;

            this.menuToolStripItem_rename.Enabled = hasSingle;
            this.menuToolStripItem_clone.Enabled = hasSingle;
            this.menuToolStripItem_editTags.Enabled = hasAny;
            this.menuToolStripItem_enqueuePlaylist.Enabled = hasAny;
            this.menuToolStripItem_openMultitrack.Text = $"Open as Multitrack View ({selectedCount})";
            this.menuToolStripItem_openMultitrack.Enabled = hasAny && !this.openingMultitrack;
            this.menuToolStripItem_editTags.Text = selectedCount > 1 ? "Edit Tags (Many)" : "Edit Tags";
            this.menuToolStripItem_splitEqualParts.Enabled = hasSingle;
            this.menuToolStripItem_generateBreakbeat.Enabled = selectedCount > 1;
            this.menuToolStripItem_generateBreakbeatRun.Enabled = selectedCount > 1;
            this.quantumBeatEngineToolStripMenuItem.Enabled = selectedCount > 1;
            this.menuToolStripItem_atomize.Enabled = hasSingle;
            this.menuToolStripItem_atomizeRun.Enabled = hasSingle;
            this.menuToolStripItem_delete.Enabled = hasAny;
            this.menuToolStripItem_toNewCollection.Enabled = hasAny;
            this.menuToolStripItem_addIndexToNames.Enabled = hasAny;
            this.SetAddIndexToNamesMenuCheck(AreAllAudioNamesIndexed(contextAudios));
            this.menuToolStripItem_aggregateMixSelected.Enabled = selectedCount > 1;
            this.menuToolStripItem_timeStretchSelected.Enabled = hasAny;
            this.sampleModellerItem.Enabled = hasSingle;
            this.menuToolStripItem_demucsSeparateSelected.Enabled = hasSingle;
            this.menuToolStripItem_sourceSeparateDemucs.Enabled = hasSingle;
            this.menuToolStripItem_sourceSeparateAnalog.Enabled = hasSingle;
            this.menuToolStripItem_sourceSeparateDeterministic.Enabled = hasSingle;
            this.menuToolStripItem_decompile.Enabled = hasSingle;
            this.menuToolStripItem_beatClickerGame.Enabled = hasSingle;
            this.menuToolStripItem_taikoMode.Enabled = hasSingle;
            this.menuToolStripItem_createDebugLog.Enabled = hasSingle;
            this.menuToolStripItem_createDebugLog.Checked = BeatClickerDifficulty.DebugLogEnabled;
            this.toolStripComboBox_beatClickerDifficulty.Enabled = hasSingle;
            this.toolStripComboBox_beatClickerDifficulty.SelectedIndex = BeatClickerDifficulty.SelectedIndex;

            this.menuToolStripItem_atomizeSensitivityConservative.Checked = this.atomizeSensitivity == AtomizeSensitivity.Conservative;
            this.menuToolStripItem_atomizeSensitivityBalanced.Checked = this.atomizeSensitivity == AtomizeSensitivity.Balanced;
            this.menuToolStripItem_atomizeSensitivityAggressive.Checked = this.atomizeSensitivity == AtomizeSensitivity.Aggressive;

            this.menuToolStripItem_atomizeMinSlice40.Checked = this.atomizeMinSliceMs == 40;
            this.menuToolStripItem_atomizeMinSlice80.Checked = this.atomizeMinSliceMs == 80;
            this.menuToolStripItem_atomizeMinSlice140.Checked = this.atomizeMinSliceMs == 140;

            this.menuToolStripItem_atomizeTail10.Checked = this.atomizeTailPaddingMs == 10;
            this.menuToolStripItem_atomizeTail30.Checked = this.atomizeTailPaddingMs == 30;
            this.menuToolStripItem_atomizeTail60.Checked = this.atomizeTailPaddingMs == 60;

            this.menuToolStripItem_generateBreakbeatBpm80.Checked = Math.Abs(this.breakbeatBpm - 80f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatBpm875.Checked = Math.Abs(this.breakbeatBpm - 87.5f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatBpm100.Checked = Math.Abs(this.breakbeatBpm - 100f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatBpm120.Checked = Math.Abs(this.breakbeatBpm - 120f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatBpm140.Checked = Math.Abs(this.breakbeatBpm - 140f) < 0.01f;

            this.menuToolStripItem_generateBreakbeatBars1.Checked = this.breakbeatBars == 1;
            this.menuToolStripItem_generateBreakbeatBars2.Checked = this.breakbeatBars == 2;
            this.menuToolStripItem_generateBreakbeatBars4.Checked = this.breakbeatBars == 4;
            this.menuToolStripItem_generateBreakbeatBars8.Checked = this.breakbeatBars == 8;

            this.menuToolStripItem_generateBreakbeatHits6.Checked = this.breakbeatHitsPerBar == 6;
            this.menuToolStripItem_generateBreakbeatHits8.Checked = this.breakbeatHitsPerBar == 8;
            this.menuToolStripItem_generateBreakbeatHits12.Checked = this.breakbeatHitsPerBar == 12;
            this.menuToolStripItem_generateBreakbeatHits16.Checked = this.breakbeatHitsPerBar == 16;
            this.menuToolStripItem_generateBreakbeatHits24.Checked = this.breakbeatHitsPerBar == 24;

            this.menuToolStripItem_generateBreakbeatDensitySparse.Checked = Math.Abs(this.breakbeatDensity - 0.28f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatDensityBalanced.Checked = Math.Abs(this.breakbeatDensity - 0.45f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatDensityDense.Checked = Math.Abs(this.breakbeatDensity - 0.62f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatDensityMax.Checked = Math.Abs(this.breakbeatDensity - 0.82f) < 0.01f;

            this.menuToolStripItem_generateBreakbeatComplexityLow.Checked = Math.Abs(this.breakbeatComplexity - 0.75f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatComplexityBalanced.Checked = Math.Abs(this.breakbeatComplexity - 1.15f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatComplexityBusy.Checked = Math.Abs(this.breakbeatComplexity - 1.45f) < 0.01f;
            this.menuToolStripItem_generateBreakbeatComplexityWild.Checked = Math.Abs(this.breakbeatComplexity - 1.90f) < 0.01f;

            this.menuToolStripItem_generateBreakbeatResolution16.Checked = this.breakbeatResolution == 16;
            this.menuToolStripItem_generateBreakbeatResolution32.Checked = this.breakbeatResolution == 32;

            this.menuToolStripItem_generateBreakbeatSwing0.Checked = Math.Abs(this.breakbeatSwing) < 0.001f;
            this.menuToolStripItem_generateBreakbeatSwing6.Checked = Math.Abs(this.breakbeatSwing - 0.06f) < 0.001f;
            this.menuToolStripItem_generateBreakbeatSwing12.Checked = Math.Abs(this.breakbeatSwing - 0.12f) < 0.001f;
            this.menuToolStripItem_generateBreakbeatSwing18.Checked = Math.Abs(this.breakbeatSwing - 0.18f) < 0.001f;
            this.UpdateCoOpMenuState();
        }

        internal List<AudioObj> GetContextAudios()
        {
            return WindowMain.SelectedTracks.DistinctBy(audio => audio.Id).ToList();
        }

        internal static bool AreAllAudioNamesIndexed(IEnumerable<AudioObj> audios)
        {
            ArgumentNullException.ThrowIfNull(audios);
            bool foundAudio = false;
            foreach (AudioObj audio in audios)
            {
                if (!HasLeadingNumericIndex(audio.Name))
                {
                    return false;
                }

                foundAudio = true;
            }

            return foundAudio;
        }

        private void SetAddIndexToNamesMenuCheck(bool isChecked)
        {
            if (this.menuToolStripItem_addIndexToNames.Checked == isChecked)
            {
                return;
            }

            this.synchronizingAddIndexToNamesCheck = true;
            try
            {
                this.menuToolStripItem_addIndexToNames.Checked = isChecked;
            }
            finally
            {
                this.synchronizingAddIndexToNamesCheck = false;
            }
        }

        private static bool HasLeadingNumericIndex(string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            int separatorIndex = name.IndexOf(" - ", StringComparison.Ordinal);
            if (separatorIndex <= 0)
            {
                return false;
            }

            for (int index = 0; index < separatorIndex; index++)
            {
                if (name[index] is < '0' or > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private AudioObj? GetSingleContextAudio()
        {
            List<AudioObj> selected = this.GetContextAudios();
            return selected.Count == 1 ? selected[0] : null;
        }

        private void ResetAudioListBinding()
        {
            this.listBox_audios.DataSource = null;
            this.listBox_audios.DataSource = this.AudioC.Audios;
            this.listBox_audios.DisplayMember = "Name";
        }

        private void menuToolStripItem_rename_Click(object sender, EventArgs e)
        {
            AudioObj? selectedAudio = this.GetSingleContextAudio();
            if (selectedAudio == null)
            {
                return;
            }

            string input = Microsoft.VisualBasic.Interaction.InputBox("Enter new name:", "Rename Audio", selectedAudio.Name);
            if (string.IsNullOrWhiteSpace(input))
            {
                return;
            }

            selectedAudio.Rename(input);
            foreach (AudioCollectionView collection in WindowMain.CollectionViews.Where(view => !view.IsDisposed))
            {
                collection.RefreshList();
            }
            WindowMain.TrackViews.Where(tv => tv.OriginalAudio.Id == selectedAudio.Id).ToList().ForEach(tv => tv.Rename(input));
        }

        private void menuToolStripItem_clone_Click(object sender, EventArgs e)
        {
            AudioObj? selectedAudio = this.GetSingleContextAudio();
            if (selectedAudio == null)
            {
                return;
            }

            AudioObj cloned = selectedAudio.Clone();
            cloned.Name = selectedAudio.Name + " (Clone)";
            AudioCollection source = WindowMain.CollectionViews
                .FirstOrDefault(view => !view.IsDisposed && view.AudioC.Audios.Contains(selectedAudio))?.AudioC ?? this.AudioC;
            source.Audios.Add(cloned);
        }

        private void menuToolStripItem_editTags_Click(object sender, EventArgs e)
        {
            List<AudioObj> toEdit = this.GetContextAudios();
            if (toEdit.Count == 0)
            {
                return;
            }

            using TagEditorDialog tagEditor = new(toEdit);
            tagEditor.ShowDialog(this);
        }

        private void menuToolStripItem_enqueuePlaylist_Click(object? sender, EventArgs e)
        {
            List<AudioObj> selected = this.GetContextAudios();
            if (selected.Count == 0 ||
                WindowMain.Instance is not { IsDisposed: false, Disposing: false } main)
            {
                return;
            }

            try
            {
                main.EnqueuePlaylistAudiosNext(selected);
            }
            catch (Exception ex)
            {
                LogManager.Log($"Enqueue playlist failed: {ex.Message}");
                if (!this.IsDisposed && !this.Disposing)
                {
                    MessageBox.Show(this, "Could not enqueue the selected tracks: " + ex.Message,
                        "Enqueue playlist", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private async Task TriggerAutoPlayAsync(AudioObj audio, bool toggleSameTrack = false)
        {
            if (audio == null || this.closeCleanupStarted)
            {
                return;
            }

            // Cross-collection: stop any auto-play in other collections first, so
            // previews from different collections never overlap.
            foreach (var other in WindowMain.CollectionViews.Where(c => !ReferenceEquals(c, this) && !c.IsDisposed && !c.Disposing).ToArray())
            {
                try { await other.CancelAutoPlayAsync().ConfigureAwait(false); } catch { }
            }

            await this.autoPlayLock.WaitAsync().ConfigureAwait(false);
            var cts = new CancellationTokenSource();
            bool disposeCts = false;
            try
            {
                if (this.closeCleanupStarted)
                {
                    disposeCts = true;
                    return;
                }

                if (toggleSameTrack)
                {
                    bool sameTrack;
                    lock (this.autoPlayGate)
                    {
                        sameTrack = ReferenceEquals(this.autoPlayCurrent, audio);
                    }

                    if (sameTrack)
                    {
                        await this.CancelAutoPlayInternalAsync(stopCollection: false).ConfigureAwait(false);
                        disposeCts = true;
                        return;
                    }
                }

                await this.CancelAutoPlayInternalAsync(stopCollection: false).ConfigureAwait(false);
                await this.AudioC.StopAllAsync().ConfigureAwait(false);

                // Reset any leftover rate/pitch factors so auto-hear plays the raw sample
                // (a shared AudioObj may carry a non-1x factor from a previous operation).
                audio.SampleRateFactor = 1.0f;
                audio.ManualSampleRateFactor = 1.0f;
                audio.StartingOffset = 0;

                lock (this.autoPlayGate)
                {
                    this.autoPlayCts = cts;
                    this.autoPlayCurrent = audio;
                }

                try
                {
                    await audio.StopAsync().ConfigureAwait(false);
                    await audio.PlayAsync(cts.Token, () => this.OnAutoPlayPlaybackStopped(cts), 0.66f).ConfigureAwait(false);
                    _ = this.StopAfterDelayAsync(audio, cts);
                }
                catch (OperationCanceledException)
                {
                    this.ReleaseAutoPlayReference(cts);
                    disposeCts = true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Auto-play failed: {ex.Message}");
                    this.ReleaseAutoPlayReference(cts);
                    disposeCts = true;
                    _ = audio.StopAsync();
                }
            }
            finally
            {
                this.autoPlayLock.Release();
                if (disposeCts)
                {
                    cts.Dispose();
                }
            }
        }

        private async Task StopAfterDelayAsync(AudioObj audio, CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(AutoPlayMaxSeconds), cts.Token).ConfigureAwait(false);
                await audio.StopAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // expected when selection changes or dialog closes
            }
        }

        private async Task CancelAutoPlayAsync(bool stopCollection = false)
        {
            await this.autoPlayLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await this.CancelAutoPlayInternalAsync(stopCollection).ConfigureAwait(false);
            }
            finally
            {
                this.autoPlayLock.Release();
            }
        }

        private async Task CancelAutoPlayInternalAsync(bool stopCollection)
        {
            CancellationTokenSource? cts;
            AudioObj? current;
            lock (this.autoPlayGate)
            {
                cts = this.autoPlayCts;
                current = this.autoPlayCurrent;
                this.autoPlayCts = null;
                this.autoPlayCurrent = null;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }

            if (current != null)
            {
                try
                {
                    await current.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Auto-play stop failed: {ex.Message}");
                }
            }

            if (stopCollection)
            {
                await this.AudioC.StopAllAsync().ConfigureAwait(false);
            }
        }

        private void OnAutoPlayPlaybackStopped(CancellationTokenSource cts)
        {
            bool dispose = false;
            lock (this.autoPlayGate)
            {
                if (!ReferenceEquals(this.autoPlayCts, cts))
                {
                    return;
                }

                this.autoPlayCts = null;
                this.autoPlayCurrent = null;
                dispose = true;
            }

            if (dispose)
            {
                cts.Dispose();
            }
        }

        private void ReleaseAutoPlayReference(CancellationTokenSource cts)
        {
            lock (this.autoPlayGate)
            {
                if (ReferenceEquals(this.autoPlayCts, cts))
                {
                    this.autoPlayCts = null;
                    this.autoPlayCurrent = null;
                }
            }
        }



        private void ListBox_audios_MouseMove_WaveformPreview(object? sender, MouseEventArgs e)
        {
            int idx = this.listBox_audios.IndexFromPoint(e.Location);
            if (idx != this.waveformPreviewIndex)
            {
                this.waveformPreviewTimer.Stop();
                this.HideWaveformPreview();
                this.waveformPreviewIndex = idx;
                this.lastMousePos = e.Location;
                if (idx >= 0 && idx < this.listBox_audios.Items.Count)
                {
                    this.waveformPreviewTimer.Start();
                }
            }
            else
            {
                // Update position for preview placement, but don't restart timer
                this.lastMousePos = e.Location;
            }
        }

        private void ListBox_audios_MouseHover_WaveformPreview(object? sender, EventArgs e)
        {
            Point point = this.listBox_audios.PointToClient(Cursor.Position);
            int idx = this.listBox_audios.IndexFromPoint(point);
            if (idx < 0 || idx >= this.listBox_audios.Items.Count || !this.ShowPreview)
            {
                return;
            }

            this.waveformPreviewIndex = idx;
        }

        private void menuToolStripItem_beatClickerGame_Click(object sender, EventArgs e)
        {
            AudioObj? selectedAudio = this.GetSingleContextAudio();
            if (selectedAudio == null)
            {
                return;
            }

            // Close the context menu immediately so the UI doesn't appear frozen while
            // the game window is being created and the beatmap is generated.
            this.contextMenuStrip_audios.Close();

            var gameForm = new BeatClickerGameForm(selectedAudio, taikoMode: false, difficultyIndex: BeatClickerDifficulty.SelectedIndex);
            gameForm.StartGame();
        }

        private void menuToolStripItem_taikoMode_Click(object sender, EventArgs e)
        {
            AudioObj? selectedAudio = this.GetSingleContextAudio();
            if (selectedAudio == null)
            {
                return;
            }

            this.contextMenuStrip_audios.Close();

            var gameForm = new BeatClickerGameForm(selectedAudio, taikoMode: true, difficultyIndex: BeatClickerDifficulty.SelectedIndex);
            gameForm.StartGame();
        }

        private void toolStripComboBox_beatClickerDifficulty_SelectedIndexChanged(object sender, EventArgs e)
        {
            int idx = this.toolStripComboBox_beatClickerDifficulty.SelectedIndex;
            if (idx >= 0 && idx < BeatClickerDifficulty.Levels.Length)
            {
                BeatClickerDifficulty.SelectedIndex = idx;
            }
        }

        private void menuToolStripItem_createDebugLog_Click(object sender, EventArgs e)
        {
            // CheckOnClick already toggled the Checked state; persist it app-wide.
            // Re-open the context menu: this is a simple toggle (no game is launched),
            // so the menu should stay open so the user can keep choosing. ToolStrip
            // closes the menu on click, so we re-show it at the last known location.
            BeatClickerDifficulty.DebugLogEnabled = this.menuToolStripItem_createDebugLog.Checked;
            if (this.contextMenuStrip_audios.Visible)
            {
                return;
            }
            this.contextMenuStrip_audios.Show(this.listBox_audios, this.contextMenuShowLocation);
        }

        private void ListBox_audios_MouseLeave_WaveformPreview(object? sender, EventArgs e)
        {
            this.waveformPreviewTimer.Stop();
            this.HideWaveformPreview();
            this.waveformPreviewIndex = -1;
        }

        private void checkBox_preview_CheckedChanged(object? sender, EventArgs e)
        {
            this.SynchronizeSharedCheckboxes(preview: true);
            this.waveformPreviewTimer.Stop();
            this.HideWaveformPreview();
            if (!this.ShowPreview || this.waveformPreviewIndex < 0 ||
                this.waveformPreviewIndex >= this.listBox_audios.Items.Count)
            {
                return;
            }

            this.waveformPreviewTimer.Start();
        }

        private void SynchronizeSharedCheckboxes(bool preview)
        {
            if (synchronizingSharedCheckboxes || (Control.ModifierKeys & Keys.Control) == 0)
            {
                return;
            }

            bool value = preview ? this.checkBox_preview.Checked : this.checkBox_autoPlay.Checked;
            if (preview)
            {
                sharedPreviewState = value;
            }
            else
            {
                sharedAutoPlayState = value;
            }

            synchronizingSharedCheckboxes = true;
            try
            {
                foreach (AudioCollectionView view in WindowMain.CollectionViews.Where(view => !view.IsDisposed))
                {
                    if (preview)
                    {
                        view.checkBox_preview.Checked = value;
                    }
                    else
                    {
                        view.checkBox_autoPlay.Checked = value;
                    }
                }
            }
            finally
            {
                synchronizingSharedCheckboxes = false;
            }
        }

        private void WaveformPreviewTimer_Tick(object? sender, EventArgs e)
        {
            this.waveformPreviewTimer.Stop();
            if (this.waveformPreviewIndex < 0 || this.waveformPreviewIndex >= this.listBox_audios.Items.Count)
            {
                return;
            }

            if (this.listBox_audios.Items[this.waveformPreviewIndex] is AudioObj audio && this.ShowPreview)
            {
                int selectedCount = this.listBox_audios.SelectedIndices.Count;
                bool hoveredIsSelected = this.listBox_audios.GetSelected(this.waveformPreviewIndex);

                // Multiple selection AND hovering a selected item → show concatenated preview
                if (selectedCount > 1 && hoveredIsSelected)
                {
                    List<Bitmap> previews = new();
                    foreach (int selIdx in this.listBox_audios.SelectedIndices.Cast<int>().OrderBy(i => i))
                    {
                        if (this.listBox_audios.Items[selIdx] is AudioObj selAudio)
                        {
                            Bitmap? bmp = selAudio.WaveformPreview;
                            if (bmp != null)
                            {
                                previews.Add(bmp);
                            }
                        }
                    }

                    if (previews.Count == 0)
                    {
                        return;
                    }

                    if (this.waveformPreviewForm == null || this.waveformPreviewForm.IsDisposed)
                    {
                        this.waveformPreviewForm = new WaveformPreview();
                    }

                    Point screenPos = this.listBox_audios.PointToScreen(this.lastMousePos);
                    screenPos.Offset(20, 10); // etwas rechts/unten von der Maus

                    if (previews.Count == 1)
                    {
                        this.waveformPreviewForm.ShowWaveform(previews[0], screenPos);
                    }
                    else
                    {
                        this.waveformPreviewForm.ShowConcatenatedWaveforms(previews, screenPos);
                    }
                }
                // No selection or single selection → show the hovered item's own preview
                else
                {
                    Bitmap? bmp = audio.WaveformPreview;
                    if (bmp != null)
                    {
                        if (this.waveformPreviewForm == null || this.waveformPreviewForm.IsDisposed)
                        {
                            this.waveformPreviewForm = new WaveformPreview();
                        }

                        Point screenPos = this.listBox_audios.PointToScreen(this.lastMousePos);
                        screenPos.Offset(20, 10); // etwas rechts/unten von der Maus
                        this.waveformPreviewForm.ShowWaveform(bmp, screenPos);
                    }
                }
            }
        }

        private void HideWaveformPreview()
        {
            if (this.waveformPreviewForm != null && this.waveformPreviewForm.Visible)
            {
                this.waveformPreviewForm.Hide();
            }
        }

        private void ShowWaveformPreviewForIndex(int index)
        {
            if (index < 0 || index >= this.listBox_audios.Items.Count)
            {
                return;
            }

            if (!this.ShowPreview)
            {
                return;
            }

            if (this.listBox_audios.Items[index] is AudioObj audio && audio.WaveformPreview is Bitmap bmp)
            {
                if (this.waveformPreviewForm == null || this.waveformPreviewForm.IsDisposed)
                {
                    this.waveformPreviewForm = new WaveformPreview();
                }

                Point screenPos = this.listBox_audios.PointToScreen(this.listBox_audios.GetItemRectangle(index).Location);
                screenPos.Offset(20, 10); // etwas rechts/unten von der ListBox
                this.waveformPreviewForm.ShowWaveform(bmp, screenPos);
            }
        }

        private async void toolStripComboBox_orderBy_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (this.suppressOrderBySelectionChanged)
            {
                return;
            }

            await this.ApplyOrderBySelectionAsync();
        }

        private async Task ApplyOrderBySelectionAsync()
        {
            string? selected = this.toolStripComboBox_orderBy.SelectedItem as string;
            if (string.IsNullOrEmpty(selected) || this.AudioCount <= 0)
            {
                return;
            }

            bool descending = selected == this.lastAppliedOrderBy
                ? !this.orderByDescending
                : selected == "BPM";

            AudioObj[] snapshot = this.AudioC.Audios.ToArray();
            this.toolStripComboBox_orderBy.Enabled = false;

            try
            {
                AudioObj[] ordered = await Task.Run(() => SortAudioSnapshot(snapshot, selected, descending));
                if (this.IsDisposed || this.closeCleanupStarted || !IsCurrentAudioOrder(snapshot))
                {
                    return;
                }

                this.listBox_audios.BeginUpdate();
                try
                {
                    this.AudioC.Audios.ReplaceInPlace(ordered);
                    if (this.AudioC.AddIndexToNames)
                    {
                        this.AudioC.ToggleAddIndexToNames();
                    }

                    this.lastAppliedOrderBy = selected;
                    this.orderByDescending = descending;
                }
                finally
                {
                    this.listBox_audios.EndUpdate();
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(ex);
            }
            finally
            {
                if (!this.IsDisposed)
                {
                    this.suppressOrderBySelectionChanged = true;
                    try
                    {
                        this.toolStripComboBox_orderBy.SelectedIndex = -1;
                        this.toolStripComboBox_orderBy.Text = selected + " ";
                    }
                    finally
                    {
                        this.suppressOrderBySelectionChanged = false;
                    }

                    this.toolStripComboBox_orderBy.Enabled = true;
                }
            }
        }

        private static AudioObj[] SortAudioSnapshot(AudioObj[] audios, string criterion, bool descending)
        {
            return criterion switch
            {
                "Duration" => SortAudioSnapshot(audios, audio => audio.Duration, descending),
                "Created At" => SortAudioSnapshot(audios, audio => audio.CreatedAt, descending),
                "Name" => SortAudioSnapshot(audios, audio => audio.Name, descending),
                "BPM" => SortAudioSnapshot(audios, audio => audio.Bpm > 0f ? audio.Bpm : audio.ScannedBpm, descending),
                _ => audios
            };
        }

        private static AudioObj[] SortAudioSnapshot<TKey>(AudioObj[] audios, Func<AudioObj, TKey> keySelector, bool descending)
        {
            return descending
                ? audios.OrderByDescending(keySelector).ToArray()
                : audios.OrderBy(keySelector).ToArray();
        }

        private bool IsCurrentAudioOrder(AudioObj[] snapshot)
        {
            if (this.AudioC.Audios.Count != snapshot.Length)
            {
                return false;
            }

            for (int index = 0; index < snapshot.Length; index++)
            {
                if (!ReferenceEquals(this.AudioC.Audios[index], snapshot[index]))
                {
                    return false;
                }
            }

            return true;
        }

        private async void convertToMIDIToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var track = this.GetSingleContextAudio();
            if (track == null)
            {
                return;
            }

            using MidiConversionPresetDialog presetDialog = new();
            if (presetDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            using CancellationTokenSource conversionCts = new();
            ProgressDialog? progressDialog = null;
            Progress<double> progress = new(value => progressDialog?.Report(value));
            progressDialog = new(
                title: "Converting audio to MIDI...",
                progress: progress,
                windowCloseDelay: 2.0d,
                ct: conversionCts.Token,
                cancellationSource: conversionCts);
            Cursor previousCursor = Cursor.Current ?? Cursors.Default;
            try
            {
                this.UseWaitCursor = true;
                progressDialog.UseWaitCursor = true;
                progressDialog.Show(this);
                progressDialog.BringToFront();
                MidiFileData? midiData = await MidiFileData.ConvertAsync(
                    track,
                    maxWorkers: Environment.ProcessorCount,
                    cancellationToken: conversionCts.Token,
                    progress: progress,
                    preset: presetDialog.SelectedPreset);

                progressDialog.Complete();
                var window = new MidiWindow(null, midiData);
                window.Show();
            }
            catch (OperationCanceledException) when (conversionCts.IsCancellationRequested)
            {
                progressDialog.Close();
            }
            catch (Exception ex)
            {
                LogManager.Log($"MIDI conversion failed: {ex}");
                progressDialog.Close();
                ModularAudience.Forms.Helpers.WindowMainStaticHelpers.ShowErrorWithCopyButton(this, "MIDI conversion failed", ex);
            }
            finally
            {
                this.UseWaitCursor = false;
                Cursor.Current = previousCursor;
            }
        }

        private void neuralFeedbackEngineToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var selectedAudios = this.GetContextAudios();

            NeuralBeatEngineDialog dlg = new(selectedAudios);
            dlg.Show(this);
        }

        private void concatSelectedWaveformsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // Render preview of all selected waveforms vertically as one bitmap that can be copied, saved, or screenshotted
        }
    }
}

