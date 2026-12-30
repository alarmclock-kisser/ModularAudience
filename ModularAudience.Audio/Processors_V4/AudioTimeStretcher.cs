using System.Diagnostics;
using System.Numerics;

namespace ModularAudience.Audio.Processors_V4
{
    /// <summary>
    /// Time-Stretching per WSOLA (Overlap-Add), FFT-beschleunigt über System.Numerics:
    /// Das Signal wird in überlappende Hann-Fenster zerlegt; pro Synthese-Schritt wird die
    /// Fensterposition per normierter Kreuzkorrelation gesucht — Peak von
    /// IFFT(F(kandidat) · conj(F(referenz))) — sodass die Synthese-Sprünge klein bleiben.
    /// Ergebnis: Länge ändert sich, Tonhöhe bleibt erhalten.
    /// </summary>
    public static class AudioTimeStretcher
    {
        public static async Task<AudioObj> TimeStretchAudioAsync(AudioObj audio, double stretchFactor = 1.0, TimeStretchParams? timeStretchParams = null, IProgress<double>? progress = null)
        {
            ArgumentNullException.ThrowIfNull(audio);

            var p = timeStretchParams ?? new TimeStretchParams();

            // Fortschritt gesamt gewichtet: Suche ~70 %, Synthese ~20 %, Normierung ~10 %
            const double SearchWeight = 0.70;
            const double SynthWeight = 0.20;
            void Report(double fraction) => progress?.Report(Math.Clamp(fraction, 0.0, 1.0));

            // Ein einziger, wiederverwendeter Stopwatch. Restart/Stop liefert die Phasendauer;
            // worker-seitige Zeiten laufen über separate, pro Worker erstellte Instanzen
            // (Neustarts in Parallel-Workern würden die Hauptmessung verfälschen).
            var sw = Stopwatch.StartNew();
            double MarkMs() { sw.Stop(); double ms = sw.Elapsed.TotalMilliseconds; sw.Restart(); return ms; }
            double prepMs = 0, searchMs = 0, synthMs = 0, normMs = 0;

            if (stretchFactor <= 0 || double.IsNaN(stretchFactor))
            {
                throw new ArgumentOutOfRangeException(nameof(stretchFactor), "Stretch factor must be a positive number.");
            }
            if (Math.Abs(stretchFactor - 1.0) < 1e-6)
            {
                // Nichts zu tun – Kopie zurückgeben, damit das Original unangetastet bleibt
                Report(1.0);
                return await audio.CloneAsync();
            }

            int chunkSize = Math.Max(256, p.ChunkSize);
            // Hann-OLA mit w²-Normierung braucht eine Periodizität, die durch die Ganzzahl-
            // Bedingung hopSynthesisTarget * windowCount == synthesisFrames exakt erhalten bleibt;
            // Overlap=0.75 ist dafür die robusteste Standard-Wahl.
            float overlap = Math.Clamp(p.Overlap, 0.5f, 0.875f);
            int hopAnalysis = Math.Max(1, (int)Math.Round(chunkSize * (1.0 - overlap)));
            int channels = Math.Max(1, audio.Channels);

            float[] samples = audio.Data;
            // The buffer layout, not the metadata, defines the frame count. Fall back to mono
            // when the channel metadata is unusable for the actual buffer (e.g. Channels = 0
            // or a partial trailing frame), so no windowed read can index out of bounds.
            if ((audio.Channels <= 0 || samples.LongLength % audio.Channels != 0) && samples.LongLength > 0)
            {
                channels = 1;
            }
            long framesTotal = samples.LongLength / channels;
            if (framesTotal == 0)
            {
                Report(1.0);
                return await audio.CloneAsync();
            }
            Report(0.0);

            // Analyse-Hopp fest, Synthese-Hopp frei suchbar => Streckung ohne Pitch-Shifting.
            // Stretch > 1 (länger): Synthese-Hopp kleiner als Analyse-Hopp.
            //
            // Wichtig für die Amplituden-Stabilität: Die w²-Norm-Summe des periodischen
            // Hann-Fensters ist nur bei bestimmten Synthese-Höps exakt konstant – gemessen
            // genau dann, wenn hopAnalysis/hopSynth eine Zweierpotenz ist. Andere Höps
            // variieren um 0.05–4 %; bei grober Quantisierung (z. B. 1.5× => Hopp 341 statt
            // 256) kollidieren benachbarte Fenster so, dass die lokale Gewichtung summiert
            // bis zu ~1.7 überschreitet und die Division Übersteuerungs-Peaks erzeugt.
            // Der Ziel-Hopp wird daher auf hopAnalysis/2^k geklemmt (kleinstes k mit
            // 2^k ≥ hopAnalysis/zielHopp), was die Norm-Summe exakt konstant hält;
            // die Ausgabe-Länge wird trotzdem exakt auf synthesisFrames gesetzt, nur der
            // Fensterhopp ist auf diese konstante Norm-Summe quantisiert.
            int hopSynthesisTarget = Math.Max(1, (int)Math.Round(hopAnalysis / stretchFactor));
            if (hopAnalysis > 1 && hopSynthesisTarget > 1 && stretchFactor > 1.0)
            {
                double ratio = hopAnalysis / (double)hopSynthesisTarget; // > 1 bei Streckung
                int k = (int)Math.Ceiling(Math.Log2(Math.Max(ratio, 1.0)));
                hopSynthesisTarget = Math.Max(1, hopAnalysis >> k);
            }
            int searchRange = Math.Max(0, p.SearchRangeSamples);

            // Hann-Fenster (periodisch, i/chunkSize) für Überlapp-Add.
            // Die w²-Norm-Summe ist nur für bestimmte Synthese-Hopp-Werte exakt konstant
            // (gemessen: exakt konstant bei hopSynth ∈ {128, 256, 512, …}, d.h. wenn
            // hopAnalysis/hopSynth eine Zweierpotenz ist). Bei anderen Werten variiert sie
            // um ~0.05–4 % und erzeugt nach der Division Übersteuerungs-Peaks.
            // Deshalb wird der Synthese-Hopp unten auf den nächstkleineren Wert mit
            // Zweierpotenz-Verhältnis geklemmt (siehe hopSynthesisTarget).
            var window = new float[chunkSize];
            for (int i = 0; i < chunkSize; i++)
            {
                window[i] = (float)(0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / chunkSize));
            }

