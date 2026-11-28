using ModularAudience.Audio.Midi;
using ModularAudience.Generators;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ModularAudience.Audio.Tests;

[TestClass]
public sealed class MidiEvolutionTests
{
    [TestMethod]
    public void EvolutionAmountStartsAtZeroEndsAtOneAndAcceleratesWithRate()
    {
        Assert.AreEqual(0.0, MidiEvolution.Amount(0.0, 2.0), 1e-9);
        Assert.AreEqual(1.0, MidiEvolution.Amount(1.0, 2.0), 1e-9);
        Assert.AreEqual(0.5, MidiEvolution.Amount(0.5, 0.0), 1e-9);
        Assert.IsTrue(MidiEvolution.Amount(0.5, 2.0) > 0.5);
        Assert.IsTrue(MidiEvolution.Amount(0.5, 4.0) > MidiEvolution.Amount(0.5, 2.0));
        Assert.AreEqual(
            MidiEvolution.Amount(0.5, 4.0),
            MidiEvolution.Amount(0.5, 10.0),
            1e-9);
    }

    [TestMethod]
    public void DiatonicShiftWrapsOctavesAndKeepsChromaticNotesValid()
    {
        Assert.AreEqual(62, MidiEvolution.ShiftDiatonic(60, 0, 1));
        Assert.AreEqual(64, MidiEvolution.ShiftDiatonic(60, 0, 2));
        Assert.AreEqual(59, MidiEvolution.ShiftDiatonic(60, 0, -1));
        Assert.AreEqual(72, MidiEvolution.ShiftDiatonic(60, 0, 7));
        Assert.AreEqual(62, MidiEvolution.ShiftDiatonic(61, 0, 1));
        Assert.AreEqual(127, MidiEvolution.ShiftDiatonic(127, 0, 4));
    }

    [TestMethod]
    public async Task GeneratorEvolutionIsDeterministicAndChangesMaterial()
    {
        MidiGenerationSettings settings = new()
        {
            Preset = MidiGenerationPreset.Default,
            NumberOfBars = 8,
            Seed = 1234,
            EvolutionRate = 0.0
        };
        MidiFileData baseline = await MidiGenerator.GenerateDefaultPresetAsync(settings);
        settings.EvolutionRate = 2.0;
        MidiFileData evolved = await MidiGenerator.GenerateDefaultPresetAsync(settings);
        MidiFileData evolvedAgain = await MidiGenerator.GenerateDefaultPresetAsync(settings);

        Assert.AreNotEqual(Signature(baseline), Signature(evolved));
        Assert.AreEqual(Signature(evolved), Signature(evolvedAgain));
        Assert.IsTrue(evolved.Tracks[0].Notes.Count > 0);
        Assert.IsTrue(evolved.Tracks[0].Notes.All(note =>
            note.StartTick >= 0
            && note.StartTick < settings.NumberOfBars * evolved.TicksPerBar
            && note.DurationTicks > 0));
    }

    [TestMethod]
    public async Task RemixTargetBarsAndEvolutionProduceRequestedLength()
    {
        MidiTrackData track = new() { Index = 0, Name = "Source" };
        for (int bar = 0; bar < 2; bar++)
        {
            for (int step = 0; step < 8; step++)
            {
                track.Notes.Add(new MidiNoteData
                {
                    NoteNumber = 60 + step % 3,
                    Channel = 0,
                    Velocity = 90,
                    StartTick = bar * 1920 + step * 240,
                    DurationTicks = 200
                });
            }
        }

        MidiFileData source = MidiFileData.CreateGenerated(
            [track],
            ticksPerQuarterNote: 480,
            defaultBpm: 120.0,
            timeSignatureNumerator: 4,
            timeSignatureDenominator: 4);
        MidiRemixSettings settings = new()
        {
            DenoiseFactor = 0.2f,
            PatternDerivationFactor = 0.5f,
            PatternRearrangementFactor = 0.25f,
            PatternMinLength = 2,
            PatternMaxLength = 4,
            DerivedPatternsPoolSize = 8,
            EvolutionRate = 2.0f,
            TargetBars = 8
        };
        MidiFileData remixed = await MidiRemixer.RemixAsync(source, settings, 0);
        MidiFileData remixedAgain = await MidiRemixer.RemixAsync(source, settings, 0);

        long targetTicks = settings.TargetBars * source.TicksPerBar;
        Assert.AreEqual(targetTicks, remixed.Tracks[0].LengthTicks);
        Assert.IsTrue(remixed.Tracks[0].Notes.Count > 0);
        Assert.IsTrue(remixed.Tracks[0].Notes.All(note => note.StartTick < targetTicks));
        Assert.IsTrue(remixed.Tracks[0].Notes.All(note => note.StartTick + note.DurationTicks <= targetTicks));
        Assert.AreEqual(Signature(remixed), Signature(remixedAgain));
    }

    private static string Signature(MidiFileData midi) => string.Join(
        ";",
        midi.Tracks.SelectMany(track => track.Notes.Select(note =>
            $"{track.Index}:{note.NoteNumber}:{note.StartTick}:{note.DurationTicks}:{note.Velocity}")));
}
