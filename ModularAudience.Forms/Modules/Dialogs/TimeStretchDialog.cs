using System; // <-- Hinzugefügt für Progress<T>
using System.Windows.Forms; // <-- Hinzugefügt für Form, Timer etc;
using ModularAudience.Audio.Processing;
using ModularAudience.Audio.Processors_V1;
using ModularAudience.Audio;
using ModularAudience.Audio.Processors_V2;
using MathNet.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using ModularAudience.Forms.Helpers;
using ModularAudience.Forms.Modules;

namespace ModularAudience.Forms.Modules.Dialogs
{
    public partial class TimeStretchDialog : Form
    {
        internal List<AudioObj> Tracks = [];
        private readonly TrackView? TrackView;
        private bool isProcessing;
        private string[] _pendingFilePaths = [];

        /// <summary>
        /// When true the dialog only collects parameters; clicking Stretch
        /// saves <see cref="ConfirmedSettings"/> and closes without processing any audio.
        /// </summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool IsConfigureMode { get; init; }

        public PlaylistStretchSettings? ConfirmedSettings { get; private set; }

        public bool ConfirmedUsedV2 { get; private set; }
        internal void LimitConfigurationTarget(decimal minimum, decimal maximum)
        {
            this.numericUpDown_targetBpm.Minimum = minimum;
            this.numericUpDown_targetBpm.Maximum = maximum;
        }
        public void SetConfigurationTempo(float sourceBpm, float targetBpm)
        {
            this.numericUpDown_initialBpm.Value = Math.Clamp((decimal)sourceBpm, this.numericUpDown_initialBpm.Minimum, this.numericUpDown_initialBpm.Maximum);
            this.numericUpDown_targetBpm.Value = Math.Clamp((decimal)targetBpm, this.numericUpDown_targetBpm.Minimum, this.numericUpDown_targetBpm.Maximum);
        }
        public static bool Channeled { get; internal set; } = true;

        private CancellationTokenSource? ProcessingCancellationSource = null;
        private System.Windows.Forms.Timer? ProcessingTimer = null;
        private DateTime ProcessingStarted = DateTime.MinValue;
        private bool isUpdatingInitialBpm;
        private decimal previousInitialBpmValue;
        private bool isUpdatingTargetBpm;
        private decimal previousTargetBpmValue;
        private bool isUpdatingStretchFactor;
        private decimal previousStretchFactorValue;


        private const decimal DefaultInitialBpm = 100m;

        // Reuse this dialog for selection-aware effects, without passing a live
        // AudioObj to either in-place legacy stretcher. Existing batch and
        // configure-only constructors/workflows below are unchanged.
        internal TimeStretchDialog(EffectDialogContext context)
        {
            EffectDialogHost.Attach(this, context);
        }

