#nullable enable
using ModularAudience.Audio.Processing;
using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using static ModularAudience.Audio.Processing.AudioVisualizerProcessor;

namespace ModularAudience.Forms
{
    /// <summary>
    /// Extended visualizer studio UI. Preset, mode, shape, color theme and
    /// background are independent and always resolve into one VisualizerConfig.
    /// </summary>
    public partial class VisualizerDialog
    {
        private ComboBox _studioShape = null!;
        private ComboBox _studioTheme = null!;
        private ComboBox _studioBackgroundKind = null!;
        private ComboBox _studioBackgroundFit = null!;
        private TextBox _studioBackgroundPath = null!;
        private Button _studioBrowse = null!;
        private Button _studioAccentColor = null!;
        private Button _studioApplyPreset = null!;
        private NumericUpDown _studioGlow = null!;
        private NumericUpDown _studioSteps = null!;
        private NumericUpDown _studioIntensity = null!;
        private NumericUpDown _studioDim = null!;
        private NumericUpDown _studioOpacity = null!;
        private NumericUpDown _studioStart = null!;
        private CheckBox _studioLoop = null!;
        private Label _studioSummary = null!;
        private bool _studioEventsSuppressed;

        private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };
        private static readonly string[] VideoExtensions = { ".mp4", ".mov", ".avi", ".mkv", ".flv", ".webm" };

        internal void InitializeStudioUi()
        {
            this.comboBox_visPreset.DataSource = VisualizerCatalog.GetPresetInfos();
            this.comboBox_visPreset.DisplayMember = nameof(VisualizerPresetInfo.DisplayName);
            this.comboBox_visPreset.ValueMember = nameof(VisualizerPresetInfo.Preset);
            this.comboBox_visPreset.SelectedIndexChanged += this.Studio_ApplyPreset;

            this.comboBox_mode.DataSource = VisualizerCatalog.GetVisualizerModes();
            this.comboBox_mode.SelectedIndexChanged += this.Studio_UpdateSummary;

            this._studioShape = AddCombo("Shape", 480, 141, 180, VisualizerCatalog.GetVisualizerShapes());
            this._studioShape.SelectedIndexChanged += this.Studio_ShapeChanged;

            this._studioTheme = AddCombo("Color Theme", 480, 185, 180, VisualizerCatalog.GetVisualizerColorThemes());
            this._studioTheme.SelectedIndexChanged += this.Studio_ThemeChanged;

            AddLabel("Style", 480, 123);

            this._studioApplyPreset = new Button
            {
                Text = "Reset to preset defaults",
                Location = new Point(666, 141),
                Size = new Size(190, 25)
            };
            this._studioApplyPreset.Click += this.Studio_ApplyPreset;
            this.Controls.Add(this._studioApplyPreset);

            this._studioAccentColor = new Button
            {
                Text = "Accent",
                Location = new Point(666, 185),
                Size = new Size(90, 23),
                UseVisualStyleBackColor = false
            };
            this._studioAccentColor.Click += this.Studio_AccentColor_Click;
            this.Controls.Add(this._studioAccentColor);

            AddLabel("Primary = Graph / Secondary = Accent / Background = Back", 666, 211);

            this._studioGlow = AddNumeric("Glow", 480, 245, 0m, 12m, 0.1m);
            this._studioSteps = AddNumeric("Detail / Steps", 570, 245, 4m, 2048m, 8m);
            this._studioIntensity = AddNumeric("Intensity %", 660, 245, 10m, 400m, 5m);

            AddLabel("Background layer", 480, 283);

            this._studioBackgroundKind = AddCombo("Source", 480, 301, 110,
                new BindingList<VisualizerBackgroundKind>(Enum.GetValues(typeof(VisualizerBackgroundKind)).Cast<VisualizerBackgroundKind>().ToList()));
            this._studioBackgroundKind.SelectedIndexChanged += this.Studio_BackgroundKindChanged;

            this._studioBackgroundPath = new TextBox
            {
                Location = new Point(480, 344),
                Size = new Size(280, 23),
                ReadOnly = true
            };
            this.Controls.Add(this._studioBackgroundPath);

            this._studioBrowse = new Button
            {
                Text = "Browse image / MP4...",
                Location = new Point(766, 344),
                Size = new Size(160, 23)
            };
            this._studioBrowse.Click += this.Studio_Browse_Click;
            this.Controls.Add(this._studioBrowse);

            this._studioBackgroundFit = AddCombo("Fit", 600, 301, 100,
                new BindingList<VisualizerBackgroundFit>(Enum.GetValues(typeof(VisualizerBackgroundFit)).Cast<VisualizerBackgroundFit>().ToList()));

            this._studioDim = AddNumeric("Dim %", 480, 383, 0m, 100m, 5m);
            this._studioOpacity = AddNumeric("Opacity %", 570, 383, 0m, 100m, 5m);
            this._studioStart = AddNumeric("Video start sec.", 660, 383, 0m, 3600m, 1m);

            this._studioLoop = new CheckBox
            {
                Text = "Loop video",
                Location = new Point(766, 384),
                AutoSize = true,
                Checked = true
            };
            this.Controls.Add(this._studioLoop);

            this._studioSummary = new Label
            {
                Location = new Point(480, 430),
                Size = new Size(450, 40),
                Text = ""
            };
            this.Controls.Add(this._studioSummary);

            this._studioApplyPreset.PerformClick();
            this.Studio_BackgroundKindChanged(null, EventArgs.Empty);
        }

