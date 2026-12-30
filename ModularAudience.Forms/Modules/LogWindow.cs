using ModularAudience.Audio;

namespace ModularAudience.Forms
{
    /// <summary>
    /// Standalone log window. It docks to the right side of its owner window
    /// (like an AudioCollectionView) and follows the owner while it moves or resizes.
    /// </summary>
    public partial class LogWindow : Form
    {
        private const int DockMargin = 4;

        private readonly Action<float>? _fontSizeChanged;
        private LogListZoomController? _logZoom;
        private ToolTip? _logToolTip;
        private ContextMenuStrip? _logContextMenu;
        private int _logSelectionAnchor = -1;
        private int _logDragEndIndex = -1;
        private bool _logShiftDragging;

        public LogWindow(Form owner, float initialFontSize, Action<float>? fontSizeChanged)
        {
            _fontSizeChanged = fontSizeChanged;
            InitializeComponent();

            // Compact font & fixed item height.
            // IntegralHeight must be false, otherwise WinForms shrinks/grows the whole control
            // to fit a whole number of rows whenever ItemHeight changes (e.g. Ctrl+Wheel).
            this.listBox_log.IntegralHeight = false;
            this.listBox_log.DrawMode = DrawMode.OwnerDrawFixed;
            this._logZoom = new LogListZoomController(this.listBox_log, initialFontSize);
            this._logZoom.Changed += (_, _) => _fontSizeChanged?.Invoke(_logZoom.Size);

            this.listBox_log.Items.Clear();
            this.listBox_log.DataSource = LogManager.Logs;
            this.listBox_log.HorizontalScrollbar = true;

            // Enable double buffering to reduce white/blank flicker when scrolling or updating
            try
            {
                var prop = this.listBox_log.GetType().GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                prop?.SetValue(this.listBox_log, true, null);
            }
            catch { }

            // MultiExtended is the only mode that allows SetSelected() and gives us the
            // native click / ctrl+click / shift+click behaviour we build upon.
            this.listBox_log.SelectionMode = SelectionMode.MultiExtended;

            // We own the rendering, so no system blue highlight is drawn.
            this.listBox_log.DrawItem += ListBox_Log_DrawItem;

            // Re-render when the bound collection changed.
            LogManager.Logs.ListChanged += (_, __) =>
            {
                try { this.listBox_log.Invalidate(); } catch { }
            };

            // Keep view pinned to the newest entry unless the user scrolled away.
            LogManager.Logs.ListChanged += (_, __) =>
            {
                try
                {
                    if (LogManager.AutoScroll && LogManager.Logs.Count > 0)
                    {
                        this.listBox_log.TopIndex = LogManager.Logs.Count - 1;
                    }
                }
                catch { }
            };

            Register_ListBox_Log_ToolTip();
            Register_ListBox_Log_Selection();
            Register_ListBox_Log_ContextMenu();

            // Dock like an AudioCollectionView: start docked at the right edge of the owner
            // and follow it while it moves or resizes.
            owner.LocationChanged += (_, __) => DockToOwner(owner);
            owner.SizeChanged += (_, __) => DockToOwner(owner);
            owner.Disposed += (_, __) =>
            {
                try { if (!this.IsDisposed) this.Close(); } catch { }
            };
            this.Shown += (_, __) => DockToOwner(owner);
        }

        /// <summary>Applies a new log font size (persisted preference / Ctrl+Wheel zoom).</summary>
        internal void ApplyFontSize(float size) => this._logZoom?.Apply(size);

        private void DockToOwner(Form owner)
        {
            if (owner == null || owner.IsDisposed || this.IsDisposed)
            {
                return;
            }

            try
            {
                Rectangle workingArea = Screen.FromControl(owner).WorkingArea;

                // Keep the window fully inside the working area, like AudioCollectionView does on move.
                int maxWidth = Math.Max(this.MinimumSize.Width, workingArea.Width - 2 * DockMargin);
                if (this.Width > maxWidth)
                {
                    this.Width = maxWidth;
                }

                int maxHeight = Math.Max(this.MinimumSize.Height, workingArea.Height - 2 * DockMargin);
                if (this.Height > maxHeight)
                {
                    this.Height = maxHeight;
                }

                int x = owner.Right + DockMargin;
                if (x + this.Width > workingArea.Right)
                {
                    // Not enough room on the right: fall back to the left side of the owner,
                    // or clamp into the working area when neither side fits.
                    x = owner.Left - this.Width - DockMargin;
                    if (x < workingArea.Left)
                    {
                        x = Math.Max(workingArea.Left, workingArea.Right - this.Width);
                    }
                }

                int y = Math.Clamp(owner.Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - this.Height));
                this.Location = new Point(x, y);
            }
            catch { }
        }

