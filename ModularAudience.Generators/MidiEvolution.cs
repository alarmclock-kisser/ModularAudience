using ModularAudience.Audio.Midi;

namespace ModularAudience.Generators;

/// <summary>
/// Adds a progressive "evolution" pass to generated or remixed MIDI material.
/// The evolution rate is treated as the speed of an exponential approach;
/// <see cref="Amount"/> returns its normalized cumulative value over the
/// piece, so higher rates accumulate change faster.
/// </summary>
public static class MidiEvolution
{
    public const double MaximumRate = 4.0;

    private static readonly int[] MajorScale = [0, 2, 4, 5, 7, 9, 11];

    // Krumhansl-Kessler major-key profile. Used only as a best-effort tonic
    // estimate so remixes of arbitrary material can shift diatonically.
    private static readonly double[] MajorProfile =
        [6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88];

    /// <summary>
    /// Normalized cumulative evolution at <paramref name="progress"/> (0..1).
    /// The rate is an exponential velocity, so this is its normalized first
    /// integral: <c>(1 - e^(-rate * p)) / (1 - e^(-rate))</c>. A rate of zero
    /// is linear, low rates evolve almost linearly, and high rates reach most
    /// of their change earlier in the piece.
    /// </summary>
    public static double Amount(double progress, double rate)
    {
        if (!double.IsFinite(progress))
        {
            progress = 0.0;
        }

        progress = Math.Clamp(progress, 0.0, 1.0);
        if (!double.IsFinite(rate))
        {
            rate = 0.0;
        }

        rate = Math.Clamp(rate, 0.0, MaximumRate);
        if (rate <= 1e-9)
        {
            return progress;
        }

        return (1.0 - Math.Exp(-rate * progress)) / (1.0 - Math.Exp(-rate));
    }

    /// <summary>
    /// Estimates the tonic pitch class (0 = C) of the supplied melodic notes.
    /// Drum-channel notes are ignored. When no melodic notes exist, C is used.
    /// </summary>
    public static int DetectScaleRoot(IEnumerable<MidiNoteData> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        double[] weights = new double[12];
        bool hasMelodicNotes = false;
        foreach (MidiNoteData note in notes)
        {
            if (note.Channel == 9)
            {
                continue;
            }

            hasMelodicNotes = true;
            int pitchClass = ((note.NoteNumber % 12) + 12) % 12;
            weights[pitchClass] += Math.Max(1, note.DurationTicks);
        }

        if (!hasMelodicNotes)
        {
            return 0;
        }

        int bestRoot = 0;
        double bestScore = double.NegativeInfinity;
        for (int root = 0; root < 12; root++)
        {
            double score = 0.0;
            for (int interval = 0; interval < 12; interval++)
            {
                int pitchClass = (root + interval) % 12;
                score += weights[pitchClass] * MajorProfile[interval];
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestRoot = root;
            }
        }

        return bestRoot;
    }

    /// <summary>
    /// Shifts a note by a number of scale degrees in a major scale rooted at
    /// <paramref name="scaleRoot"/>. Notes outside the scale are shifted
    /// chromatically instead, so the result always remains a valid MIDI note.
    /// </summary>
    public static int ShiftDiatonic(int noteNumber, int scaleRoot, int degreeShift)
    {
        noteNumber = Math.Clamp(noteNumber, 0, 127);
        if (degreeShift == 0)
        {
            return noteNumber;
        }

        scaleRoot = ((scaleRoot % 12) + 12) % 12;
        int relative = noteNumber - scaleRoot;
        int octave = (int)Math.Floor(relative / 12.0);
        int semitone = relative - octave * 12;
        int degree = Array.IndexOf(MajorScale, semitone);
        if (degree < 0)
        {
            return Math.Clamp(noteNumber + degreeShift, 0, 127);
        }

        int shiftedDegree = degree + degreeShift;
        int octaveShift = (int)Math.Floor(shiftedDegree / 7.0);
        int wrappedDegree = shiftedDegree - octaveShift * 7;
        int shifted = scaleRoot + (octave + octaveShift) * 12 + MajorScale[wrappedDegree];
        return Math.Clamp(shifted, 0, 127);
    }