        public TimeStretchDialog(TrackView? trackView = null, IEnumerable<AudioObj>? audios = null, IEnumerable<string>? filePaths = null)
        {
            this.InitializeComponent();
            this.previousInitialBpmValue = this.numericUpDown_initialBpm.Value;
            this.previousTargetBpmValue = this.numericUpDown_targetBpm.Value;
            this.previousStretchFactorValue = this.numericUpDown_stretchFactor.Value;
            if (audios?.Any() == true)
            {
                this.Tracks = audios.ToList();
                if (audios.Count() == 1)
                {
                    this.Text = $"Time Stretch - {this.Tracks.First().Name}";
                }
                else
                {
                    float? minBpm = this.Tracks.Min(t => t.Bpm > 0 ? t.Bpm : t.ScannedBpm > 30 ? t.ScannedBpm : null);
                    float? maxBpm = this.Tracks.Max(t => t.Bpm > 0 ? t.Bpm : t.ScannedBpm > 30 ? t.ScannedBpm : null);
                    this.Text = $"Time Stretch <{this.Tracks.Count}> Tracks [{minBpm?.ToString("0.#") ?? "?"} - {maxBpm?.ToString("0.#") ?? "?"} BPM]";
                }
            }
            else if (trackView != null)
            {
                this.TrackView = trackView;
                this.Tracks = [trackView.OriginalAudio];
                this.Text = $"Time Stretch - {this.Tracks.First().Name}";
            }
            else if (filePaths?.Any() == true)
            {
                this._pendingFilePaths = filePaths.ToArray();
            }
            else
            {
                // Close if no valid input
                this.Tracks = [];
                this.Close();
            }

            this.StartPosition = FormStartPosition.Manual;
            this.Location = WindowsScreenHelper.GetCornerPosition(this, false, false, WindowMain.CurrentScreenId);

            this.numericUpDown_chunkSize.Tag = (int)this.numericUpDown_chunkSize.Value;
            this.PopulateStretchMethods();
            decimal workingBpm = Math.Clamp(
                (decimal)WorkingBpmResolver.GetWorkingBpm(this.Tracks),
                this.numericUpDown_initialBpm.Minimum,
                this.numericUpDown_initialBpm.Maximum);
            this.numericUpDown_initialBpm.Value = this.Tracks.Count != 0 ? this.GetSafeInitialBpm(this.Tracks.First()) : workingBpm;
            this.numericUpDown_threads.Minimum = 1;
            this.numericUpDown_threads.Maximum = Math.Max(Environment.ProcessorCount, 1);
            this.numericUpDown_threads.Value = Math.Max(Environment.ProcessorCount / 2, 1);
            this.numericUpDown_targetBpm.Value = Math.Clamp(workingBpm, this.numericUpDown_targetBpm.Minimum, this.numericUpDown_targetBpm.Maximum);

            this.Load += this.TimeStretchDialog_Load;
            this.FormClosing += this.TimeStretchDialog_FormClosing;
        }


        private async void TimeStretchDialog_Load(object? sender, EventArgs e)
        {
            if (this._pendingFilePaths?.Any() == true)
            {
                // UI bleibt responsiv, der User kann den Dialog sogar schon verschieben!
                Dictionary<string, float> fileBpms = await Task.Run(() => AudioObj.ReadFilesBpmTags(this._pendingFilePaths.With(AudioFileProperties.Duration, value => (TimeSpan)value > TimeSpan.FromSeconds(0.5)).ToArray()));

                // Zurück auf dem UI-Thread: Text updaten
                this.Text = $"Time Stretch <{fileBpms.Count}> Audios [{fileBpms.Values.Min():0.#} - {fileBpms.Values.Max():0.#} BPM]";
            }
        }

        private void numericUpDown_chunkSize_ValueChanged(object sender, EventArgs e)
        {
            int prev = this.numericUpDown_chunkSize.Tag is int val ? val : 128;
            int curr = (int)this.numericUpDown_chunkSize.Value;

            if (curr > prev)
            {
                this.numericUpDown_chunkSize.Value = Math.Clamp(prev * 2, this.numericUpDown_chunkSize.Minimum, this.numericUpDown_chunkSize.Maximum);
            }
            else
            {
                this.numericUpDown_chunkSize.Value = Math.Clamp(prev / 2, this.numericUpDown_chunkSize.Minimum, this.numericUpDown_chunkSize.Maximum);
            }

            this.numericUpDown_chunkSize.Tag = (int)this.numericUpDown_chunkSize.Value;
        }

