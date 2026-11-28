using ModularAudience.Audio.Midi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ModularAudience.Generators
{
    public static class MidiRemixer
    {
        public static async Task<MidiFileData> RemixAsync(
            MidiFileData midiFileData,
            MidiRemixSettings settings,
            int? trackIndex = 0,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(midiFileData);
            ArgumentNullException.ThrowIfNull(settings);
            MidiTrackData sourceTrack = FindTrack(midiFileData, trackIndex);
            MidiRemixSettings normalized = NormalizeSettings(settings);
            return await Task.Run(
                () => RemixTrack(midiFileData, sourceTrack, normalized, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        private static MidiTrackData FindTrack(MidiFileData midi, int? trackIndex)
        {
            if (midi.Tracks.Count == 0)
            {
                throw new InvalidOperationException("The MIDI file does not contain any tracks.");
            }

            return trackIndex.HasValue
                ? midi.Tracks.FirstOrDefault(track => track.Index == trackIndex.Value)
                    ?? throw new ArgumentOutOfRangeException(nameof(trackIndex), "The requested MIDI track ID was not found.")
                : midi.Tracks[0];
        }

        private static MidiRemixSettings NormalizeSettings(MidiRemixSettings source) => new()
        {
            DenoiseFactor = Math.Clamp(source.DenoiseFactor, 0f, 1f),
            FrequencyShift = Math.Clamp(source.FrequencyShift, -4f, 4f),
            TempoShift = Math.Clamp(source.TempoShift, -0.95f, 4f),
            PatternDerivationFactor = Math.Clamp(source.PatternDerivationFactor, 0f, 1f),
            PatternRearrangementFactor = Math.Clamp(source.PatternRearrangementFactor, 0f, 1f),
            PatternMinLength = Math.Clamp(source.PatternMinLength, 1, 128),
            PatternMaxLength = Math.Clamp(Math.Max(source.PatternMinLength, source.PatternMaxLength), 1, 256),
            DerivedPatternsPoolSize = Math.Clamp(source.DerivedPatternsPoolSize, 1, 128),
            EvolutionRate = Math.Clamp(source.EvolutionRate, 0f, (float)MidiEvolution.MaximumRate),
            TargetBars = Math.Clamp(source.TargetBars, 0, 1024)
        };

        private static MidiFileData RemixTrack(
            MidiFileData source,
            MidiTrackData track,
            MidiRemixSettings settings,
            CancellationToken cancellationToken)
        {
            List<MidiNoteData> notes = track.Notes.OrderBy(note => note.StartTick).ToList();
            if (notes.Count == 0)
            {
                MidiTrackData emptyTrack = new() { Index = track.Index, Name = track.Name };
                emptyTrack.ExtendLengthTo(settings.TargetBars > 0 ? settings.TargetBars * source.TicksPerBar : 0);
                return MidiFileData.CreateGenerated(
                    [emptyTrack],
                    source.TicksPerQuarterNote,
                    source.DefaultBpm * (1f + settings.TempoShift),
                    pitchFrequency: ShiftFrequency(source.PitchFrequency, settings.FrequencyShift),
                    timeSignatureNumerator: source.TimeSignatureNumerator,
                    timeSignatureDenominator: source.TimeSignatureDenominator);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Random random = new(StableSeed(notes, settings));
            int scaleRoot = MidiEvolution.DetectScaleRoot(notes);
            List<Pattern> patterns = DetectPatterns(notes, settings.PatternMinLength, settings.PatternMaxLength);
            List<Pattern> pool = patterns.SelectMany(pattern => DerivePatterns(pattern, settings, random)).ToList();
            List<Pattern> sequence = ArrangePatterns(patterns, pool, settings, random);
            long targetTicks = settings.TargetBars > 0 ? settings.TargetBars * source.TicksPerBar : 0;
            List<MidiNoteData> remixedNotes = RenderPatterns(sequence, settings, random, targetTicks);
            MidiTrackData resultTrack = new() { Index = track.Index, Name = string.IsNullOrWhiteSpace(track.Name) ? "Remixed" : $"{track.Name} - Remix" };
            resultTrack.Notes.AddRange(remixedNotes);
            long noteEnd = remixedNotes.Count == 0
                ? 0
                : remixedNotes.Max(note => note.StartTick + note.DurationTicks);
            long evolutionTicks = targetTicks > 0 ? targetTicks : noteEnd;
            if (settings.EvolutionRate > 0f && evolutionTicks > 0)
            {
                MidiEvolution.Apply(
                    [resultTrack],
                    settings.EvolutionRate,
                    evolutionTicks,
                    source.TicksPerBar,
                    scaleRoot,
                    random,
                    cancellationToken);
                noteEnd = resultTrack.Notes.Count == 0
                    ? 0
                    : resultTrack.Notes.Max(note => note.StartTick + note.DurationTicks);
            }

            resultTrack.ExtendLengthTo(Math.Max(noteEnd, targetTicks));
            double tempo = Math.Clamp(source.DefaultBpm * (1.0 + settings.TempoShift), 20.0, 400.0);
            return MidiFileData.CreateGenerated(
                [resultTrack],
                source.TicksPerQuarterNote,
                tempo,
                source.FilePath,
                ShiftFrequency(source.PitchFrequency, settings.FrequencyShift),
                source.TimeSignatureNumerator,
                source.TimeSignatureDenominator);
        }

        private static List<Pattern> DetectPatterns(List<MidiNoteData> notes, int minLength, int maxLength)
        {
            List<Pattern> result = [];
            int index = 0;
            while (index < notes.Count)
            {
                int length = Math.Min(maxLength, notes.Count - index);
                if (length < minLength)
                {
                    result.Add(CreatePattern(notes[index..], index));
                    break;
                }

                int candidateLength = FindRepeatingLength(notes, index, length, minLength);
                result.Add(CreatePattern(notes.GetRange(index, candidateLength), index));
                index += candidateLength;
            }

            return result;
        }

        private static int FindRepeatingLength(List<MidiNoteData> notes, int start, int maxLength, int minLength)
        {
            for (int length = minLength; length <= maxLength / 2; length++)
            {
                if (start + length * 2 > notes.Count)
                {
                    break;
                }

                bool same = true;
                for (int offset = 0; offset < length; offset++)
                {
                    MidiNoteData first = notes[start + offset];
                    MidiNoteData second = notes[start + length + offset];
                    if (first.NoteNumber - notes[start].NoteNumber != second.NoteNumber - notes[start + length].NoteNumber || first.DurationTicks != second.DurationTicks)
                    {
                        same = false;
                        break;
                    }
                }

                if (same)
                {
                    return length;
                }
            }

            return maxLength;
        }

        private static List<Pattern> DerivePatterns(Pattern source, MidiRemixSettings settings, Random random)
        {
            List<Pattern> result = [source];
            int count = Math.Max(0, (int)Math.Round(settings.DerivedPatternsPoolSize * settings.PatternDerivationFactor));
            for (int index = 0; index < count; index++)
            {
                int transpose = random.Next(-7, 8);
                List<MidiNoteData> notes = source.Notes.Select(note => CloneNote(note, note.NoteNumber + transpose, note.StartTick, note.DurationTicks, note.Velocity)).ToList();
                if (random.NextDouble() < settings.PatternDerivationFactor)
                {
                    notes.Reverse();
                    notes = RebasePattern(notes);
                }

                Pattern derived = new(notes, source.SourceIndex);
                if (!result.Any(existing => PatternEquals(existing, derived)))
                {
                    result.Add(derived);
                }
            }

            return result;
        }

        private static List<Pattern> ArrangePatterns(List<Pattern> original, List<Pattern> pool, MidiRemixSettings settings, Random random)
        {
            List<Pattern> result = [];
            for (int index = 0; index < original.Count; index++)
            {
                Pattern pattern = original[index];
                double evolution = settings.EvolutionRate > 0f
                    ? MidiEvolution.Amount(
                        original.Count <= 1 ? 1.0 : index / (double)(original.Count - 1),
                        settings.EvolutionRate)
                    : 0.0;
                double selectionChance = Math.Clamp(
                    settings.DenoiseFactor * settings.PatternDerivationFactor * (1.0 + evolution * 1.5),
                    0.0,
                    1.0);
                Pattern selected = random.NextDouble() < selectionChance
                    ? pool.Where(candidate => candidate.Notes.Count == pattern.Notes.Count).OrderBy(_ => random.Next()).FirstOrDefault() ?? pattern
                    : pattern;
                result.Add(selected);
            }

            if (settings.PatternRearrangementFactor > 0)
            {
                double evolutionBoost = settings.EvolutionRate > 0f
                    ? 1.0 + settings.EvolutionRate * 0.25
                    : 1.0;
                int swaps = (int)Math.Round(result.Count * settings.PatternRearrangementFactor * evolutionBoost);
                swaps = Math.Min(swaps, Math.Max(0, result.Count * 2));
                for (int index = 0; index < swaps; index++)
                {
                    int first = random.Next(result.Count);
                    int second = random.Next(result.Count);
                    (result[first], result[second]) = (result[second], result[first]);
                }
            }

            return result;
        }

        private static List<MidiNoteData> RenderPatterns(
            List<Pattern> patterns,
            MidiRemixSettings settings,
            Random random,
            long targetTicks)
        {
            List<MidiNoteData> result = [];
            if (patterns.Count == 0)
            {
                return result;
            }

            double timeScale = 1.0 / (1.0 + settings.TempoShift);
            long PatternLength(Pattern pattern) => pattern.Notes.Count == 0
                ? 1
                : Math.Max(1, (long)Math.Round(
                    pattern.Notes.Max(note => note.StartTick + note.DurationTicks) * timeScale));
            long cursor = 0;
            int cycle = 0;
            while (true)
            {
                bool reachedTarget = false;
                foreach (Pattern pattern in patterns)
                {
                    long patternLength = PatternLength(pattern);
                    foreach (MidiNoteData note in pattern.Notes)
                    {
                        long noteStart = cursor + (long)Math.Round(note.StartTick * timeScale);
                        if (targetTicks > 0 && noteStart >= targetTicks)
                        {
                            continue;
                        }

                        long duration = Math.Max(1, (long)Math.Round(note.DurationTicks * timeScale));
                        if (targetTicks > 0)
                        {
                            duration = Math.Min(duration, Math.Max(1, targetTicks - noteStart));
                        }

                        bool preserve = random.NextDouble() > settings.DenoiseFactor;
                        int velocity = preserve ? note.Velocity : Math.Clamp(note.Velocity + random.Next(-12, 13), 1, 127);
                        result.Add(CloneNote(note, note.NoteNumber, noteStart, duration, velocity));
                    }

                    cursor += patternLength;
                    if (targetTicks > 0 && cursor >= targetTicks)
                    {
                        reachedTarget = true;
                        break;
                    }
                }

                if (targetTicks <= 0 || reachedTarget || cycle++ > 4096)
                {
                    break;
                }
            }

            return result;
        }

        private static Pattern CreatePattern(IEnumerable<MidiNoteData> notes, int sourceIndex)
        {
            List<MidiNoteData> ordered = notes.OrderBy(note => note.StartTick).ToList();
            return new Pattern(RebasePattern(ordered), sourceIndex);
        }

        private static MidiNoteData CloneNote(MidiNoteData source, int noteNumber, long startTick, long duration, int velocity) => new()
        {
            NoteNumber = Math.Clamp(noteNumber, 0, 127),
            Channel = source.Channel,
            Velocity = Math.Clamp(velocity, 1, 127),
            StartTick = Math.Max(0, startTick),
            DurationTicks = Math.Max(1, duration)
        };

        private static List<MidiNoteData> RebasePattern(List<MidiNoteData> notes)
        {
            long start = notes.Min(note => note.StartTick);
            return notes.Select(note => CloneNote(note, note.NoteNumber, note.StartTick - start, note.DurationTicks, note.Velocity)).ToList();
        }

        private static bool PatternEquals(Pattern left, Pattern right) => left.Notes.Count == right.Notes.Count && left.Notes.Zip(right.Notes).All(pair => pair.First.NoteNumber == pair.Second.NoteNumber && pair.First.DurationTicks == pair.Second.DurationTicks);

        private static double ShiftFrequency(double frequency, float shift) => Math.Clamp(frequency * Math.Pow(2.0, shift), 1.0, 1000.0);

        private static int StableSeed(List<MidiNoteData> notes, MidiRemixSettings settings)
        {
            int seed = HashCode.Combine(
                notes.Count,
                settings.PatternMinLength,
                settings.PatternMaxLength,
                settings.DerivedPatternsPoolSize);
            return settings.EvolutionRate > 0f || settings.TargetBars > 0
                ? HashCode.Combine(seed, settings.EvolutionRate, settings.TargetBars)
                : seed;
        }

        private sealed record Pattern(List<MidiNoteData> Notes, int SourceIndex);

    }



    public class MidiRemixSettings
    {
        /// <summary>
        /// Determines how much of the original MIDI file's content is preserved in the remix. A value of 0.0 means the remix will closely follow the original, while a value of 1.0 means the remix will be completely different.
        /// </summary>
        public float DenoiseFactor { get; set; } = 0.8f;

        /// <summary>
        /// Determines the amount of frequency shift applied to the remix. A value of 0.0 means no frequency shift, while a value of 1.0 means double frequency scaling, can also be negative.
        /// </summary>
        public float FrequencyShift { get; set; } = 0.0f;

        /// <summary>
        /// Determines the amount of tempo shift applied to the remix. A value of 0.0 means no tempo shift, while a value of 1.0 means double tempo scaling, can also be negative.
        /// </summary>
        public float TempoShift { get; set; } = 0.0f;

        /// <summary>
        /// Determines the amount of pattern derivation applied to the remix. 0.0 means recognised patterns will be preserved, while 1.0 means patterns will be derived strongly.
        /// </summary>
        public float PatternDerivationFactor { get; set; } = 0.5f;

        /// <summary>
        /// Determines the amount of pattern rearrangement applied to the remix. 0.0 means recognised pattern orders will be preserved, while 1.0 means patterns will be rearranged in a completely different order.
        /// </summary>
        public float PatternRearrangementFactor { get; set; } = 0.25f;

        /// <summary>
        /// Determines the minimum length of patterns to be considered.
        /// </summary>
        public int PatternMinLength { get; set; } = 4;

        /// <summary>
        /// Determines the maximum length of patterns to be considered.
        /// </summary>
        public int PatternMaxLength { get; set; } = 16;

        /// <summary>
        /// Determines the size of the pool of derived patterns to be used in the remix. Higher values mean more possible patterns will be created and chosen randomly from.
        /// </summary>
        public int DerivedPatternsPoolSize { get; set; } = 16;

        /// <summary>
        /// Controls how strongly the remix evolves from start to finish. 0 keeps
        /// the arrangement static; higher values (up to 4) change the later
        /// material faster.
        /// </summary>
        public float EvolutionRate { get; set; } = 0.0f;

        /// <summary>
        /// Requested length of the remix in bars. 0 keeps the natural length of
        /// the rendered pattern sequence; a positive value repeats or trims the
        /// sequence to the requested length.
        /// </summary>
        public int TargetBars { get; set; } = 0;
    }
}