        private void ListBox_Log_DrawItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= LogManager.Logs.Count)
            {
                return;
            }

            Color background = this.listBox_log.BackColor;
            Color foreground = this.listBox_log.ForeColor;
            bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;

            if (selected)
            {
                background = Theming.ThemeManager.GetColor(this.listBox_log, "SelectionBackColor", Color.FromArgb(38, 62, 58));
                foreground = Theming.ThemeManager.GetColor(this.listBox_log, "SelectionForeColor", Color.FromArgb(220, 245, 235));
            }
            else if ((e.State & DrawItemState.ComboBoxEdit) != 0)
            {
                return;
            }

            using (Brush backgroundBrush = new SolidBrush(background))
            {
                e.Graphics.FillRectangle(backgroundBrush, e.Bounds);
            }

            string text = LogManager.Logs[e.Index];
            const int textPadding = 2;

            using (Brush textBrush = new SolidBrush(foreground))
            {
                TextRenderer.DrawText(
                    e.Graphics,
                    text,
                    this.listBox_log.Font,
                    new Rectangle(e.Bounds.Left + textPadding, e.Bounds.Top, e.Bounds.Width - textPadding, e.Bounds.Height),
                    foreground,
                    TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        private void Register_ListBox_Log_ToolTip()
        {
            _logToolTip = new ToolTip(components)
            {
                AlwaysAvailable = true,
                AutoPopDelay = 30000,
                InitialDelay = 300,
                ReshowDelay = 100,
                ShowAlways = true,
                UseAnimation = false,
                UseFading = false
            };

            this.listBox_log.MouseMove += (_, e) =>
            {
                int index = this.listBox_log.IndexFromPoint(e.Location);
                if (index < 0 || index >= LogManager.Logs.Count)
                {
                    return;
                }

                string fullText = LogManager.Logs[index];
                if (!string.IsNullOrEmpty(fullText) && _logToolTip!.GetToolTip(this.listBox_log) != fullText)
                {
                    _logToolTip.SetToolTip(this.listBox_log, fullText);
                }
            };
        }

        /// <summary>Resolves a y coordinate to a row index, clamping into the valid range when over empty space.</summary>
        private int GetLogIndexFromPoint(int y)
        {
            int count = LogManager.Logs.Count;
            if (count == 0)
            {
                return -1;
            }

            int index = this.listBox_log.IndexFromPoint(new Point(0, y));
            if (index >= 0)
            {
                return Math.Min(index, count - 1);
            }

            // Clicked in the empty area below the last item: select the last row.
            return count - 1;
        }

        private void SetLogSelectedRange(int start, int end)
        {
            int count = LogManager.Logs.Count;
            if (count == 0 || start < 0 || end < 0)
            {
                return;
            }

            int min = Math.Clamp(Math.Min(start, end), 0, count - 1);
            int max = Math.Clamp(Math.Max(start, end), 0, count - 1);

            this.listBox_log.BeginUpdate();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    this.listBox_log.SetSelected(i, i >= min && i <= max);
                }
            }
            finally
            {
                this.listBox_log.EndUpdate();
            }
        }

        private void SelectLogSingle(int index, bool toggle)
        {
            if (index < 0 || index >= LogManager.Logs.Count)
            {
                return;
            }

            if (toggle)
            {
                this.listBox_log.SetSelected(index, !this.listBox_log.GetSelected(index));
            }
            else
            {
                this.listBox_log.SelectedIndices.Clear();
                this.listBox_log.SetSelected(index, true);
            }

            _logSelectionAnchor = index;
        }

        private void Register_ListBox_Log_Selection()
        {
            // SelectionMode.MultiExtended already implements plain click, ctrl+click toggle and
            // shift+click range selection natively - and it is the only mode where SetSelected()
            // is allowed. So we must NOT redo those gestures here, otherwise every gesture is
            // applied twice (which made ctrl+click cancel itself out).
            //
            // We only add what the native control cannot do:
            //   * live shift+drag range selection
            //   * shift+drag / click that starts in the empty area below the last row

            this.listBox_log.SelectedIndexChanged += (_, __) =>
            {
                if (!_logShiftDragging)
                {
                    _logSelectionAnchor = this.listBox_log.SelectedIndex;
                }
            };

            this.listBox_log.MouseDown += (_, e) =>
            {
                this.listBox_log.Focus();

                if (e.Button != MouseButtons.Left)
                {
                    return;
                }

                if ((ModifierKeys & Keys.Shift) != Keys.Shift)
                {
                    return;
                }

                // Shift gesture: take over so we can extend the range while dragging.
                if (_logSelectionAnchor < 0)
                {
                    _logSelectionAnchor = this.listBox_log.SelectedIndex;
                }
                if (_logSelectionAnchor < 0)
                {
                    _logSelectionAnchor = GetLogIndexFromPoint(e.Y);
                }

                _logShiftDragging = true;
                _logDragEndIndex = GetLogIndexFromPoint(e.Y);
                this.listBox_log.Capture = true;

                if (_logDragEndIndex >= 0)
                {
                    SetLogSelectedRange(_logSelectionAnchor, _logDragEndIndex);
                }
            };

            this.listBox_log.MouseMove += (_, e) =>
            {
                if (!_logShiftDragging || (e.Button & MouseButtons.Left) != MouseButtons.Left)
                {
                    return;
                }

                if (_logSelectionAnchor < 0)
                {
                    return;
                }

                int index = GetLogIndexFromPoint(e.Y);
                if (index >= 0)
                {
                    _logDragEndIndex = index;
                    SetLogSelectedRange(_logSelectionAnchor, index);
                }
            };

            this.listBox_log.MouseUp += (_, e) =>
            {
                if (e.Button != MouseButtons.Left)
                {
                    return;
                }

                if (_logShiftDragging && _logSelectionAnchor >= 0 && _logDragEndIndex >= 0)
                {
                    // Re-apply once more: when the drag began in the empty area the native
                    // handler cleared the selection after our MouseDown ran.
                    SetLogSelectedRange(_logSelectionAnchor, _logDragEndIndex);
                }

                EndLogRangeDrag();
            };

            // If the mouse is released outside the list (or the control loses the mouse /
            // focus) MouseUp never arrives - make sure the drag state can never get stuck,
            // otherwise a later gesture would be treated as a shift+drag.
            this.listBox_log.MouseCaptureChanged += (_, _) =>
            {
                if (!this.listBox_log.Capture)
                {
                    EndLogRangeDrag();
                }
            };
            this.listBox_log.LostFocus += (_, __) => EndLogRangeDrag();

        }

        private void EndLogRangeDrag()
        {
            _logShiftDragging = false;
            _logDragEndIndex = -1;
            if (this.listBox_log.Capture)
            {
                this.listBox_log.Capture = false;
            }
        }

        private void Register_ListBox_Log_ContextMenu()
        {
            _logContextMenu = new ContextMenuStrip();

            ToolStripMenuItem copyItem = new("Copy Log Line(s)");
            copyItem.Click += (_, __) =>
            {
                var lines = this.listBox_log.SelectedIndices
                    .Cast<int>()
                    .Where(i => i >= 0 && i < LogManager.Logs.Count)
                    .Select(i => LogManager.Logs[i])
                    .ToList();

                if (lines.Count == 0)
                {
                    return;
                }

                try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); } catch { }
            };
            _logContextMenu.Items.Add(copyItem);

            _logContextMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem clearItem = new("Clear Logs")
            {
                ForeColor = Color.Firebrick
            };
            clearItem.Click += (_, __) =>
            {
                _logSelectionAnchor = -1;
                LogManager.ClearLogs();
            };
            _logContextMenu.Items.Add(clearItem);

            _logContextMenu.Opening += (_, e) =>
            {
                // Select the row under the cursor so the menu acts on it.
                Point client = this.listBox_log.PointToClient(Cursor.Position);
                int index = GetLogIndexFromPoint(client.Y);

                if (index >= 0 && !this.listBox_log.GetSelected(index))
                {
                    _logSelectionAnchor = index;
                    SelectLogSingle(index, toggle: false);
                }

                copyItem.Enabled = this.listBox_log.SelectedIndices.Count > 0;
                clearItem.Enabled = LogManager.Logs.Count > 0;

                if (!copyItem.Enabled)
                {
                    e.Cancel = true;
                }
            };

            this.listBox_log.ContextMenuStrip = _logContextMenu;
        }

        private void listBox_log_Click(object sender, MouseEventArgs e)
        {
            // Right-click: show context menu to copy all log entries to clipboard
            if (e.Button != MouseButtons.Right)
            {
                return;
            }

            if (this.listBox_log.Items.Count == 0)
            {
                return;
            }

            var contextMenu = new ContextMenuStrip();
            var copyAllItem = new ToolStripMenuItem("Copy All");
            copyAllItem.Click += (s, args) =>
            {
                try
                {
                    string allLogs = string.Join(Environment.NewLine, this.listBox_log.Items.Cast<object>().Select(o => o?.ToString() ?? string.Empty));
                    if (!string.IsNullOrEmpty(allLogs))
                    {
                        Clipboard.SetText(allLogs);
                    }
                }
                catch { /* ignore clipboard errors */ }
            };
            contextMenu.Items.Add(copyAllItem);

            // Show at mouse location relative to the list box
            try
            {
                contextMenu.Show(this.listBox_log, e.Location);
            }
            catch
            {
                // Fallback: show at cursor position
                try { contextMenu.Show(Cursor.Position); } catch { }
            }
        }

        private void listBox_log_DoubleClick(object sender, EventArgs e)
        {
            if (ModifierKeys.HasFlag(Keys.Control))
            {
                string allLogs = string.Join(Environment.NewLine, LogManager.Logs);
                Clipboard.SetText(allLogs);
            }
        }
    }
}