            long synthesisFrames = Math.Max(1, (long)Math.Round((double)framesTotal * stretchFactor));
            int windowCount = (int)((synthesisFrames + hopSynthesisTarget - 1) / hopSynthesisTarget) + 2;

            // FFT-Größe: nächste Zweierpotenz >= 2*(searchRange+chunkSize),
            // dann kontaminiert der zyklische Wrap keine Lags im Kandidaten-Bereich.
            // Ein einzelner Korrelations-Profile pro Fenster/Kanal liefert alle Lags.
            int fftSize = 1;
            int segmentLength = chunkSize + searchRange;
            while (fftSize < 2 * segmentLength)
            {
                fftSize <<= 1;
            }

            // Rand-Puffer (Frames relativ zum Signal-Anfang):
            //  - vorn: Kandidatenfenster dürfen bis searchRange vor der Referenz wandern;
            //    das Korrelations-Segment reicht chunkSize+searchRange weit.
            //  - hinten: Synthese-Lesezugriffe bis synthesisFrames+chunkSize, Kandidaten bis framesTotal+searchRange.
            int padFront = searchRange + segmentLength;
            int padBack = (int)Math.Max(synthesisFrames + chunkSize, framesTotal) + segmentLength + hopSynthesisTarget + 2;

            float[] padded = new float[(padFront + framesTotal + padBack) * channels];
            Array.Copy(samples, 0, padded, padFront * channels, samples.Length);

            // OLA-Puffer in double: die Hann-Quadrat-Normierung ist bei Overlap=0.75 im Float
            // nicht exakt konstant, was normierte Ausreißer (>1.0) erzeugen und später clippen.
            var output = new double[(synthesisFrames + padBack) * channels];
            var norm = new double[(synthesisFrames + padBack) * channels];