    /// <summary>
    /// Applies progressive variation to <paramref name="tracks"/>. Change is
    /// organized in four-bar segments: each segment can move to a nearby
    /// diatonic position, while individual notes receive small velocity,
    /// timing and duration variations. Sparse echoes and drop-outs add
    /// increasing density or space toward the end.
    /// </summary>
    public static void Apply(
        IReadOnlyList<MidiTrackData> tracks,
        double rate,
        long totalTicks,
        long ticksPerBar,
        int scaleRoot,
        Random random,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(random);
        if (tracks.Count == 0 || totalTicks <= 0)
        {
            return;
        }

        if (!double.IsFinite(rate))
        {
            rate = 0.0;
        }

        rate = Math.Clamp(rate, 0.0, MaximumRate);
        if (rate <= 1e-9)
        {
            return;
        }

        ticksPerBar = Math.Max(1, ticksPerBar);
        scaleRoot = ((scaleRoot % 12) + 12) % 12;
        long segmentTicks = Math.Max(ticksPerBar, ticksPerBar * 4);
        int segmentCount = (int)Math.Clamp(
            (totalTicks + segmentTicks - 1) / segmentTicks,
            1,
            4096);
        int[] transpositions = new int[segmentCount];
        for (int segment = 0; segment < segmentCount; segment++)
        {
            double progress = (segment + 0.5) / segmentCount;
            double amount = Amount(progress, rate);
            if (amount > 0.05 && random.NextDouble() < amount * 0.6)
            {
                int shift = random.Next(4) switch
                {
                    0 => -2,
                    1 => -1,
                    2 => 1,
                    _ => 2
                };
                if (random.NextDouble() < 0.12)
                {
                    shift = random.Next(2) == 0 ? 7 : -7;
                }

                transpositions[segment] = shift;
            }
        }

        foreach (MidiTrackData track in tracks)
        {
            if (track.Notes.Count == 0)
            {
                continue;
            }

            List<MidiNoteData> source = track.Notes;
            List<MidiNoteData> evolved = new(source.Count);
            List<MidiNoteData> echoes = [];
            for (int index = 0; index < source.Count; index++)
            {
                if ((index & 255) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                MidiNoteData note = source[index];
                double progress = Math.Clamp(
                    (note.StartTick + Math.Max(1, note.DurationTicks) / 2.0) / totalTicks,
                    0.0,
                    1.0);
                double amount = Amount(progress, rate);
                if (amount <= 0.0)
                {
                    evolved.Add(Clone(note, note.NoteNumber, note.StartTick, note.DurationTicks, note.Velocity));
                    continue;
                }

                int segment = (int)Math.Clamp(note.StartTick / segmentTicks, 0, transpositions.Length - 1);
                int transpose = note.Channel == 9 ? 0 : transpositions[segment];
                int noteNumber = transpose == 0
                    ? note.NoteNumber
                    : ShiftDiatonic(note.NoteNumber, scaleRoot, transpose);
                long startTick = Math.Clamp(note.StartTick, 0, Math.Max(0, totalTicks - 1));
                long durationTicks = Math.Max(1, note.DurationTicks);
                int velocity = note.Velocity;

                if (random.NextDouble() < amount * 0.55)
                {
                    velocity = Math.Clamp(
                        velocity + (int)Math.Round((random.NextDouble() * 2.0 - 1.0) * 22.0 * amount),
                        1,
                        127);
                }

                if (random.NextDouble() < amount * 0.25)
                {
                    double durationFactor = 1.0 + (random.NextDouble() * 2.0 - 1.0) * 0.25 * amount;
                    durationTicks = Math.Max(1, (long)Math.Round(durationTicks * durationFactor));
                }

                if (random.NextDouble() < amount * 0.15)
                {
                    long jitter = Math.Max(1, ticksPerBar / 64);
                    startTick = Math.Clamp(
                        startTick + (long)Math.Round((random.NextDouble() * 2.0 - 1.0) * jitter * amount),
                        0,
                        Math.Max(0, totalTicks - 1));
                }

                if (random.NextDouble() < amount * 0.03)
                {
                    continue;
                }

                durationTicks = Math.Min(durationTicks, Math.Max(1, totalTicks - startTick));
                evolved.Add(Clone(note, noteNumber, startTick, durationTicks, velocity));

                if (note.Channel != 9
                    && amount > 0.2
                    && random.NextDouble() < amount * 0.04)
                {
                    int echoShift = random.Next(2) == 0 ? 2 : 4;
                    long echoStart = startTick + Math.Max(1, durationTicks / 2);
                    if (echoStart < totalTicks)
                    {
                        long echoDuration = Math.Max(1, durationTicks / 2);
                        echoDuration = Math.Min(echoDuration, Math.Max(1, totalTicks - echoStart));
                        echoes.Add(new MidiNoteData
                        {
                            NoteNumber = ShiftDiatonic(noteNumber, scaleRoot, echoShift),
                            Channel = note.Channel,
                            Velocity = Math.Clamp((int)Math.Round(velocity * 0.45), 1, 127),
                            StartTick = echoStart,
                            DurationTicks = echoDuration
                        });
                    }
                }
            }

            evolved.AddRange(echoes);
            evolved.Sort(static (left, right) =>
            {
                int tickComparison = left.StartTick.CompareTo(right.StartTick);
                return tickComparison != 0
                    ? tickComparison
                    : left.NoteNumber.CompareTo(right.NoteNumber);
            });
            track.Notes.Clear();
            track.Notes.AddRange(evolved);
        }
    }

    private static MidiNoteData Clone(
        MidiNoteData source,
        int noteNumber,
        long startTick,
        long durationTicks,
        int velocity) => new()
        {
            NoteNumber = Math.Clamp(noteNumber, 0, 127),
            Channel = Math.Clamp(source.Channel, 0, 15),
            Velocity = Math.Clamp(velocity, 1, 127),
            StartTick = Math.Max(0, startTick),
            DurationTicks = Math.Max(1, durationTicks)
        };
}