        private void numericUpDown_initialBpm_ValueChanged(object? sender, EventArgs e)
        {
            if (this.isUpdatingInitialBpm)
            {
                return;
            }

            decimal currentValue = this.numericUpDown_initialBpm.Value;

            // If ctrl down, double / halve the initial BPM
            if (ModifierKeys.HasFlag(Keys.Control) && currentValue != this.previousInitialBpmValue)
            {
                decimal adjustedValue = currentValue;

                if (currentValue > this.previousInitialBpmValue)
                {
                    adjustedValue = Math.Min(this.previousInitialBpmValue * 2, this.numericUpDown_initialBpm.Maximum);
                }
                else if (currentValue < this.previousInitialBpmValue)
                {
                    adjustedValue = Math.Max(this.previousInitialBpmValue / 2, this.numericUpDown_initialBpm.Minimum);
                }

                if (adjustedValue != currentValue)
                {
                    this.isUpdatingInitialBpm = true;
                    try
                    {
                        this.numericUpDown_initialBpm.Value = adjustedValue;
                        currentValue = adjustedValue;
                    }
                    finally
                    {
                        this.isUpdatingInitialBpm = false;
                    }
                }
            }

            double factor = (double)currentValue / (double)this.numericUpDown_targetBpm.Value;
            this.SetStretchFactorFromBpm(factor);
            this.previousInitialBpmValue = this.numericUpDown_initialBpm.Value;
        }

        private void numericUpDown_targetBpm_ValueChanged(object sender, EventArgs e)
        {
            if (this.isUpdatingTargetBpm)
            {
                return;
            }

            decimal currentValue = this.numericUpDown_targetBpm.Value;

            // If ctrl down, double / halve the target BPM
            if (ModifierKeys.HasFlag(Keys.Control) && currentValue != this.previousTargetBpmValue)
            {
                decimal adjustedValue = currentValue;

                if (currentValue > this.previousTargetBpmValue)
                {
                    adjustedValue = Math.Min(this.previousTargetBpmValue * 2, this.numericUpDown_targetBpm.Maximum);
                }
                else if (currentValue < this.previousTargetBpmValue)
                {
                    adjustedValue = Math.Max(this.previousTargetBpmValue / 2, this.numericUpDown_targetBpm.Minimum);
                }

                if (adjustedValue != currentValue)
                {
                    this.isUpdatingTargetBpm = true;
                    try
                    {
                        this.numericUpDown_targetBpm.Value = adjustedValue;
                        currentValue = adjustedValue;
                    }
                    finally
                    {
                        this.isUpdatingTargetBpm = false;
                    }
                }
            }

            double factor = (double)this.numericUpDown_initialBpm.Value / (double)currentValue;
            this.SetStretchFactorFromBpm(factor);
            this.previousTargetBpmValue = this.numericUpDown_targetBpm.Value;
        }

        private void numericUpDown_stretchFactor_ValueChanged(object sender, EventArgs e)
        {
            if (this.isUpdatingStretchFactor)
            {
                return;
            }

            decimal currentValue = this.numericUpDown_stretchFactor.Value;
            if (ModifierKeys.HasFlag(Keys.Control) && currentValue != this.previousStretchFactorValue)
            {
                decimal adjustedValue = currentValue > this.previousStretchFactorValue
                    ? Math.Min(this.previousStretchFactorValue * 2, this.numericUpDown_stretchFactor.Maximum)
                    : Math.Max(this.previousStretchFactorValue / 2, this.numericUpDown_stretchFactor.Minimum);

                if (adjustedValue != currentValue)
                {
                    this.isUpdatingStretchFactor = true;
                    try
                    {
                        this.numericUpDown_stretchFactor.Value = adjustedValue;
                        currentValue = adjustedValue;
                    }
                    finally
                    {
                        this.isUpdatingStretchFactor = false;
                    }
                }
            }

            double targetBpm = (double)this.numericUpDown_initialBpm.Value / (double)currentValue;
            this.isUpdatingTargetBpm = true;
            try
            {
                this.numericUpDown_targetBpm.Value = Math.Clamp((decimal)targetBpm, this.numericUpDown_targetBpm.Minimum, this.numericUpDown_targetBpm.Maximum);
            }
            finally
            {
                this.isUpdatingTargetBpm = false;
            }

            this.previousStretchFactorValue = this.numericUpDown_stretchFactor.Value;
            this.previousTargetBpmValue = this.numericUpDown_targetBpm.Value;
        }