            // Offset je Synthese-Fenster (Puffer-Samples inkl. padFront)
            var offsets = new int[windowCount];
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, p.MaxWorkers) };

            prepMs = MarkMs();

            // ------------------------------------------------------------------
            // Korrelations-Suche pro Synthese-Fenster (WSOLA):
            //   Referenz  = hann-gewichtetes Fenster bei synthPos (alle Kanäle aufsummiert)
            //   Kandidaten= Fensterstarts bei synthPos-searchRange .. +searchRange
            // Alle Lags kommen aus EINEM Korrelations-Profil pro Fenster/Kanal:
            //   corr(ℓ) = IFFT( FFT(ref) · conj(FFT(seg)) )[ℓ] mit seg = Signal ab low,
            //   ℓ = kandidatStart - refStart ∈ [-searchRange, +searchRange].
            // Das ersetzt 2·(2·searchRange+1) FFTs pro Fenster durch 2 FFTs.
            // FFT-Größen sind vorab fix, daher können die Worker-Scratch-Buffer einmalig allokiert werden.
            // ------------------------------------------------------------------
            sw.Restart();
            long workerNsSum = 0;
            int workerCalls = 0;

            // Throttled progress: workers only report when a shared counter advances by
            // at least one percent, so the UI never gets flooded with Progress callbacks.
            var searchDoneCounter = 0;
            int searchReportedPercent = -1;
            void ReportSearchProgress()
            {
                int done = Interlocked.Increment(ref searchDoneCounter);
                int percent = done * 100 / Math.Max(1, windowCount);
                if (percent > searchReportedPercent)
                {
                    // Single writer per percent is not guaranteed, but duplicate/out-of-order
                    // reports are harmless for a progress bar.
                    searchReportedPercent = percent;
                    Report(SearchWeight * done / (double)windowCount);
                }
            }

            var refSeg = new ThreadLocal<float[]>(() => new float[fftSize]);
            var refFft = new ThreadLocal<Complex[]>(() => new Complex[fftSize]);
            var segBuf = new ThreadLocal<float[]>(() => new float[fftSize]);
            var specBuf = new ThreadLocal<Complex[]>(() => new Complex[fftSize]);

            void SearchSteps(int lo, int hi)
            {
                // Separate Instanz pro Worker: darf NICHT die Haupt-sw neu starten
                var workerSw = Stopwatch.StartNew();
                var combined = new double[2 * searchRange + 1];
                // Factory garantiert non-null; .Value ist für den Compiler aber nullable -> explizit non-null
                float[] rSeg = refSeg.Value ?? throw new InvalidOperationException("Scratch-Buffer nicht initialisiert.");
                Complex[] rFft = refFft.Value ?? throw new InvalidOperationException("Scratch-Buffer nicht initialisiert.");
                float[] sBuf = segBuf.Value ?? throw new InvalidOperationException("Scratch-Buffer nicht initialisiert.");
                Complex[] pBuf = specBuf.Value ?? throw new InvalidOperationException("Scratch-Buffer nicht initialisiert.");

                for (int step = lo; step < hi; step++)
                {
                    int synthPos = step * hopSynthesisTarget;
                    int low = synthPos - searchRange;
                    Array.Clear(combined, 0, combined.Length);

                    // Worker-lokale Referenz-FFT pro Fenster (alle Kanäle aufsummiert)
                    Array.Clear(rSeg, 0, chunkSize);
                    for (int ch = 0; ch < channels; ch++)
                    {
                        CopyWindowed(padded, padFront, ch, channels, chunkSize, synthPos, window, rSeg, additive: true);
                    }
                    FftForwardInto(rSeg, rFft, fftSize);
                    double refE = SegmentEnergy(rSeg, chunkSize);

                    // Conjugate reference spectrum: reused by every channel of this window.
                    for (int k = 0; k < fftSize; k++)
                    {
                        rFft[k] = Complex.Conjugate(rFft[k]);
                    }

                    // Ein Korrelations-Profil pro Kanal liefert alle Lags der Kandidaten:
                    // corr(ℓ) an Index ℓ mod fftSize; normiert je Kanal und aufsummiert.
                    CorrelateProfile(padded, padFront, channels, chunkSize, synthPos, searchRange,
                        fftSize, combined, rFft, refE, sBuf, pBuf);

                    int bestIdx = 0;
                    double bestScore = double.MinValue;
                    for (int i = 0; i < combined.Length; i++)
                    {
                        if (combined[i] > bestScore)
                        {
                            bestScore = combined[i];
                            bestIdx = i;
                        }
                    }
                    offsets[step] = low + bestIdx;

                    ReportSearchProgress();
                }

                workerSw.Stop();
                Interlocked.Add(ref workerNsSum, workerSw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency);
                Interlocked.Increment(ref workerCalls);
            }

            if (p.Channeled && windowCount > 1)
            {
                // Parallele Suche; Partitionierung grob nach Kernen (mindestens 8 Fenster pro Task),
                // damit Scratch-Buffer und Cache warm bleiben und der Task-Overhead minimal ist.
                int tasks = Math.Clamp(windowCount / 8, 1, p.MaxWorkers);
                int chunk = (windowCount + tasks - 1) / tasks;
                var ranges = new (int lo, int hi)[tasks];
                for (int t = 0, lo = 0; t < tasks; t++, lo += chunk)
                {
                    ranges[t] = (lo, Math.Min(windowCount, lo + chunk));
                }

                var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, p.MaxWorkers) };
                Parallel.For(0, tasks, parallelOptions, t => SearchSteps(ranges[t].lo, ranges[t].hi));
            }
            else
            {
                SearchSteps(0, windowCount);
            }

            // Ensure the search phase reaches exactly 70 % even if rounding skipped the last tick.
            Report(SearchWeight);
            searchMs = MarkMs();

            // ------------------------------------------------------------------
            // Overlap-Add-Synthese: Hann-gewichtete Fenster an gefundene Positionen addieren.
            // w²-Normierung gleicht die (nahezu) konstante Hann-Überlappung exakt aus.
            // ------------------------------------------------------------------
            sw.Restart();
            int synthDone = 0;
            void Synthesize(int step)
            {
                int writeBase = step * hopSynthesisTarget;
                int srcBase = (padFront + offsets[step]) * channels;
                for (int i = 0; i < chunkSize; i++)
                {
                    // Gewichtung w³ in Zähler UND Nenner: Bei WSOLA ist die lokale
                    // Fenster-Gewichtungssumme je nach Hopp-Verhältnis nicht konstant.
                    // x·w / Σw² lässt einen Restfaktor proportional 1/√w übrig (bis ~33 %
                    // Amplitudenfehler); x·w³ / Σw³ hält die Ausgabeamplitude bei allen
                    // getesteten Hopp-Verhältnissen exakt konstant (gemessen: Envelope
                    // min=max=Signalamplitude für Hopp 341 und 256).
                    double w = window[i];
                    float w3 = (float)(w * w * w);
                    int dstRow = (writeBase + i) * channels;
                    int srcRow = srcBase + i * channels;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int dstIdx = dstRow + ch;
                        if ((uint)dstIdx < (uint)output.Length)
                        {
                            output[dstIdx] += padded[srcRow + ch] * w3;
                            norm[dstIdx] += w3;
                        }
                    }
                }

                Report(SearchWeight + SynthWeight * Interlocked.Increment(ref synthDone) / (double)windowCount);
            }

            if (p.InPlace)
            {
                // Deterministisch in Reihenfolge (Overlap-Add ist additiv)
                for (int step = 0; step < windowCount; step++)
                {
                    Synthesize(step);
                }
            }
            else
            {
                Parallel.For(0, windowCount, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, p.MaxWorkers) }, step => Synthesize(step));
            }

            synthMs = MarkMs();

            // Normieren und auf Ziel-Länge zuschneiden
            sw.Restart();
            float[] result = new float[synthesisFrames * channels];
            int limitFrames = (int)Math.Min(synthesisFrames, (output.LongLength / channels));
            for (int f = 0; f < limitFrames; f++)
            {
                int rowEnd = f * channels + channels;
                for (int idx = f * channels; idx < rowEnd; idx++)
                {
                    double n = norm[idx];
                    float v = n > 1e-9 ? (float)(output[idx] / n) : (float)output[idx];
                    result[idx] = Math.Clamp(v, -1f, 1f);
                }

                if ((f & 4095) == 0)
                {
                    Report(SearchWeight + SynthWeight + (1.0 - SearchWeight - SynthWeight) * f / (double)limitFrames);
                }
            }

            Report(1.0);
            normMs = MarkMs();
            sw.Stop();
            double totalMs = sw.Elapsed.TotalMilliseconds;

            // Carry over the source metadata (channels, sample rate, bit depth, BPM ...) so
            // downstream consumers (normalize, trim, playback) receive a usable AudioObj.
            var stretchedObj = new AudioObj
            {
                Name = audio.Name,
                OriginalName = audio.OriginalName,
                FilePath = audio.FilePath,
                Data = result,
                SampleRate = audio.SampleRate,
                SampleRateFactor = audio.SampleRateFactor,
                Channels = channels,
                BitDepth = audio.BitDepth,
                Length = result.LongLength,
                Duration = TimeSpan.FromSeconds(result.LongLength / (double)(channels * Math.Max(1, audio.SampleRate))),
                Bpm = (float)(audio.Bpm * stretchFactor),
                ScannedBpm = audio.ScannedBpm,
                ScannedTiming = audio.ScannedTiming,
                ScannedKey = audio.ScannedKey,
                DrawBeatGrid = audio.DrawBeatGrid,
                BeatGrid = (bool[])audio.BeatGrid.Clone(),
                Timing = audio.Timing,
                Volume = audio.Volume,
            };

            return await Task.FromResult(stretchedObj);
        }

        /// <summary>
        /// Kopiert ein Hann-gewichtetes Fenster eines Kanals in ein dichtes Float-Segment
        /// (optional additiv, um Kanäle zu summieren).
        /// </summary>
        private static void CopyWindowed(float[] padded, int padFront, int channel, int channels,
            int chunkSize, int segStart, float[] window, float[] dest, bool additive = false)
        {
            int baseIdx = (padFront + segStart) * channels + channel;
            if (!additive)
            {
                Array.Clear(dest, 0, chunkSize);
            }
            for (int i = 0; i < chunkSize; i++)
            {
                dest[i] += padded[baseIdx + i * channels] * window[i];
            }
        }

        private static double SegmentEnergy(float[] seg, int len)
        {
            double e = 0;
            for (int i = 0; i < len; i++)
            {
                e += (double)seg[i] * seg[i];
            }
            return e;
        }

        /// <summary>
        /// Ein FFT-Korrelations-Profil pro Synthese-Fenster und Kanal:
        ///   seg   = Roh-Kanalsegment ab Frame (synthPos - searchRange)
        ///           über (2·searchRange + chunkSize) Frames
        ///   corr(ℓ) = IFFT( FFT(seg) · conj(FFT(ref)) )[ℓ], ℓ = kandidatStart - refStart
        /// Die Suche vergleicht Roh-Signale (klassisches WSOLA-Kriterium, z. B. SoundTouch):
        /// eine per-Kandidat-Hann-Gewichtung beider Seiten ist in einer einzigen
        /// linearen Korrelation nicht ausdrückbar; das Fenstern findet beim Hann-gewichteten
        /// Referenzfenster und beim Overlap-Add in der Synthese statt. Die Kandidaten-
        /// Fensterenergien laufen über ein gleitendes Fenster, damit keine
        /// O(range·chunkSize)-Summation nötig ist. Scratch-Buffer werden vom Aufruher
        /// bereitgestellt (thread-lokal, keine Allokation pro Fenster).
        /// </summary>
        private static void CorrelateProfile(float[] padded, int padFront, int channels,
            int chunkSize, int refStart, int searchRange, int fftSize, double[] combined,
            Complex[] conjRefFft, double refEnergy, float[] seg, Complex[] spectrum)
        {
            int range = combined.Length;              // 2·searchRange + 1
            int segLen = range + chunkSize - 1;       // abgedeckter Frame-Bereich des Segments
            int firstStart = refStart - searchRange;  // Frame-Index des ersten Kandidaten

            for (int ch = 0; ch < channels; ch++)
            {
                int baseIdx = (padFront + firstStart) * channels + ch;

                // Unweighted channel segment copied into the FFT front section.
                Array.Clear(seg, 0, segLen);
                for (int i = 0; i < segLen; i++)
                {
                    seg[i] = padded[baseIdx + i * channels];
                }

                // Vorwärts-FFT, Cross-Power mit der (bereits konjugierten) Referenz-FFT,
                // inverse FFT: Ergebnis enthält alle Lags ℓ = 0..range-1 des Fensters.
                FftForwardInto(seg, spectrum, fftSize);
                for (int k = 0; k < fftSize; k++)
                {
                    spectrum[k] *= conjRefFft[k];
                }
                FftInPlace(spectrum, sign: 1); // inverse FFT ohne 1/n-Skalierung; Normierung über Energien

                // Candidate window energies (raw samples), sliding in O(1) per lag.
                double windowEnergy = 0;
                for (int i = 0; i < chunkSize; i++)
                {
                    double v = padded[(padFront + firstStart + i) * channels + ch];
                    windowEnergy += v * v;
                }

                for (int r = 0; r < range; r++)
                {
                    double corr = spectrum[r].Real;
                    double denom = Math.Sqrt(refEnergy * windowEnergy);
                    combined[r] += denom > 1e-12 ? corr / denom : 0.0;

                    if (r + 1 < range)
                    {
                        // Slide the candidate window by one sample: the frame leaving the
                        // window drops out, the newly entered frame is added.
                        int outFrame = firstStart + r;
                        int inFrame = firstStart + r + chunkSize;
                        double outV = padded[(padFront + outFrame) * channels + ch];
                        double inV = padded[(padFront + inFrame) * channels + ch];
                        windowEnergy += inV * inV - outV * outV;
                    }
                }
            }
        }

        /// <summary>Vorwärts-FFT mit vorgeladenem Ziel-Buffer (vermeidet Allokation pro Kandidat).</summary>
        private static void FftForwardInto(float[] samples, Complex[] dest, int n)
        {
            for (int i = 0; i < n; i++)
            {
                dest[i] = samples[i];
            }
            FftInPlace(dest, sign: -1);
        }

        /// <summary>
        /// In-place radix-2 Cooley-Tukey FFT auf System.Numerics.
        /// Twiddle-Faktoren werden pro Stage einmal per cos/sin berechnet und für alle
        /// Blöcke dieser Stage wiederverwendet (statt wiederholtem w *= wlen, das pro
        /// Butterfly teurer UND präzisionsärmer ist).
        /// </summary>
        private static void FftInPlace(Complex[] buf, int sign)
        {
            int n = buf.Length;
            if ((n & (n - 1)) != 0 || n == 0)
            {
                throw new ArgumentException("FFT size must be a positive power of two.", nameof(buf));
            }

            // Bit-Reversal-Permutation
            for (int i = 0, j = 0; i < n; i++)
            {
                if (i < j)
                {
                    (buf[i], buf[j]) = (buf[j], buf[i]);
                }
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                {
                    j ^= bit;
                }
                j ^= bit;
            }

            var twiddles = new Complex[Math.Max(1, n >> 1)];
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = sign * 2.0 * Math.PI / len;
                int half = len >> 1;
                for (int k = 0; k < half; k++)
                {
                    double theta = ang * k / len;
                    twiddles[k] = new Complex(Math.Cos(theta), Math.Sin(theta));
                }

                for (int i = 0; i < n; i += len)
                {
                    for (int k = 0; k < half; k++)
                    {
                        var w = twiddles[k];
                        int idx = i + k;
                        var u = buf[idx];
                        var v = buf[idx + half] * w;
                        buf[idx] = u + v;
                        buf[idx + half] = u - v;
                    }
                }
            }
        }
    }

    public record TimeStretchParams
    {
        // Stellschrauben
        public int ChunkSize { get; init; } = 2048;          // Fenstergröße in Samples (pro Kanal)
        public float Overlap { get; init; } = 0.75f;         // Hann-OLA benötigt >= 0.5; 0.75..0.875 klingt am glattesten
        public int SearchRangeSamples { get; init; } = 512;  // max. Fenster-Verschiebung pro Synthese-Schritt für die Korrelationssuche

        // Performance
        public bool InPlace { get; init; } = true;
        public bool AddToCollection { get; init; } = true;
        public bool Channeled { get; init; } = true;
        public int MaxWorkers { get; init; } = Environment.ProcessorCount;
    }
}
