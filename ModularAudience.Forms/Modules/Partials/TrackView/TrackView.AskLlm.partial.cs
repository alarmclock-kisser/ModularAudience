using System.Globalization;
using System.Text;
using System.Text.Json;
using ModularAudience.Audio;
using ModularAudience.Forms.Helpers;
using ModularAudience.Forms.Modules.Dialogs;
using ModularAudience.Llama;

namespace ModularAudience.Forms.Modules
{
    public partial class TrackView
    {
        private const string AskLlmSystemPrompt =
            "You analyze an audio sample and answer with EXACTLY ONE JSON array and nothing else - no prose, no markdown fences. " +
            "The array describes consecutive segments that together cover the whole audio from start to end. " +
            "Every element has exactly these keys: \"name\" (a short label for the segment) and \"start\" (segment start in seconds, float). " +
            "The last segment always ends at the end of the audio; its duration is implied by the next segment's start. " +
            "Example: [{\"name\":\"syllable-1\",\"start\":0.0},{\"name\":\"syllable-2\",\"start\":0.42},{\"name\":\"tail\",\"start\":1.30}]";

        private readonly record struct AskLlmSegment(string Name, double StartSeconds);

        private async void menuItem_askLlm_Click(object sender, EventArgs e) => await this.AskLlmSliceAudioAsync();