        private ComboBox AddCombo(string label, int x, int y, int width, object dataSource)
        {
            AddLabel(label, x, y - 18);
            var combo = new ComboBox
            {
                Location = new Point(x, y),
                Size = new Size(width, 23),
                DropDownStyle = ComboBoxStyle.DropDownList,
                DataSource = dataSource
            };
            this.Controls.Add(combo);
            return combo;
        }

        private NumericUpDown AddNumeric(string label, int x, int y, decimal min, decimal max, decimal increment)
        {
            AddLabel(label, x, y - 18);
            var numeric = new NumericUpDown
            {
                Location = new Point(x, y),
                Size = new Size(80, 23),
                Minimum = min,
                Maximum = max,
                Increment = increment,
                DecimalPlaces = 1
            };
            this.Controls.Add(numeric);
            return numeric;
        }

        private void AddLabel(string text, int x, int y)
        {
            this.Controls.Add(new Label
            {
                Text = text,
                Location = new Point(x, y),
                AutoSize = true
            });
        }

        private VisualizerPresetInfo SelectedPresetInfo
            => this.comboBox_visPreset.SelectedItem as VisualizerPresetInfo
               ?? VisualizerCatalog.GetPresetInfo(VisualizerPreset.Default);

        private void Studio_ApplyPreset(object? sender, EventArgs e)
        {
            if (this._studioEventsSuppressed || this._studioShape is null || this._studioTheme is null)
            {
                return;
            }

            var info = this.SelectedPresetInfo;
            this._studioEventsSuppressed = true;
            try
            {
                this.comboBox_mode.SelectedItem = info.Mode;
                this._studioShape.SelectedItem = info.Shape;
                this._studioTheme.SelectedItem = info.Theme;
                this.button_colorGraph.BackColor = ThemeColor(info.Theme, primary: true);
                this._studioAccentColor.BackColor = ThemeColor(info.Theme, primary: false);
                this.button_backColor.BackColor = VisualizerCatalog.GetThemeInfo(info.Theme).Background;
                this._studioGlow.Value = (decimal) Math.Clamp(info.Options.Glow, 0f, 12f);
                this._studioSteps.Value = (decimal) Math.Clamp(info.Options.Steps, 4, 2048);
                this._studioIntensity.Value = (decimal) Math.Clamp(info.Options.Intensity * 100f, 10f, 400f);
            }
            finally
            {
                this._studioEventsSuppressed = false;
            }

            this.Studio_UpdateSummary(null, EventArgs.Empty);
        }

        private static Color ThemeColor(VisualizerColorTheme theme, bool primary)
        {
            var info = VisualizerCatalog.GetThemeInfo(theme);
            return primary ? info.Primary : info.Secondary;
        }

        private void Studio_ThemeChanged(object? sender, EventArgs e)
        {
            if (this._studioEventsSuppressed)
            {
                return;
            }

            if (this._studioTheme.SelectedItem is VisualizerColorTheme theme && theme != VisualizerColorTheme.Custom)
            {
                this.button_colorGraph.BackColor = ThemeColor(theme, true);
                this._studioAccentColor.BackColor = ThemeColor(theme, false);
                this.button_backColor.BackColor = VisualizerCatalog.GetThemeInfo(theme).Background;
            }

            this.Studio_UpdateSummary(null, EventArgs.Empty);
        }

        private void Studio_ShapeChanged(object? sender, EventArgs e) => this.Studio_UpdateSummary(null, EventArgs.Empty);

        private void Studio_AccentColor_Click(object? sender, EventArgs e)
        {
            using var dialog = new ColorDialog { Color = this._studioAccentColor.BackColor, FullOpen = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                this._studioAccentColor.BackColor = dialog.Color;
                this._studioEventsSuppressed = true;
                this._studioTheme.SelectedItem = VisualizerColorTheme.Custom;
                this._studioEventsSuppressed = false;
                this.Studio_UpdateSummary(null, EventArgs.Empty);
            }
        }

