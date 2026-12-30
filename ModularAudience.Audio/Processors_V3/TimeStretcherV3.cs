using MathNet.Numerics;
using MathNet.Numerics.IntegralTransforms;
using ModularAudience.Audio;
using System;
using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace ModularAudience.Audio.Processors_V3
{
    /// <summary>
    /// Phase-vocoder time stretcher (pitch preserved) with identity phase locking and
    /// transient phase reset. Uses an async producer/consumer pipeline:
    /// frame extraction -> parallel forward FFT -> ordered phase synthesis ->
    /// parallel inverse FFT -> consumer overlap-add.
    /// </summary>
    public static class TimeStretcherV3
    {
        private const double MinFactor = 0.1;
        private const double MaxFactor = 4.0;

        private readonly record struct FrameWork(int Index, int SynthesisStartFrame, float[] Input);
        private readonly record struct ForwardFrame(int Index, int SynthesisStartFrame, Complex[][] Spectrum);
        private readonly record struct SynthesisFrame(int Index, int SynthesisStartFrame, Complex[][] Spectrum);
        private readonly record struct OutputFrame(int Index, int SynthesisStartFrame, float[] Samples);

        /// <summary>
        /// Time-stretches <paramref name="obj"/> without changing pitch. Parameter signature
        /// matches TimeStretcher V1; factor is limited to the precision range [0.1, 4.0].
        /// </summary>
        public static async Task<AudioObj> TimeStretchAllThreadsAsync(
            AudioObj obj,
            int chunkSize = 16384,
            float overlap = 0.5f,
            double factor = 1.000,
            bool keepData = false,
            float normalize = 1.0f,
            int? maxWorkers = null,
            IProgress<double>? progress = null,
            bool offload = false,
            bool channeled = false)
        {
            ArgumentNullException.ThrowIfNull(obj);

            if (double.IsNaN(factor) || double.IsInfinity(factor) || factor < MinFactor || factor > MaxFactor)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(factor),
                    factor,
                    $"Stretch factor must be finite and within [{MinFactor}, {MaxFactor}].");
            }

            int workers = maxWorkers.HasValue
                ? Math.Clamp(maxWorkers.Value, 1, Environment.ProcessorCount)
                : Environment.ProcessorCount;
            workers = Math.Max(1, workers);

            int channels = Math.Max(1, obj.Channels);
            int sampleRate = obj.SampleRate;
            float[] sourceData = obj.Data ?? [];
            if (sourceData.Length == 0 || sampleRate <= 0)
            {
                progress?.Report(1.0);
                return obj;
            }

            int inputFrames = sourceData.Length / channels;
            if (inputFrames <= 0)
            {
                progress?.Report(1.0);
                return obj;
            }

            LogCollection.Log(
                $"Time stretch call: TimeStretcherV3.TimeStretchAllThreadsAsync(obj={obj.Name}, chunkSize={chunkSize}, overlap={overlap:F3}, factor={factor:F6}, keepData={keepData}, normalize={normalize:F3}, maxWorkers={maxWorkers?.ToString() ?? "null"} (effective={workers}), progress={progress?.GetType().FullName ?? "null"}, offload={offload}, channeled={channeled}); method=V3 route=PhaseVocoderPipeline factorRange=[{MinFactor},{MaxFactor}]; inputScannedBpm={obj.ScannedBpm:F3} inputDuration={obj.Duration.TotalSeconds:F3}s.");

            if (Math.Abs(factor - 1.0) < 1e-12)
            {
                obj.StretchFactor = factor;
                if (normalize > 0)
                {
                    await obj.NormalizeAsync(normalize, workers).ConfigureAwait(false);
                }
                progress?.Report(1.0);
                return obj;
            }

            long targetFramesLong = Math.Max(1L, (long)Math.Round(inputFrames * factor, MidpointRounding.AwayFromZero));
            if (targetFramesLong > int.MaxValue / channels)
            {
                throw new InvalidOperationException(
                    $"Requested stretch output is too large ({targetFramesLong} frames x {channels} channels).");
            }

            int outputFrames = (int)targetFramesLong;
            int outputLength = checked(outputFrames * channels);
            if (outputLength > Array.MaxLength)
            {
                throw new InvalidOperationException(
                    $"Requested stretch output exceeds the maximum array length ({outputLength} samples).");
            }

            // Keep the window small enough that even short compressed outputs contain
            // several overlapping frames and boundary windows only affect a small region.
            int requestedFftSize = NextPowerOfTwo(Math.Clamp(chunkSize, 64, 32768));
            int fitLimit = Math.Max(64, Math.Min(inputFrames, outputFrames) / 4);
            int fftSize = Math.Min(requestedFftSize, PreviousPowerOfTwo(fitLimit));
            float effectiveOverlap = Math.Clamp(overlap, 0.0f, 0.95f);
            int analysisHop = Math.Max(1, (int)Math.Round(fftSize * (1.0 - effectiveOverlap)));
            // Keep at least 50% synthesis overlap so windows never leave coverage gaps.
            int maxAnalysisHopForOverlap = Math.Max(1, (int)Math.Floor((fftSize * 0.5) / factor));
            analysisHop = Math.Min(Math.Min(analysisHop, fftSize / 2), maxAnalysisHopForOverlap);

            // Zero padding outside the signal keeps boundary windows well-behaved; the
            // original region stays fully overlapped by windows so normalization is stable.
            int padFrames = fftSize;
            // Skip the first grid point (-fftSize): that frame lies completely before the
            // signal and would only add zero-signal window weight to the overlap-add.
            int firstSourceStart = -padFrames + analysisHop;
            int frameCount = Math.Max(1, (inputFrames - firstSourceStart + analysisHop - 1) / analysisHop);
            int synthOrigin = fftSize + (int)Math.Ceiling(fftSize * factor);
            int extendedFrames = checked(synthOrigin + outputFrames + fftSize);
            int half = fftSize / 2;

            double[] window = CreateHannWindow(fftSize);
            double[] windowSquared = new double[fftSize];
            for (int i = 0; i < fftSize; i++)
            {
                windowSquared[i] = window[i] * window[i];
            }

            int extendedLength = checked(extendedFrames * channels);
            double[] accumulator = new double[extendedLength];
            double[] weightSum = new double[extendedFrames];
            var tracker = progress != null ? new ProgressTracker(progress, Math.Max(1, frameCount * 5)) : null;

            long[] chunkTicks = new long[1];
            long[] fftTicks = new long[1];
            long[] phaseTicks = new long[1];
            long[] ifftTicks = new long[1];
            long[] aggregateTicks = new long[1];

            int capacity = Math.Max(2, workers * 2);
            // Each forward worker owns a private FIFO channel pair; the phase stage
            // consumes them round-robin so frames always arrive in exact temporal order.
            var forwardInputs = new Channel<FrameWork>[workers];
            var forwardOutputs = new Channel<ForwardFrame>[workers];
            for (int workerIndex = 0; workerIndex < workers; workerIndex++)
            {
                forwardInputs[workerIndex] = Channel.CreateBounded<FrameWork>(new BoundedChannelOptions(2)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleWriter = true,
                    SingleReader = true
                });
                forwardOutputs[workerIndex] = Channel.CreateBounded<ForwardFrame>(new BoundedChannelOptions(2)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleWriter = true,
                    SingleReader = true
                });
            }

            var synthesisIn = Channel.CreateBounded<SynthesisFrame>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = true,
                SingleReader = false
            });
            var outputChannel = Channel.CreateBounded<OutputFrame>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = true
            });

            using var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            object errorGate = new();
            Exception? pipelineError = null;

            void RecordError(Exception exception)
            {
                if (exception is OperationCanceledException)
                {
                    return;
                }

                lock (errorGate)
                {
                    pipelineError ??= exception;
                }

                cts.Cancel();
            }

            var totalStopwatch = Stopwatch.StartNew();

            Task producerTask = Task.Run(async () =>
            {
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
                    {
                        token.ThrowIfCancellationRequested();
                        int sourceStartFrame = firstSourceStart + frameIndex * analysisHop;
                        int synthesisStartFrame = synthOrigin + (int)Math.Round(
                            sourceStartFrame * factor,
                            MidpointRounding.AwayFromZero);

                        float[] input = ArrayPool<float>.Shared.Rent(fftSize * channels);
                        try
                        {
                            FillWindowedFrame(
                                sourceData,
                                input,
                                channels,
                                inputFrames,
                                sourceStartFrame,
                                fftSize,
                                window);

                            int workerIndex = frameIndex % workers;
                            await forwardInputs[workerIndex].Writer.WriteAsync(
                                new FrameWork(frameIndex, synthesisStartFrame, input),
                                token).ConfigureAwait(false);
                            input = null!;
                        }
                        finally
                        {
                            if (input != null)
                            {
                                ArrayPool<float>.Shared.Return(input);
                            }
                        }

                        tracker?.Add(1);
                    }

                    Interlocked.Add(ref chunkTicks[0], Stopwatch.GetTimestamp() - start);
                }
                catch (Exception exception)
                {
                    foreach (Channel<FrameWork> channel in forwardInputs)
                    {
                        channel.Writer.TryComplete(exception);
                    }

                    RecordError(exception);
                }
                finally
                {
                    foreach (Channel<FrameWork> channel in forwardInputs)
                    {
                        channel.Writer.TryComplete();
                    }
                }
            });

            Task[] forwardWorkers = new Task[workers];
            for (int workerIndex = 0; workerIndex < workers; workerIndex++)
            {
                int workerSlot = workerIndex;
                forwardWorkers[workerIndex] = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (FrameWork item in forwardInputs[workerSlot].Reader.ReadAllAsync(token).ConfigureAwait(false))
                        {
                            Complex[][]? spectrum = null;
                            try
                            {
                                long start = Stopwatch.GetTimestamp();
                                spectrum = new Complex[channels][];
                                for (int channel = 0; channel < channels; channel++)
                                {
                                    Complex[] buffer = ArrayPool<Complex>.Shared.Rent(fftSize);
                                    spectrum[channel] = buffer;
                                    int sourceOffset = channel * fftSize;
                                    for (int i = 0; i < fftSize; i++)
                                    {
                                        buffer[i] = new Complex(item.Input[sourceOffset + i], 0.0);
                                    }

                                    Fourier.Forward(buffer, FourierOptions.Matlab);
                                }

                                Interlocked.Add(ref fftTicks[0], Stopwatch.GetTimestamp() - start);
                                await forwardOutputs[workerSlot].Writer.WriteAsync(
                                    new ForwardFrame(item.Index, item.SynthesisStartFrame, spectrum),
                                    token).ConfigureAwait(false);
                                spectrum = null;
                            }
                            finally
                            {
                                ArrayPool<float>.Shared.Return(item.Input);
                                if (spectrum != null)
                                {
                                    for (int channel = 0; channel < channels; channel++)
                                    {
                                        if (spectrum[channel] != null)
                                        {
                                            ArrayPool<Complex>.Shared.Return(spectrum[channel]);
                                        }
                                    }
                                }
                            }

                            tracker?.Add(1);
                        }

                        forwardOutputs[workerSlot].Writer.TryComplete();
                    }
                    catch (Exception exception)
                    {
                        forwardOutputs[workerSlot].Writer.TryComplete(exception);
                        RecordError(exception);
                    }
                });
            }

            Task forwardCompletion = Task.WhenAll(forwardWorkers);

            Task phaseTask = Task.Run(async () =>
            {
                var state = new PhaseState(channels, fftSize, half);
                try
                {
                    for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
                    {
                        int workerSlot = frameIndex % workers;
                        ForwardFrame frame = await forwardOutputs[workerSlot].Reader
                            .ReadAsync(token).ConfigureAwait(false);
                        long start = Stopwatch.GetTimestamp();
                        ProcessPhaseFrame(frame, state, analysisHop, factor);
                        Interlocked.Add(ref phaseTicks[0], Stopwatch.GetTimestamp() - start);

                        await synthesisIn.Writer.WriteAsync(
                            new SynthesisFrame(frame.Index, frame.SynthesisStartFrame, frame.Spectrum),
                            token).ConfigureAwait(false);
                        tracker?.Add(1);
                    }
                }
                catch (Exception exception)
                {
                    synthesisIn.Writer.TryComplete(exception);
                    RecordError(exception);
                }
                finally
                {
                    synthesisIn.Writer.TryComplete();
                }
            });

            Task[] inverseWorkers = new Task[workers];
            for (int workerIndex = 0; workerIndex < workers; workerIndex++)
            {
                inverseWorkers[workerIndex] = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (SynthesisFrame frame in synthesisIn.Reader.ReadAllAsync(token).ConfigureAwait(false))
                        {
                            float[]? samples = null;
                            try
                            {
                                long start = Stopwatch.GetTimestamp();
                                samples = ArrayPool<float>.Shared.Rent(fftSize * channels);
                                for (int channel = 0; channel < channels; channel++)
                                {
                                    Complex[] buffer = frame.Spectrum[channel];
                                    Fourier.Inverse(buffer, FourierOptions.Matlab);
                                    int targetOffset = channel * fftSize;
                                    for (int i = 0; i < fftSize; i++)
                                    {
                                        samples[targetOffset + i] = (float)(buffer[i].Real * window[i]);
                                    }
                                }

                                Interlocked.Add(ref ifftTicks[0], Stopwatch.GetTimestamp() - start);
                                await outputChannel.Writer.WriteAsync(
                                    new OutputFrame(frame.Index, frame.SynthesisStartFrame, samples),
                                    token).ConfigureAwait(false);
                                samples = null;
                            }
                            finally
                            {
                                for (int channel = 0; channel < channels; channel++)
                                {
                                    ArrayPool<Complex>.Shared.Return(frame.Spectrum[channel]);
                                }

                                if (samples != null)
                                {
                                    ArrayPool<float>.Shared.Return(samples);
                                }
                            }

                            tracker?.Add(1);
                        }
                    }
                    catch (Exception exception)
                    {
                        outputChannel.Writer.TryComplete(exception);
                        RecordError(exception);
                    }
                });
            }

            Task inverseCompletion = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(inverseWorkers).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    RecordError(exception);
                }
                finally
                {
                    outputChannel.Writer.TryComplete();
                }
            });

            try
            {
                long olaStart = Stopwatch.GetTimestamp();
                await foreach (OutputFrame frame in outputChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    try
                    {
                        OverlapAdd(frame, accumulator, weightSum, windowSquared, extendedFrames, channels, fftSize);
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(frame.Samples);
                    }

                    tracker?.Add(1);
                }

                await Task.WhenAll(producerTask, forwardCompletion, phaseTask, inverseCompletion).ConfigureAwait(false);
                Interlocked.Exchange(ref aggregateTicks[0], Stopwatch.GetTimestamp() - olaStart);

                Exception? failure;
                lock (errorGate)
                {
                    failure = pipelineError;
                }

                if (failure != null)
                {
                    obj.Data = sourceData;
                    throw new InvalidOperationException("TimeStretcherV3 pipeline failed.", failure);
                }
            }
            catch (Exception exception)
            {
                RecordError(exception);
                try
                {
                    await Task.WhenAll(producerTask, forwardCompletion, phaseTask, inverseCompletion).ConfigureAwait(false);
                }
                catch
                {
                    // Preserve the original failure recorded below.
                }

                Exception? failure;
                lock (errorGate)
                {
                    failure = pipelineError;
                }

                obj.Data = sourceData;
                if (failure != null)
                {
                    throw new InvalidOperationException("TimeStretcherV3 pipeline failed.", failure);
                }

                throw;
            }

            float[] output = new float[outputLength];
            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = workers };
            Parallel.For(0, outputFrames, parallelOptions, frame =>
            {
                int extendedFrame = synthOrigin + frame;
                double weight = weightSum[extendedFrame];
                if (weight <= 1e-18)
                {
                    return;
                }

                double scale = 1.0 / weight;
                int sourceOffset = extendedFrame * channels;
                int targetOffset = frame * channels;
                for (int channel = 0; channel < channels; channel++)
                {
                    output[targetOffset + channel] = (float)(accumulator[sourceOffset + channel] * scale);
                }
            });

            if (!keepData)
            {
                obj.Data = [];
            }

            obj.Data = output;
            obj.StretchFactor = factor;
            if (obj.Bpm > 0)
            {
                obj.Bpm = (float)(obj.Bpm / factor);
            }
            obj.Length = output.LongLength;
            obj.Duration = TimeSpan.FromSeconds(output.LongLength / (double)(sampleRate * channels));

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            obj["chunk"] = Interlocked.Read(ref chunkTicks[0]) * tickToMs;
            obj["fft"] = Interlocked.Read(ref fftTicks[0]) * tickToMs;
            obj["stretch"] = Interlocked.Read(ref phaseTicks[0]) * tickToMs;
            obj["ifft"] = Interlocked.Read(ref ifftTicks[0]) * tickToMs;
            obj["aggregate"] = Math.Max(0, Interlocked.Read(ref aggregateTicks[0]) * tickToMs);
            obj["total"] = totalStopwatch.Elapsed.TotalMilliseconds;

            if (normalize > 0)
            {
                var normalizeStopwatch = Stopwatch.StartNew();
                await obj.NormalizeAsync(normalize, workers).ConfigureAwait(false);
                obj["normalize"] = normalizeStopwatch.Elapsed.TotalMilliseconds;
            }
            else
            {
                obj["normalize"] = 0.0;
            }

            tracker?.Complete();
            progress?.Report(1.0);
            return obj;
        }

        private static void FillWindowedFrame(
            float[] source,
            float[] destination,
            int channels,
            int inputFrames,
            int startFrame,
            int fftSize,
            double[] window)
        {
            int lastFrame = inputFrames - 1;
            for (int channel = 0; channel < channels; channel++)
            {
                int destinationOffset = channel * fftSize;
                for (int i = 0; i < fftSize; i++)
                {
                    int sourceFrame = startFrame + i;
                    if (sourceFrame < 0 || sourceFrame > lastFrame)
                    {
                        destination[destinationOffset + i] = 0f;
                        continue;
                    }

                    destination[destinationOffset + i] =
                        (float)(source[sourceFrame * channels + channel] * window[i]);
                }
            }
        }

        private static void ProcessPhaseFrame(
            ForwardFrame frame,
            PhaseState state,
            int analysisHop,
            double factor)
        {
            int fftSize = state.FftSize;
            int half = state.HalfSize;
            int binCount = half + 1;
            Complex[][] spectrum = frame.Spectrum;

            double[] combinedMagnitude = state.CombinedMagnitude;
            Array.Clear(combinedMagnitude, 0, binCount);
            for (int channel = 0; channel < state.Channels; channel++)
            {
                Complex[] values = spectrum[channel];
                for (int bin = 0; bin < binCount; bin++)
                {
                    Complex value = values[bin];
                    combinedMagnitude[bin] += Math.Sqrt(value.Real * value.Real + value.Imaginary * value.Imaginary);
                }
            }

            bool firstFrame = !state.HasPreviousFrame;
            double flux = 0.0;
            double previousSum = 0.0;
            if (!firstFrame)
            {
                double[] previousMagnitude = state.PreviousMagnitude;
                for (int bin = 0; bin < binCount; bin++)
                {
                    double difference = combinedMagnitude[bin] - previousMagnitude[bin];
                    if (difference > 0)
                    {
                        flux += difference;
                    }

                    previousSum += previousMagnitude[bin];
                }
            }

            bool transient = !firstFrame && (flux > (previousSum + 1e-9) * 1.2);
            if (firstFrame || transient)
            {
                state.ResetPhase = true;
            }

            FindPeaks(combinedMagnitude, half, state.PeakBins, state.PeakForBin, out int peakCount);

            double twoPi = 2.0 * Math.PI;
            double binOmegaScale = twoPi / fftSize;
            double outputAdvanceScale = analysisHop * factor;

            for (int channel = 0; channel < state.Channels; channel++)
            {
                Complex[] values = spectrum[channel];
                double[] currentMagnitude = state.CurrentMagnitude;
                double[] currentPhase = state.CurrentPhase;
                double[] outputPhase = state.OutputPhase;
                double[] previousPhase = state.PreviousPhase[channel];
                double[] previousOutputPhase = state.PreviousOutputPhase[channel];

                for (int bin = 0; bin < binCount; bin++)
                {
                    Complex value = values[bin];
                    currentMagnitude[bin] = Math.Sqrt(value.Real * value.Real + value.Imaginary * value.Imaginary);
                    currentPhase[bin] = Math.Atan2(value.Imaginary, value.Real);
                }

                if (state.ResetPhase)
                {
                    Array.Copy(currentPhase, outputPhase, binCount);
                }
                else
                {
                    if (peakCount == 0)
                    {
                        for (int bin = 0; bin < binCount; bin++)
                        {
                            double expected = bin * binOmegaScale * analysisHop;
                            double delta = WrapPhase(currentPhase[bin] - previousPhase[bin] - expected);
                            outputPhase[bin] = previousOutputPhase[bin] + bin * binOmegaScale * outputAdvanceScale + delta * factor;
                        }
                    }
                    else
                    {
                        int[] peakBins = state.PeakBins;
                        for (int peakIndex = 0; peakIndex < peakCount; peakIndex++)
                        {
                            int peak = peakBins[peakIndex];
                            double expected = peak * binOmegaScale * analysisHop;
                            double delta = WrapPhase(currentPhase[peak] - previousPhase[peak] - expected);
                            outputPhase[peak] = previousOutputPhase[peak]
                                + peak * binOmegaScale * outputAdvanceScale
                                + delta * factor;
                        }

                        int[] peakForBin = state.PeakForBin;
                        for (int bin = 0; bin < binCount; bin++)
                        {
                            int peak = peakForBin[bin];
                            outputPhase[bin] = outputPhase[peak] + (currentPhase[bin] - currentPhase[peak]);
                        }
                    }
                }

                for (int bin = 0; bin < binCount; bin++)
                {
                    double magnitude = currentMagnitude[bin];
                    double phase = outputPhase[bin];
                    values[bin] = new Complex(magnitude * Math.Cos(phase), magnitude * Math.Sin(phase));
                    previousPhase[bin] = currentPhase[bin];
                    previousOutputPhase[bin] = phase;
                }

                values[0] = new Complex(values[0].Real, 0.0);
                values[half] = new Complex(values[half].Real, 0.0);
                for (int bin = 1; bin < half; bin++)
                {
                    values[fftSize - bin] = Complex.Conjugate(values[bin]);
                }
            }

            Array.Copy(combinedMagnitude, state.PreviousMagnitude, binCount);
            state.HasPreviousFrame = true;
            state.ResetPhase = false;
        }

        private static void FindPeaks(
            double[] magnitude,
            int half,
            int[] peakBins,
            int[] peakForBin,
            out int peakCount)
        {
            int binCount = half + 1;
            double maximum = 0.0;
            for (int bin = 0; bin < binCount; bin++)
            {
                if (magnitude[bin] > maximum)
                {
                    maximum = magnitude[bin];
                }
            }

            double threshold = maximum * 1e-4;
            peakCount = 0;
            if (maximum <= 1e-12)
            {
                Array.Fill(peakForBin, 0, 0, binCount);
                return;
            }

            for (int bin = 1; bin < half; bin++)
            {
                if (magnitude[bin] > magnitude[bin - 1]
                    && magnitude[bin] >= magnitude[bin + 1]
                    && magnitude[bin] > threshold)
                {
                    peakBins[peakCount++] = bin;
                }
            }

            if (peakCount == 0)
            {
                Array.Fill(peakForBin, 0, 0, binCount);
                return;
            }

            int peakIndex = 0;
            for (int bin = 0; bin < binCount; bin++)
            {
                while (peakIndex + 1 < peakCount)
                {
                    int currentDistance = Math.Abs(peakBins[peakIndex] - bin);
                    int nextDistance = Math.Abs(peakBins[peakIndex + 1] - bin);
                    if (nextDistance < currentDistance)
                    {
                        peakIndex++;
                    }
                    else
                    {
                        break;
                    }
                }

                peakForBin[bin] = peakBins[peakIndex];
            }
        }

        private static void OverlapAdd(
            OutputFrame frame,
            double[] accumulator,
            double[] weightSum,
            double[] windowSquared,
            int outputFrames,
            int channels,
            int fftSize)
        {
            int startFrame = frame.SynthesisStartFrame;
            if (startFrame >= outputFrames)
            {
                return;
            }

            int frameOffset = Math.Max(0, -startFrame);
            int validLength = Math.Min(fftSize - frameOffset, outputFrames - startFrame - frameOffset);
            if (validLength <= 0)
            {
                return;
            }

            for (int i = 0; i < validLength; i++)
            {
                weightSum[startFrame + frameOffset + i] += windowSquared[frameOffset + i];
            }

            for (int channel = 0; channel < channels; channel++)
            {
                int sourceOffset = channel * fftSize + frameOffset;
                int targetOffset = (startFrame + frameOffset) * channels + channel;
                for (int i = 0; i < validLength; i++)
                {
                    accumulator[targetOffset + i * channels] += frame.Samples[sourceOffset + i];
                }
            }
        }

        private static double[] CreateHannWindow(int length)
        {
            double[] window = new double[length];
            double scale = 2.0 * Math.PI / length;
            for (int i = 0; i < length; i++)
            {
                window[i] = 0.5 * (1.0 - Math.Cos(scale * i));
            }

            return window;
        }

        private static double WrapPhase(double phase)
        {
            double twoPi = 2.0 * Math.PI;
            double wrapped = (phase + Math.PI) % twoPi;
            if (wrapped < 0)
            {
                wrapped += twoPi;
            }

            return wrapped - Math.PI;
        }

        private static int NextPowerOfTwo(int value)
        {
            int result = 1;
            while (result < value)
            {
                result <<= 1;
            }

            return result;
        }

        private static int PreviousPowerOfTwo(int value)
        {
            int result = 1;
            while ((result << 1) <= value)
            {
                result <<= 1;
            }

            return result;
        }

        private sealed class PhaseState
        {
            internal PhaseState(int channels, int fftSize, int halfSize)
            {
                Channels = channels;
                FftSize = fftSize;
                HalfSize = halfSize;
                int binCount = halfSize + 1;
                PreviousPhase = new double[channels][];
                PreviousOutputPhase = new double[channels][];
                for (int channel = 0; channel < channels; channel++)
                {
                    PreviousPhase[channel] = new double[binCount];
                    PreviousOutputPhase[channel] = new double[binCount];
                }

                CombinedMagnitude = new double[binCount];
                PreviousMagnitude = new double[binCount];
                CurrentMagnitude = new double[binCount];
                CurrentPhase = new double[binCount];
                OutputPhase = new double[binCount];
                PeakBins = new int[binCount];
                PeakForBin = new int[binCount];
            }

            internal int Channels { get; }
            internal int FftSize { get; }
            internal int HalfSize { get; }
            internal double[][] PreviousPhase { get; }
            internal double[][] PreviousOutputPhase { get; }
            internal double[] CombinedMagnitude { get; }
            internal double[] PreviousMagnitude { get; }
            internal double[] CurrentMagnitude { get; }
            internal double[] CurrentPhase { get; }
            internal double[] OutputPhase { get; }
            internal int[] PeakBins { get; }
            internal int[] PeakForBin { get; }
            internal bool HasPreviousFrame { get; set; }
            internal bool ResetPhase { get; set; }
        }

        private sealed class ProgressTracker
        {
            private readonly object gate = new();
            private readonly IProgress<double> progress;
            private readonly double totalWork;
            private double completed;
            private double lastReported;

            internal ProgressTracker(IProgress<double> progress, double totalWork)
            {
                this.progress = progress;
                this.totalWork = Math.Max(1.0, totalWork);
            }

            internal void Add(double workUnits)
            {
                if (workUnits <= 0)
                {
                    return;
                }

                double? reportValue = null;
                lock (gate)
                {
                    completed += workUnits;
                    double normalized = Math.Clamp(completed / totalWork, 0.0, 0.99);
                    if (normalized - lastReported >= 0.005)
                    {
                        lastReported = normalized;
                        reportValue = normalized;
                    }
                }

                if (reportValue.HasValue)
                {
                    progress.Report(reportValue.Value);
                }
            }

            internal void Complete()
            {
                lock (gate)
                {
                    lastReported = 1.0;
                    completed = totalWork;
                }

                progress.Report(1.0);
            }
        }
    }
}