        private void SetStretchFactorFromBpm(double factor)
        {
            this.isUpdatingStretchFactor = true;
            try
            {
                this.numericUpDown_stretchFactor.Value = Math.Clamp(
                    (decimal)factor,
                    this.numericUpDown_stretchFactor.Minimum,
                    this.numericUpDown_stretchFactor.Maximum);
            }
            finally
            {
                this.isUpdatingStretchFactor = false;
            }

            this.previousStretchFactorValue = this.numericUpDown_stretchFactor.Value;
        }

        private async void button_stretch_Click(object sender, EventArgs e)
        {
            if (this.IsConfigureMode)
            {
                this.SaveConfirmedSettings(useV2: this.SelectedStretchMethod?.IsV2 ?? false);
                this.DialogResult = DialogResult.OK;
                this.Close();
                return;
            }

            if (this.isProcessing)
            {
                // While processing, the Stretch button acts as Cancel
                try
                {
                    if (this.ProcessingCancellationSource != null && !this.ProcessingCancellationSource.IsCancellationRequested)
                    {
                        this.ProcessingCancellationSource.Cancel();
                    }
                }
                catch { }
                return;
            }

            StretchMethodOption? method = this.SelectedStretchMethod;
            if (method == null)
            {
                ModularAudience.Forms.Helpers.WindowMainStaticHelpers.ShowErrorWithCopyButton(
                    this, "Time Stretch Error", new InvalidOperationException("No time-stretch method selected."));
                return;
            }

            bool singleMode = this.Tracks.Count == 1 && this.TrackView != null;

            this.ProcessingCancellationSource = new CancellationTokenSource();
            this.ProcessingStarted = DateTime.Now;
            bool closeAfterSuccess = false;
            this.progressBar_stretching.Value = this.progressBar_stretching.Minimum;
            this.SetProcessingState(true);
            this.button_stretch.Text = "Cancel";

            try
            {
                this.ProcessingTimer = new System.Windows.Forms.Timer { Interval = 250 };
                this.ProcessingTimer.Tick += (s, ev) =>
                {
                    if (!this.isProcessing)
                    {
                        this.ProcessingTimer?.Stop();
                    }

                    TimeSpan elapsed = DateTime.Now - this.ProcessingStarted;
                    try { this.label_processingTime.Text = elapsed.ToString("mm\\:ss"); } catch { }
                };
                this.ProcessingTimer.Start();

                var rawProgress = new Progress<double>(percent =>
                {
                    int scaled = (int)Math.Round(percent * this.progressBar_stretching.Maximum);
                    this.progressBar_stretching.Value = Math.Clamp(scaled, this.progressBar_stretching.Minimum, this.progressBar_stretching.Maximum);
                });

                int total = this.Tracks.Count;
                int index = 0;
                void ReportComposite(double local)
                {
                    double baseStart = (double)index / Math.Max(1, total);
                    double baseEnd = (double)(index + 1) / Math.Max(1, total);
                    double mapped = baseStart + (baseEnd - baseStart) * Math.Clamp(local, 0.0, 1.0);
                    ((IProgress<double>)rawProgress).Report(mapped);
                }

                var perTrackProgress = new Progress<double>(p => ReportComposite(p));

                if (singleMode)
                {
                    await this.TrackView!.OriginalAudio.CreateUndoStepAsync();
                }
                else
                {
                    this.Text = $"Time Stretch - {total} Tracks (Processing...)";
                }

                var results = new List<AudioObj>(total);
                foreach (AudioObj track in this.Tracks)
                {
                    if (!singleMode)
                    {
                        this.Text = $"Time Stretch - {total} Tracks (Processing {index + 1}/{total})";
                        if (!this.checkBox_fixed.Checked)
                        {
                            decimal initialBpm = await this.GetInitialBpmForStretchAsync(track, scanIfMissing: total > 1);
                            this.numericUpDown_initialBpm.Value = initialBpm;
                        }
                    }

                    float originalPeak = await track.GetPeakAmplitudeAsync((int)this.numericUpDown_threads.Value);
                    AudioObj stretched = await InvokeStretchMethodAsync(
                        method, track, singleMode, perTrackProgress, this.ProcessingCancellationSource.Token);

                    if (this.checkBox_trim.Checked)
                    {
                        // Trim silence after stretching
                        await BeatGridFinder.TrimSilenceAsync(stretched);
                    }

                    if (originalPeak > 0f)
                    {
                        await stretched.NormalizeAsync(originalPeak, (int)this.numericUpDown_threads.Value);
                    }

                    results.Add(stretched);
                    index++;
                }

                if (singleMode)
                {
                    AudioObj result = results.First();
                    bool resumePlaybackAfterReplace = this.TrackView!.OriginalAudio.PlayerPlaying;
                    double stretchFactor = (double)this.numericUpDown_stretchFactor.Value;
                    await this.TrackView.ApplyStretchedAudioAsync(result, stretchFactor, resumePlaybackAfterReplace);
                }

                this.Tracks = results;
                this.progressBar_stretching.Value = this.progressBar_stretching.Maximum;
                closeAfterSuccess = true;
                this.SetProcessingState(false);
                this.DialogResult = DialogResult.OK;
                this.Close();
            }
            catch (OperationCanceledException)
            {
                // User cancelled - reset progress and UI
                this.progressBar_stretching.Value = this.progressBar_stretching.Minimum;
            }
            catch (Exception ex)
            {
                ModularAudience.Forms.Helpers.WindowMainStaticHelpers.ShowErrorWithCopyButton(this, "Time Stretch Error", ex);
                this.progressBar_stretching.Value = this.progressBar_stretching.Minimum;
            }
            finally
            {
                try { this.ProcessingTimer?.Stop(); } catch { }
                try { this.ProcessingTimer?.Dispose(); } catch { }
                this.ProcessingTimer = null;

                try { this.ProcessingCancellationSource?.Dispose(); } catch { }
                this.ProcessingCancellationSource = null;

                this.button_stretch.Text = "Stretch";

                if (!closeAfterSuccess && !this.IsDisposed)
                {
                    this.SetProcessingState(false);
                }
            }
        }