        private void Studio_BackgroundKindChanged(object? sender, EventArgs e)
        {
            if (this._studioBackgroundKind is null)
            {
                return;
            }

            bool fileBased = (VisualizerBackgroundKind?) this._studioBackgroundKind.SelectedItem
                is VisualizerBackgroundKind.Image or VisualizerBackgroundKind.Video;
            this._studioBackgroundPath.Enabled = fileBased;
            this._studioBrowse.Enabled = fileBased;
            this._studioBackgroundFit.Enabled = fileBased;
            this._studioDim.Enabled = fileBased;
            this._studioOpacity.Enabled = fileBased;
            this._studioStart.Enabled = (VisualizerBackgroundKind?) this._studioBackgroundKind.SelectedItem == VisualizerBackgroundKind.Video;
            this._studioLoop.Enabled = this._studioStart.Enabled;
            this.Studio_UpdateSummary(null, EventArgs.Empty);
        }

        private void Studio_Browse_Click(object? sender, EventArgs e)
        {
            using var dialog = new OpenFileDialog
            {
                Filter = "Image or video|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.mp4;*.mov;*.avi;*.mkv|All files|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            string ext = Path.GetExtension(dialog.FileName).ToLowerInvariant();
            var kind = VideoExtensions.Contains(ext)
                ? VisualizerBackgroundKind.Video
                : ImageExtensions.Contains(ext)
                    ? VisualizerBackgroundKind.Image
                    : VisualizerBackgroundKind.Solid;

            this._studioEventsSuppressed = true;
            this._studioBackgroundKind.SelectedItem = kind;
            this._studioEventsSuppressed = false;
            this._studioBackgroundPath.Text = dialog.FileName;
            this.Studio_BackgroundKindChanged(null, EventArgs.Empty);
        }

        private void Studio_UpdateSummary(object? sender, EventArgs e)
        {
            if (this._studioSummary is null || this._studioEventsSuppressed)
            {
                return;
            }

            var config = this.BuildConfigFromUi();
            string background = config.Options.BackgroundKind == VisualizerBackgroundKind.Solid
                ? "solid"
                : $"{config.Options.BackgroundKind}: {Path.GetFileName(config.Options.BackgroundPath ?? "-")}";
            this._studioSummary.Text =
                $"Preset: {config.Preset}  |  Mode: {config.Mode}  |  Shape: {config.Shape}  |  Theme: {config.Theme}\n" +
                $"Background: {background}  |  {config.Options.Steps} steps, glow {config.Options.Glow:0.0}";
        }

        /// <summary>
        /// Single place where all UI values are merged into one normalized config.
        /// Used by Render, Preview and the summary label, so they cannot diverge.
        /// </summary>
        internal VisualizerConfig BuildConfigFromUi()
        {
            var info = this.SelectedPresetInfo;
            var mode = this.comboBox_mode.SelectedItem is VisualizerMode m ? m : info.Mode;
            var shape = this._studioShape.SelectedItem is VisualizerShape s ? s : info.Shape;
            var theme = this._studioTheme.SelectedItem is VisualizerColorTheme t ? t : info.Theme;

            float amp = (float) (this.numericUpDown_amplification.Value / 100.0m);
            var opts = VisualizerCatalog.CreateConfig(info.Preset, mode, shape, theme).Options with
            {
                Amplification = amp
            };

            opts = VisualizerCatalog.ApplyLegacyUiOverrides(
                opts,
                this.button_colorGraph.BackColor,
                this.button_backColor.BackColor,
                (int) this.numericUpDown_thickness.Value,
                (float) this.numericUpDown_threshold.Value);

            var accent = this._studioAccentColor.BackColor;
            opts = opts with
            {
                AccentR = accent.R, AccentG = accent.G, AccentB = accent.B, AccentA = accent.A,
                Glow = (float) this._studioGlow.Value,
                Steps = (int) this._studioSteps.Value,
                Intensity = (float) (this._studioIntensity.Value / 100.0m),
                BackgroundKind = (VisualizerBackgroundKind?) this._studioBackgroundKind.SelectedItem ?? VisualizerBackgroundKind.Solid,
                BackgroundFit = (VisualizerBackgroundFit?) this._studioBackgroundFit.SelectedItem ?? VisualizerBackgroundFit.Cover,
                BackgroundPath = string.IsNullOrWhiteSpace(this._studioBackgroundPath.Text) ? null : this._studioBackgroundPath.Text,
                BackgroundDim = (float) (this._studioDim.Value / 100.0m),
                BackgroundOpacity = (float) (this._studioOpacity.Value / 100.0m),
                BackgroundStartSeconds = (double) this._studioStart.Value,
                BackgroundLoop = this._studioLoop.Checked
            };

            return VisualizerCatalog.CreateConfig(
                info.Preset, mode, shape, theme, optionOverrides: opts);
        }
    }
}