        private async Task AskLlmSliceAudioAsync()
        {
            AudioObj audio = this.OriginalAudio;
            if (audio.Data == null || audio.Data.Length == 0)
            {
                return;
            }

            var settings = AskLlmSettings.Load();
            if (string.IsNullOrWhiteSpace(settings.Url) ||
                string.IsNullOrWhiteSpace(settings.Model))
            {
                using var settingsDialog = new AskLlmSettingsDialog(settings);
                if (settingsDialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                settings = AskLlmSettings.Load();
            }

            if (string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                // Never send a request without a key: it would only fail with HTTP 401.
                LogManager.Log("Ask LLM aborted: no API key is configured.");
                MessageBox.Show(this,
                    "No API key is configured. Please add one in the Ask LLM settings.",
                    "Ask LLM", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                using var settingsDialog = new AskLlmSettingsDialog(settings);
                settingsDialog.ShowDialog(this);
                return;
            }

            bool hasSelection = this.HasValidSelection();
            long totalSamples = audio.Length;
            long regionStart = hasSelection ? audio.SelectionStart : 0L;
            long regionEnd = hasSelection ? Math.Min(audio.SelectionEnd, totalSamples) : totalSamples;
            int channels = Math.Max(1, audio.Channels);
            double sampleRate = Math.Max(1, audio.SampleRate);

            string context = hasSelection
                ? $"selection {FormatTrackSeconds(regionStart / (double)(sampleRate * channels))} - {FormatTrackSeconds(regionEnd / (double)(sampleRate * channels))}"
                : $"full audio, {FormatTrackSeconds(totalSamples / (double)(sampleRate * channels))}";

            string question;
            using (var promptDialog = new AskLlmPromptDialog(context))
            {
                if (promptDialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                question = promptDialog.Question;
            }

            if (string.IsNullOrWhiteSpace(question))
            {
                return;
            }

            bool previousUseWaitCursor = this.UseWaitCursor;
            this.UseWaitCursor = true;
            menuItem_askLlm.Enabled = false;

            try
            {
                await this.StopPlaybackAsync();

                string response;
                try
                {
                    response = await this.RequestAskLlmSegmentsAsync(settings, audio, question, regionStart, regionEnd);
                }
                catch (Exception ex)
                {
                    // Repo rule: LLM failures are logged and shown in a copyable dialog;
                    // the raw LLM response is logged as well.
                    LogManager.Log(ex);
                    WindowMainStaticHelpers.ShowErrorWithCopyButton(this, "Ask LLM failed", ex);
                    return;
                }

                List<AskLlmSegment> segments = ParseAskLlmSegments(response, sampleRate, regionEnd - regionStart);
                if (segments.Count == 0)
                {
                    LogManager.Log($"Ask LLM returned no usable segments. Raw response: {response}");
                    MessageBox.Show(this,
                        "The LLM response could not be parsed into cut timings. See the log for the raw response.",
                        "Ask LLM", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                IReadOnlyList<AudioObj> slices = await this.SliceByAskLlmTimingsAsync(audio, segments, regionStart, regionEnd, channels);
                if (slices.Count == 0)
                {
                    MessageBox.Show(this, "The LLM timings did not produce any slices.", "Ask LLM",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                var slicesView = new AudioCollectionView(slices);
                string baseName = string.IsNullOrWhiteSpace(audio.Name) ? "Audio" : audio.Name.Trim();
                slicesView.Rename($"{baseName}_LLMSplit");
                LogManager.Log($"Ask LLM split '{audio.Name}' into {slices.Count} slices.");
            }
            finally
            {
                this.UseWaitCursor = previousUseWaitCursor;
                menuItem_askLlm.Enabled = true;
            }
        }

        private static string FormatTrackSeconds(double seconds) =>
            TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss\.fff");

        private async Task<string> RequestAskLlmSegmentsAsync(
            AskLlmSettings settings, AudioObj audio, string question, long regionStart, long regionEnd)
        {
            byte[] wavBytes = AskLlmWavHelper.Create(audio, regionStart, regionEnd);
            string base64 = Convert.ToBase64String(wavBytes);

            var payload = new
            {
                model = settings.Model,
                messages = new object[]
                {
                    new { role = "system", content = AskLlmSystemPrompt },
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = question },
                            new
                            {
                                type = "input_audio",
                                input_audio = new { data = base64, format = "wav" }
                            }
                        }
                    }
                },
                temperature = 0.1,
                max_tokens = 4096
            };

            string url = settings.Url.TrimEnd('/') + "/chat/completions";
            LogManager.Log($"Ask LLM: sending {wavBytes.Length} bytes of audio to '{url}' (model '{settings.Model}').");

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            LlamaHttp.SetBearer(request, settings.ApiKey);

            using var httpClient = LlamaHttp.CreateClient(TimeSpan.FromMinutes(5));
            using HttpResponseMessage response = await httpClient.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized &&
                request.Headers.Authorization?.Parameter?.Length > 0)
            {
                // The stored key was sent but rejected - make the cause visible
                // instead of letting a generic 401 confuse the user.
                LogManager.Log("Ask LLM: the configured API key was rejected by the server (HTTP 401).");
                throw new HttpRequestException(
                    "The server rejected the stored API key (HTTP 401). " +
                    "Open the Ask LLM settings and verify the key (it may have been revoked or copied incompletely).");
            }

            if (!response.IsSuccessStatusCode)
            {
                LogManager.Log($"Ask LLM raw response (HTTP {(int)response.StatusCode}): {body}");
                throw new HttpRequestException($"Ask LLM request failed: HTTP {(int)response.StatusCode} {body}");
            }

            // Repo rule: raw LLM responses are logged.
            LogManager.Log($"Ask LLM raw response: {body}");
            using var doc = JsonDocument.Parse(body);
            string? content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            if (string.IsNullOrWhiteSpace(content))
            {
                throw new InvalidOperationException("The LLM returned an empty response.");
            }

            return content.Trim();
        }

        private static List<AskLlmSegment> ParseAskLlmSegments(string response, double sampleRate, long regionSamples)
        {
            // Tolerate prose or markdown fences around the JSON array.
            int arrayStart = response.IndexOf('[');
            int arrayEnd = response.LastIndexOf(']');
            if (arrayStart < 0 || arrayEnd <= arrayStart)
            {
                return [];
            }

            JsonDocument? document = null;
            try
            {
                document = JsonDocument.Parse(response[arrayStart..(arrayEnd + 1)]);
            }
            catch (JsonException)
            {
                return [];
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return [];
                }

                var segments = new List<AskLlmSegment>();
                foreach (JsonElement element in document.RootElement.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object ||
                        !element.TryGetProperty("start", out JsonElement startElement))
                    {
                        continue;
                    }

                    double startSeconds;
                    if (startElement.ValueKind == JsonValueKind.Number)
                    {
                        startSeconds = startElement.GetDouble();
                    }
                    else if (startElement.ValueKind == JsonValueKind.String &&
                             double.TryParse(startElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        startSeconds = parsed;
                    }
                    else
                    {
                        continue;
                    }

                    string name = element.TryGetProperty("name", out JsonElement nameElement) &&
                                  nameElement.ValueKind == JsonValueKind.String
                        ? nameElement.GetString() ?? ""
                        : "";

                    segments.Add(new AskLlmSegment(name, startSeconds));
                }

                if (segments.Count == 0)
                {
                    return [];
                }

                // Sort by start time and drop entries that fall outside the analyzed region.
                double regionEndSeconds = regionSamples / sampleRate;
                return segments
                    .Where(s => s.StartSeconds >= 0 && s.StartSeconds < regionEndSeconds)
                    .OrderBy(s => s.StartSeconds)
                    .ToList();
            }
        }

        /// <summary>
        /// Cuts the analyzed region at the LLM-provided timings into small AudioObjs.
        /// Every segment spans from its start to the next segment's start (or the region end).
        /// </summary>
        private async Task<IReadOnlyList<AudioObj>> SliceByAskLlmTimingsAsync(
            AudioObj audio, List<AskLlmSegment> segments, long regionStart, long regionEnd, int channels)
        {
            double sampleRate = Math.Max(1, audio.SampleRate);
            string baseName = string.IsNullOrWhiteSpace(audio.Name) ? "Audio" : audio.Name.Trim();

            var boundaries = segments.Select(s => regionStart + (long)Math.Round(s.StartSeconds * sampleRate) * channels).ToList();
            var slices = new List<AudioObj>();

            AudioObj working = await audio.CloneAsync();
            try
            {
                for (int i = 0; i < boundaries.Count; i++)
                {
                    long sliceStart = boundaries[i];
                    long sliceEnd = i + 1 < boundaries.Count ? boundaries[i + 1] : regionEnd;
                    if (sliceEnd - sliceStart < channels)
                    {
                        continue;
                    }

                    working.SelectionStart = sliceStart;
                    working.SelectionEnd = sliceEnd;
                    AudioObj? slice = await working.CloneFromSelectionAsync();
                    if (slice == null)
                    {
                        continue;
                    }

                    string name = string.IsNullOrWhiteSpace(segments[i].Name)
                        ? $"{baseName}_Slice{i + 1:D2}"
                        : segments[i].Name.Trim();
                    slice.Rename(name);
                    slice.FilePath = audio.FilePath;
                    slices.Add(slice);
                }
            }
            finally
            {
                try { working.Dispose(); } catch { }
            }

            return slices;
        }
    }
}