        /// <summary>A discovered static timestretch method candidate shown in the method combo box.</summary>
        private sealed record StretchMethodOption(string Display, MethodInfo Method)
        {
            /// <summary>True when the confirmed-settings/playlist flow should use the V2 code path.</summary>
            public bool IsV2 => Method.DeclaringType == typeof(TimeStretcher_V2);

            public override string ToString() => Display;
        }

        private static readonly MethodInfo DefaultStretchMethod =
            typeof(TimeStretcher).GetMethod(nameof(TimeStretcher.TimeStretchAllThreadsAsync))!;

        private StretchMethodOption? SelectedStretchMethod =>
            this.comboBox_stretchMethod.SelectedItem as StretchMethodOption;

        private void PopulateStretchMethods()
        {
            this.comboBox_stretchMethod.Items.Clear();
            foreach (StretchMethodOption option in DiscoverStretchMethods())
            {
                this.comboBox_stretchMethod.Items.Add(option);
            }

            if (this.comboBox_stretchMethod.Items.Count > 0)
            {
                this.comboBox_stretchMethod.SelectedIndex = 0;
            }
        }

        // Finds all static timestretch-shaped methods in the Audio assembly and lists them in
        // the method combo box. The method behind the classic Stretch button
        // (TimeStretcher.TimeStretchAllThreadsAsync) is always the first/default entry.
        private static List<StretchMethodOption> DiscoverStretchMethods()
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            var options = new List<StretchMethodOption>();

            Type[] types;
            try
            {
                types = typeof(AudioObj).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).ToArray()!;
            }

            foreach (Type type in types)
            {
                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(flags);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (MethodInfo method in methods)
                {
                    if (IsStretchMethodCandidate(method))
                    {
                        options.Add(new StretchMethodOption(type.Name + "." + method.Name, method));
                    }
                }
            }

            return options
                .OrderByDescending(o => o.Method == DefaultStretchMethod)
                .ThenBy(o => o.Display, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Minimum timestretch shape: static, first parameter AudioObj, a double parameter named
        // like a stretch factor, and a Task (or Task<AudioObj>) return type.
        private static bool IsStretchMethodCandidate(MethodInfo method)
        {
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length < 2 || parameters[0].ParameterType != typeof(AudioObj))
            {
                return false;
            }

            bool hasFactorParameter = parameters.Any(p =>
                (Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType) == typeof(double)
                && (p.Name ?? string.Empty).Contains("factor", StringComparison.OrdinalIgnoreCase));
            if (!hasFactorParameter)
            {
                return false;
            }

            Type returnType = method.ReturnType;
            if (returnType != typeof(Task) && !(returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>)))
            {
                return false;
            }

            // Every required parameter must be mappable from the dialog, otherwise the method is
            // a helper (e.g. chunk aggregation) rather than a standalone timestretch operation.
            foreach (ParameterInfo parameter in parameters)
            {
                if (!parameter.HasDefaultValue && !MatchesStretchParameterShape(parameter))
                {
                    return false;
                }
            }

            return (method.DeclaringType?.Name ?? string.Empty).Contains("stretch", StringComparison.OrdinalIgnoreCase)
                || method.Name.Contains("stretch", StringComparison.OrdinalIgnoreCase);
        }

        // Type/name shape test used to decide whether a parameter can be fed from the dialog.
        private static bool MatchesStretchParameterShape(ParameterInfo parameter)
        {
            Type parameterType = parameter.ParameterType;
            Type coreType = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
            string name = (parameter.Name ?? string.Empty).ToLowerInvariant();

            if (parameterType == typeof(AudioObj))
            {
                return true;
            }

            if (coreType == typeof(double) && name.Contains("factor"))
            {
                return true;
            }

            if (coreType == typeof(int) && name.Contains("chunk"))
            {
                return true;
            }

            if (coreType == typeof(float) && name.Contains("overlap"))
            {
                return true;
            }

            if (coreType == typeof(int) && (name.Contains("worker") || name.Contains("thread")))
            {
                return true;
            }

            if (coreType == typeof(bool) && (name.Contains("channeled") || name.Contains("offload") || name == "keepdata"))
            {
                return true;
            }

            if (coreType == typeof(float) && name == "normalize")
            {
                return true;
            }

            if (parameterType == typeof(IProgress<double>))
            {
                return true;
            }

            if (parameterType == typeof(CancellationToken) || parameterType == typeof(CancellationToken?))
            {
                return true;
            }

            // V4-style settings records such as TimeStretchParams
            return parameterType.IsClass
                && !parameterType.IsAbstract
                && parameterType.GetConstructor(Type.EmptyTypes) != null
                && (parameterType.GetProperty("ChunkSize") != null || parameterType.GetProperty("Overlap") != null);
        }

        private async Task<AudioObj> InvokeStretchMethodAsync(StretchMethodOption option, AudioObj track, bool singleMode, IProgress<double> progress, CancellationToken ct)
        {
            object?[] args = BuildStretchArguments(option.Method, track, singleMode, progress, ct);

            Task? task;
            try
            {
                task = option.Method.Invoke(null, args) as Task;
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }

            if (task == null)
            {
                throw new InvalidOperationException($"Time-stretch method '{option.Display}' did not return a Task.");
            }

            await task;

            // Methods returning Task<AudioObj> produce a stretched copy; void-style Tasks stretch in place.
            if (option.Method.ReturnType.IsGenericType)
            {
                object? result = option.Method.ReturnType.GetProperty("Result")?.GetValue(task);
                if (result is AudioObj stretched)
                {
                    return stretched;
                }
            }

            return track;
        }

        private object?[] BuildStretchArguments(MethodInfo method, AudioObj track, bool singleMode, IProgress<double> progress, CancellationToken ct)
        {
            var values = new List<object?>();
            foreach (ParameterInfo parameter in method.GetParameters())
            {
                if (TryResolveStretchArgument(parameter, track, singleMode, progress, ct, out object? value))
                {
                    values.Add(value);
                }
                else if (parameter.HasDefaultValue)
                {
                    break; // remaining optional parameters keep their declared defaults
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Parameter '{parameter.Name}' of '{method.DeclaringType?.Name}.{method.Name}' has no matching dialog value.");
                }
            }

            return values.ToArray();
        }

        // Maps dialog controls onto method parameters by type/name: chunk size, overlap,
        // workers/threads, channeled, offload, keepData, normalize, progress and cancellation.
        private bool TryResolveStretchArgument(ParameterInfo parameter, AudioObj track, bool singleMode, IProgress<double> progress, CancellationToken ct, out object? value)
        {
            Type parameterType = parameter.ParameterType;
            Type coreType = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
            string name = (parameter.Name ?? string.Empty).ToLowerInvariant();

            if (parameterType == typeof(AudioObj))
            {
                value = track;
                return true;
            }

            if (coreType == typeof(double) && name.Contains("factor"))
            {
                value = (double)this.numericUpDown_stretchFactor.Value;
                return true;
            }

            if (coreType == typeof(int) && name.Contains("chunk"))
            {
                bool auto = this.checkBox_autoChunking.Checked;
                value = Nullable.GetUnderlyingType(parameterType) != null && auto ? null : (int)this.numericUpDown_chunkSize.Value;
                return true;
            }

            if (coreType == typeof(float) && name.Contains("overlap"))
            {
                bool auto = this.checkBox_autoChunking.Checked;
                value = Nullable.GetUnderlyingType(parameterType) != null && auto ? null : (float)this.numericUpDown_overlap.Value;
                return true;
            }

            if (coreType == typeof(int) && (name.Contains("worker") || name.Contains("thread")))
            {
                value = (int)this.numericUpDown_threads.Value;
                return true;
            }

            if (coreType == typeof(bool) && name.Contains("channeled"))
            {
                value = this.checkBox_channeled.Checked;
                return true;
            }

            if (coreType == typeof(bool) && name.Contains("offload"))
            {
                value = this.checkBox_offload.Checked;
                return true;
            }

            if (coreType == typeof(bool) && name == "keepdata")
            {
                value = false;
                return true;
            }

            if (coreType == typeof(float) && name == "normalize")
            {
                value = singleMode ? 0.0f : 1.0f;
                return true;
            }

            if (parameterType == typeof(IProgress<double>))
            {
                value = progress;
                return true;
            }

            if (parameterType == typeof(CancellationToken) || parameterType == typeof(CancellationToken?))
            {
                value = ct;
                return true;
            }

            if (TryCreateTimeStretchParams(parameterType, out value))
            {
                return true;
            }

            value = null;
            return false;
        }

        // Supports V4-style settings records (e.g. AudioTimeStretcher.TimeStretchParams) by
        // mapping dialog values onto the properties that actually exist on the record.
        private bool TryCreateTimeStretchParams(Type type, out object? value)
        {
            value = null;
            if (!type.IsClass || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) == null)
            {
                return false;
            }

            if (type.GetProperty("ChunkSize") == null && type.GetProperty("Overlap") == null)
            {
                return false;
            }

            object instance = Activator.CreateInstance(type)!;
            if (!this.checkBox_autoChunking.Checked)
            {
                SetPropertyValue(type, instance, "ChunkSize", (int)this.numericUpDown_chunkSize.Value);
                SetPropertyValue(type, instance, "Overlap", (float)this.numericUpDown_overlap.Value);
            }

            SetPropertyValue(type, instance, "Channeled", this.checkBox_channeled.Checked);
            SetPropertyValue(type, instance, "MaxWorkers", (int)this.numericUpDown_threads.Value);
            value = instance;
            return true;
        }

        private static void SetPropertyValue(Type type, object instance, string propertyName, object value)
        {
            PropertyInfo? property = type.GetProperty(propertyName);
            if (property?.CanWrite == true && property.PropertyType == value.GetType())
            {
                property.SetValue(instance, value);
            }
        }
        private void button_cancel_Click(object sender, EventArgs e)
        {
            if (this.isProcessing)
            {
                return;
            }

            this.Close();
        }

        private void SetProcessingState(bool processing)
        {
            this.isProcessing = processing;
            // button_stretch stays enabled: while processing it acts as Cancel
            this.button_cancel.Enabled = !processing;
            this.comboBox_stretchMethod.Enabled = !processing;
            this.numericUpDown_chunkSize.Enabled = !processing;
            this.numericUpDown_overlap.Enabled = !processing;
            this.numericUpDown_initialBpm.Enabled = !processing;
            this.numericUpDown_targetBpm.Enabled = !processing;
            this.numericUpDown_stretchFactor.Enabled = !processing;
            // this.UseWaitCursor = processing;
        }

        private void TimeStretchDialog_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (this.isProcessing)
            {
                e.Cancel = true;
                return;
            }

            try
            {
                this.ProcessingCancellationSource?.Cancel();
            }
            catch { }
        }

        private void SaveConfirmedSettings(bool useV2)
        {
            this.ConfirmedUsedV2 = useV2;
            this.ConfirmedSettings = new PlaylistStretchSettings(
                TargetBpm: (float)this.numericUpDown_targetBpm.Value,
                StretchFactor: (float)this.numericUpDown_stretchFactor.Value,
                ChunkSize: (int)this.numericUpDown_chunkSize.Value,
                Overlap: (float)this.numericUpDown_overlap.Value,
                Threads: (int)this.numericUpDown_threads.Value,
                UseV2: useV2,
                AutoChunking: this.checkBox_autoChunking.Checked,
                Offload: this.checkBox_offload.Checked,
                Channeled: this.checkBox_channeled.Checked,
                Trim: this.checkBox_trim.Checked,
                Fixed: this.checkBox_fixed.Checked
            );
        }

        private void checkBox_autoChunking_CheckedChanged(object sender, EventArgs e)
        {
            this.numericUpDown_chunkSize.Enabled = !this.checkBox_autoChunking.Checked;
            this.numericUpDown_overlap.Enabled = !this.checkBox_autoChunking.Checked;
        }

        private decimal GetSafeInitialBpm(AudioObj track)
        {
            decimal bpm = float.IsFinite(track.Bpm) && track.Bpm > 0
                ? (decimal)track.Bpm
                : float.IsFinite(track.ScannedBpm) && track.ScannedBpm > 0
                    ? (decimal)track.ScannedBpm
                    : DefaultInitialBpm;

            return Math.Clamp(bpm, this.numericUpDown_initialBpm.Minimum, this.numericUpDown_initialBpm.Maximum);
        }

        private async Task<decimal> GetInitialBpmForStretchAsync(AudioObj track, bool scanIfMissing)
        {
            float bpm = float.IsFinite(track.Bpm) && track.Bpm > 0
                ? track.Bpm
                : float.IsFinite(track.ScannedBpm) && track.ScannedBpm > 0
                    ? track.ScannedBpm
                    : 0f;

            if (bpm <= 0f && scanIfMissing)
            {
                double scannedBpm = await BeatScanner.ScanBpmAsync(track, minBpm: 5, maxBpm: 420);
                if (double.IsFinite(scannedBpm) && scannedBpm > 0.0)
                {
                    bpm = (float)scannedBpm;
                    track.ScannedBpm = bpm;
                }
            }

            decimal initialBpm = bpm > 0f ? (decimal)bpm : DefaultInitialBpm;
            return Math.Clamp(initialBpm, this.numericUpDown_initialBpm.Minimum, this.numericUpDown_initialBpm.Maximum);
        }

        private void checkBox_channeled_CheckedChanged(object sender, EventArgs e)
        {
            Channeled = this.checkBox_channeled.Checked;
        }
    }
}
