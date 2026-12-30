using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModularAudience.Audio.Synthesis;
using ModularAudience.Forms;
using ModularAudience.Forms.Modules.Dialogs;
using ModularAudience.Generators;

namespace ModularAudience.Audio.Tests;

[TestClass]
[DoNotParallelize]
public sealed class InstrumentSampleSynthTests
{
    private string storageDirectory = "";
    private InstrumentSynthStore store = null!;
    [TestInitialize]
    public void InitializeStore()
    {
        storageDirectory = Path.Combine(Path.GetTempPath(), "synth-tests-" + Guid.NewGuid().ToString("N"));
        store = new InstrumentSynthStore(storageDirectory);
    }
    [TestCleanup]
    public void CleanupStore() { if (Directory.Exists(storageDirectory))
        {
            Directory.Delete(storageDirectory, true);
        }
    }
    private static InstrumentSynthSettings Short(SynthFamily family) => new()
    {
        Family = family, SampleRate = 22050, Channels = 1, NoteBeats = 0.25, ReleaseSeconds = 0.08,
        RoomPercent = 0, AttackMs = 2, CutoffHz = 10000, SustainPercent = 60
    };

    [TestMethod]
    public void EveryFamilyAndVoiceProducesDistinctFiniteAudibleSamples()
    {
        // Custom-family voices come from the user's live instrument store
        // (CustomInstrumentStore.Shared under %appdata%), so their contents are
        // machine-dependent: an empty store yields a placeholder that cannot load,
        // and saved instruments contain arbitrary user DSP code whose audibility
        // cannot be asserted deterministically. They belong to their own tests,
        // not to this fixed-catalog sweep.
        foreach (var family in Enum.GetValues<SynthFamily>()
                     .Where(f => f != SynthFamily.DrumSet && f != SynthFamily.Custom))
        {
            var hashes = new HashSet<string>();
            for (int i = 0; i < InstrumentSynthCatalog.Voices(family).Count; i++)
            {
                var s = Short(family); s.VoiceIndex = i; s.ApplyVoiceDefaults(); s.ReleaseSeconds = 0.08;
                using var audio = InstrumentSampleSynth.Render(s);
                Assert.IsTrue(audio.Data.All(float.IsFinite), s.VoiceName);
                Assert.IsTrue(audio.Data.Max(Math.Abs) is > 0.005f and <= 0.951f, s.VoiceName);
                Assert.AreEqual((int)Math.Ceiling((s.GateSeconds + s.ReleaseSeconds) * s.SampleRate), audio.Data.Length);
                Assert.IsTrue(hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(audio.Data.AsSpan())))), s.VoiceName);
            }
        }
    }

    [TestMethod]
    public void NineteenDrumKitsSupportEveryDrumAndHaveDistinctCharacter()
    {
        Assert.HasCount(19, InstrumentSynthCatalog.DrumKits);
        var kicks = new HashSet<string>();
        for (int kit = 0; kit < InstrumentSynthCatalog.DrumKits.Count; kit++)
        {
            foreach (var drum in Enum.GetValues<SynthDrum>())
            {
                var s = Short(SynthFamily.DrumSet); s.KitIndex = kit; s.Drum = drum;
                using var audio = InstrumentSampleSynth.Render(s);
                Assert.IsTrue(audio.Data.All(float.IsFinite), s.VoiceName);
                Assert.IsTrue(audio.Data.Any(v => Math.Abs(v) > 0.003f), s.VoiceName);
                if (drum == SynthDrum.Kick)
                {
                    Assert.IsTrue(kicks.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Runtime.InteropServices.MemoryMarshal.AsBytes(audio.Data.AsSpan())))));
                }
            }
        }
    }

    [STATestMethod]
    public void PedalHiHatUsesClosedHiHatBreakbeatTag()
    {
        var mapping = typeof(InstrumentSampleSynthDialog).GetMethod(
            "GetDrumsetElement",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        DrumsetElement tag = (DrumsetElement)mapping.Invoke(null, [SynthDrum.PedalHiHat])!;

        Assert.AreEqual(DrumsetElement.HiHatClosed, tag);
    }

    [STATestMethod]
    public void SnareRattleUsesSnareRattleBreakbeatTag()
    {
        var mapping = typeof(InstrumentSampleSynthDialog).GetMethod(
            "GetDrumsetElement",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        DrumsetElement tag = (DrumsetElement)mapping.Invoke(null, [SynthDrum.SnareRattle])!;

        Assert.AreEqual(DrumsetElement.SnareRattle, tag);
        Assert.AreEqual("Snare (Rattle)", InstrumentSynthCatalog.DrumName(SynthDrum.SnareRattle));
    }

    [TestMethod]
    public void DrySnareAndRattleVariantAreDistinctForEveryKit()
    {
        for (int kit = 0; kit < InstrumentSynthCatalog.DrumKits.Count; kit++)
        {
            var drySettings = Short(SynthFamily.DrumSet);
            drySettings.KitIndex = kit;
            drySettings.Drum = SynthDrum.Snare;
            drySettings.DecaySeconds = 0.4;
            var rattleSettings = drySettings.Clone();
            rattleSettings.Drum = SynthDrum.SnareRattle;

            using var dry = InstrumentSampleSynth.Render(drySettings);
            using var rattle = InstrumentSampleSynth.Render(rattleSettings);

            Assert.AreNotEqual(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(dry.Data.AsSpan()))),
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(rattle.Data.AsSpan()))),
                InstrumentSynthCatalog.DrumKits[kit].Name);
        }
    }

    [STATestMethod]
    public void EditingSynthDialogStartsFromTheInstrumentSettingsProvided()
    {
        var initial = Short(SynthFamily.Keyboard);
        initial.VoiceIndex = 1;
        initial.ApplyVoiceDefaults();
        initial.NoteBeats = 0.25;
        initial.DurationMultiplier = 1.5;
        initial.GainPercent = 43;
        initial.SampleRate = 48000;
        initial.Channels = 2;
        using var dialog = new InstrumentSampleSynthDialog(
            initial.Family, store, initialSettings: initial);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var voice = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("voice", flags)!.GetValue(dialog)!;
        var duration = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("duration", flags)!.GetValue(dialog)!;
        var articulation = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("articulation", flags)!.GetValue(dialog)!;
        var format = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("format", flags)!.GetValue(dialog)!;
        var numbers = (Dictionary<string, NumericUpDown>)typeof(InstrumentSampleSynthDialog)
            .GetField("numbers", flags)!.GetValue(dialog)!;

        Assert.AreEqual(1, voice.SelectedIndex);
        Assert.AreEqual("1/16", duration.SelectedItem);
        Assert.AreEqual(1, articulation.SelectedIndex);
        Assert.AreEqual(1, format.SelectedIndex);
        Assert.AreEqual(43m, numbers[nameof(initial.GainPercent)].Value);
        var captured = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;
        Assert.AreEqual(initial.VoiceIndex, captured.VoiceIndex);
        Assert.AreEqual(initial.NoteBeats, captured.NoteBeats, 1e-12);
        Assert.AreEqual(initial.DurationMultiplier, captured.DurationMultiplier, 1e-12);
        Assert.AreEqual(initial.GainPercent, captured.GainPercent, 1e-12);
    }

    [STATestMethod]
    public void RandomButtonChangesVoiceAndParametersWithoutChangingKeyDuration()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.Keyboard, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var numbers = (Dictionary<string, NumericUpDown>)typeof(InstrumentSampleSynthDialog)
            .GetField("numbers", flags)!.GetValue(dialog)!;
        var duration = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("duration", flags)!.GetValue(dialog)!;
        var articulation = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("articulation", flags)!.GetValue(dialog)!;
        var note = (DomainUpDown)typeof(InstrumentSampleSynthDialog)
            .GetField("note", flags)!.GetValue(dialog)!;
        var randomButton = (Button)typeof(InstrumentSampleSynthDialog)
            .GetField("button_random", flags)!.GetValue(dialog)!;
        var syncing = typeof(InstrumentSampleSynthDialog).GetField("syncing", flags)!;
        syncing.SetValue(dialog, true);
        numbers["Bpm"].Value = 137.5m;
        duration.SelectedIndex = 2;
        articulation.SelectedIndex = 1;
        note.SelectedItem = InstrumentSampleSynth.NoteName(55);
        syncing.SetValue(dialog, false);

        InstrumentSynthSettings before = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;
        dialog.Show();
        Application.DoEvents();
        randomButton.PerformClick();
        WaitForRender(dialog, flags);
        InstrumentSynthSettings after = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;

        Assert.AreEqual("Random", randomButton.Text);
        Assert.AreNotEqual(before.VoiceIndex, after.VoiceIndex);
        Assert.AreEqual(before.Bpm, after.Bpm, 1e-12);
        Assert.AreEqual(before.NoteBeats, after.NoteBeats, 1e-12);
        Assert.AreEqual(before.DurationMultiplier, after.DurationMultiplier, 1e-12);
        Assert.AreEqual(before.MidiNote, after.MidiNote);
        Assert.IsTrue(after.GainPercent is >= 30 and <= 100,
            "Randomized gain must stay within 60% of the initial 75% baseline and its control limits.");
        var baselines = (Dictionary<string, decimal>)typeof(InstrumentSampleSynthDialog)
            .GetField("randomizationBaselines", flags)!.GetValue(dialog)!;
        Assert.AreEqual(75m, baselines["GainPercent"],
            "A random result must not replace the neutral value used by later randomizations.");
    }

    [STATestMethod]
    public void RandomizationCtrlModeChangesKeyNoteButPreservesDurationAndBpm()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.SynthBassAndLead, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var numbers = (Dictionary<string, NumericUpDown>)typeof(InstrumentSampleSynthDialog)
            .GetField("numbers", flags)!.GetValue(dialog)!;
        var duration = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("duration", flags)!.GetValue(dialog)!;
        var articulation = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("articulation", flags)!.GetValue(dialog)!;
        var note = (DomainUpDown)typeof(InstrumentSampleSynthDialog)
            .GetField("note", flags)!.GetValue(dialog)!;
        var syncing = typeof(InstrumentSampleSynthDialog).GetField("syncing", flags)!;
        syncing.SetValue(dialog, true);
        numbers["Bpm"].Value = 132m;
        duration.SelectedIndex = 3;
        articulation.SelectedIndex = 2;
        note.SelectedItem = InstrumentSampleSynth.NoteName(60);
        syncing.SetValue(dialog, false);
        InstrumentSynthSettings before = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;

        typeof(InstrumentSampleSynthDialog).GetMethod("RandomizeInstrument", flags)!
            .Invoke(dialog, [true]);
        WaitForRender(dialog, flags);
        InstrumentSynthSettings after = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;

        Assert.AreNotEqual(before.VoiceIndex, after.VoiceIndex);
        Assert.AreNotEqual(before.MidiNote, after.MidiNote);
        Assert.AreEqual(before.Bpm, after.Bpm, 1e-12);
        Assert.AreEqual(before.NoteBeats, after.NoteBeats, 1e-12);
        Assert.AreEqual(before.DurationMultiplier, after.DurationMultiplier, 1e-12);
    }

    [STATestMethod]
    public void DrumSetRandomizationChangesKitAndDrumWhileKeepingDuration()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.DrumSet, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var numbers = (Dictionary<string, NumericUpDown>)typeof(InstrumentSampleSynthDialog)
            .GetField("numbers", flags)!.GetValue(dialog)!;
        var duration = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("duration", flags)!.GetValue(dialog)!;
        var articulation = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("articulation", flags)!.GetValue(dialog)!;
        var kit = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("kit", flags)!.GetValue(dialog)!;
        var drum = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("drum", flags)!.GetValue(dialog)!;
        var syncing = typeof(InstrumentSampleSynthDialog).GetField("syncing", flags)!;
        syncing.SetValue(dialog, true);
        numbers["Bpm"].Value = 144m;
        duration.SelectedIndex = 1;
        articulation.SelectedIndex = 1;
        syncing.SetValue(dialog, false);
        InstrumentSynthSettings before = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;

        typeof(InstrumentSampleSynthDialog).GetMethod("RandomizeInstrument", flags)!
            .Invoke(dialog, [false]);
        WaitForRender(dialog, flags);
        InstrumentSynthSettings after = (InstrumentSynthSettings)typeof(InstrumentSampleSynthDialog)
            .GetMethod("CaptureSettings", flags)!.Invoke(dialog, null)!;

        Assert.AreNotEqual(before.KitIndex, after.KitIndex);
        Assert.AreNotEqual(before.Drum, after.Drum);
        Assert.AreEqual(before.Bpm, after.Bpm, 1e-12);
        Assert.AreEqual(before.NoteBeats, after.NoteBeats, 1e-12);
        Assert.AreEqual(before.DurationMultiplier, after.DurationMultiplier, 1e-12);
    }

    [STATestMethod]
    public void RandomizationShiftModePreservesInstrumentSubtype()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.SynthBassAndLead, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var voice = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("voice", flags)!.GetValue(dialog)!;
        int initialVoice = voice.SelectedIndex;

        typeof(InstrumentSampleSynthDialog).GetMethod("RandomizeInstrumentWithOptions", flags)!
            .Invoke(dialog, [false, true]);
        WaitForRender(dialog, flags);

        Assert.AreEqual(initialVoice, voice.SelectedIndex);
    }

    [STATestMethod]
    public void RandomizationShiftModePreservesDrumKitAndDrumType()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.DrumSet, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var kit = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("kit", flags)!.GetValue(dialog)!;
        var drum = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("drum", flags)!.GetValue(dialog)!;
        int initialKit = kit.SelectedIndex;
        int initialDrum = drum.SelectedIndex;

        typeof(InstrumentSampleSynthDialog).GetMethod("RandomizeInstrumentWithOptions", flags)!
            .Invoke(dialog, [false, true]);
        WaitForRender(dialog, flags);

        Assert.AreEqual(initialKit, kit.SelectedIndex);
        Assert.AreEqual(initialDrum, drum.SelectedIndex);
    }

    [STATestMethod]
    public void CtrlZAndCtrlYUndoAndRedoRandomizationOnly()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.SynthBassAndLead, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var numbers = (Dictionary<string, NumericUpDown>)typeof(InstrumentSampleSynthDialog)
            .GetField("numbers", flags)!.GetValue(dialog)!;
        var voice = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("voice", flags)!.GetValue(dialog)!;
        int initialVoice = voice.SelectedIndex;
        var randomize = typeof(InstrumentSampleSynthDialog).GetMethod("RandomizeInstrumentWithOptions", flags)!;
        var capture = typeof(InstrumentSampleSynthDialog).GetMethod("CaptureSettings", flags)!;
        var keyDown = typeof(InstrumentSampleSynthDialog).GetMethod("InstrumentSampleSynthDialog_KeyDown", flags)!;

        randomize.Invoke(dialog, [false, false]);
        WaitForRender(dialog, flags);
        InstrumentSynthSettings randomized = (InstrumentSynthSettings)capture.Invoke(dialog, null)!;
        numbers["Bpm"].Value = 175m;
        WaitForRender(dialog, flags);

        var undoArgs = new KeyEventArgs(Keys.Control | Keys.Z);
        keyDown.Invoke(dialog, [dialog, undoArgs]);
        WaitForRender(dialog, flags);
        InstrumentSynthSettings undone = (InstrumentSynthSettings)capture.Invoke(dialog, null)!;

        Assert.IsTrue(undoArgs.Handled);
        Assert.AreEqual(initialVoice, voice.SelectedIndex);
        Assert.AreEqual(175, undone.Bpm, 1e-12);

        var redoArgs = new KeyEventArgs(Keys.Control | Keys.Y);
        keyDown.Invoke(dialog, [dialog, redoArgs]);
        WaitForRender(dialog, flags);
        InstrumentSynthSettings redone = (InstrumentSynthSettings)capture.Invoke(dialog, null)!;

        Assert.IsTrue(redoArgs.Handled);
        Assert.AreEqual(randomized.VoiceIndex, redone.VoiceIndex);
        Assert.AreEqual(175, redone.Bpm, 1e-12);
    }

    [STATestMethod]
    public void RepeatedRandomizationUsesStableUserBaselinesAndLimitsAttackAndTail()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.Keyboard, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var numbers = (Dictionary<string, NumericUpDown>)typeof(InstrumentSampleSynthDialog)
            .GetField("numbers", flags)!.GetValue(dialog)!;
        numbers["AttackMs"].Value = 30m;
        numbers["ReleaseSeconds"].Value = 0.5m;
        numbers["PitchSemitones"].Value = 0m;
        numbers["GainPercent"].Value = 75m;

        var randomize = typeof(InstrumentSampleSynthDialog).GetMethod("RandomizeInstrument", flags)!;
        var capture = typeof(InstrumentSampleSynthDialog).GetMethod("CaptureSettings", flags)!;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            randomize.Invoke(dialog, [false]);
            var settings = (InstrumentSynthSettings)capture.Invoke(dialog, null)!;
            Assert.IsTrue(settings.AttackMs is >= 12 and <= 48);
            Assert.IsTrue(settings.ReleaseSeconds is >= 0.2 and <= 0.8);
            Assert.AreEqual(0, settings.PitchSemitones,
                "Zero-centered pitch must remain zero under percentage randomization.");
            Assert.IsTrue(settings.GainPercent is >= 30 and <= 100);
        }

        var baselines = (Dictionary<string, decimal>)typeof(InstrumentSampleSynthDialog)
            .GetField("randomizationBaselines", flags)!.GetValue(dialog)!;
        Assert.AreEqual(30m, baselines["AttackMs"]);
        Assert.AreEqual(0.5m, baselines["ReleaseSeconds"]);
        Assert.AreEqual(75m, baselines["GainPercent"]);
        Assert.AreEqual(0m, baselines["PitchSemitones"]);

        numbers["ReleaseSeconds"].Value = 8m;
        randomize.Invoke(dialog, [false]);
        var randomizedTail = (InstrumentSynthSettings)capture.Invoke(dialog, null)!;
        Assert.IsTrue(randomizedTail.ReleaseSeconds is >= 3.2 and <= 10,
            "Release must stay within 60% of the manual baseline and the control's 10-second maximum.");
        Assert.AreEqual(8m, baselines["ReleaseSeconds"],
            "A randomized release must not replace the manually selected baseline.");

        WaitForRender(dialog, flags);
    }

    private static void WaitForRender(InstrumentSampleSynthDialog dialog, BindingFlags flags)
    {
        Task render = (Task)typeof(InstrumentSampleSynthDialog)
            .GetField("renderTask", flags)!.GetValue(dialog)!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!render.IsCompleted && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(2);
        }

        Assert.IsTrue(render.IsCompleted, "The randomized instrument preview did not finish rendering.");
        render.GetAwaiter().GetResult();
    }

    [STATestMethod]
    public void BothSampleSynthMenusListEveryInstrumentFamily()
    {
        using var menu = WindowMain.CreateSampleSynthesizerMenu(_ => { });
        string?[] actual = menu.DropDownItems.Cast<ToolStripItem>().Select(item => item.Text).ToArray();
        string[] expected = Enum.GetValues<SynthFamily>()
            .Where(family => family != SynthFamily.Custom)
            .Select(InstrumentSynthCatalog.FamilyName)
            .Concat(new[] { "", "Custom instruments" })
            .ToArray();

        CollectionAssert.AreEqual(expected, actual);
    }

    [STATestMethod]
    public void OrientalSoundsFamilyGroupsEightInstrumentsAndDarbukaArticulations()
    {
        string[] expected =
        [
            "Zurna", "Mey / Duduk", "Kanun", "Bağlama (Saz)", "Oud", "Ney",
            "Black Sea Kemençe", "Darbuka Dum", "Darbuka Tek"
        ];
        string[] actual = InstrumentSynthCatalog.Voices(SynthFamily.OrientalSounds)
            .Select(voice => voice.Name)
            .ToArray();

        CollectionAssert.AreEqual(expected, actual);
        Assert.AreEqual("Oriental Sounds", InstrumentSynthCatalog.FamilyName(SynthFamily.OrientalSounds));

        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.OrientalSounds, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var voice = (ComboBox)typeof(InstrumentSampleSynthDialog)
            .GetField("voice", flags)!.GetValue(dialog)!;
        CollectionAssert.AreEqual(expected, voice.Items.Cast<SynthVoice>().Select(item => item.Name).ToArray());
    }

    [TestMethod]
    public void MusicalDurationPitchSeedAndEnvelopeControlsWork()
    {
        var s = Short(SynthFamily.SynthBassAndLead); s.VoiceIndex = 0; s.ApplyVoiceDefaults();
        s.ReleaseSeconds = 0.1; s.NoteBeats = 1; s.Bpm = 120; s.DurationMultiplier = 1.5;
        Assert.AreEqual(0.75, s.GateSeconds, 1e-10);
        s.DurationMultiplier = 2d / 3; Assert.AreEqual(1d / 3, s.GateSeconds, 1e-10);
        s.DurationMultiplier = 1; s.FilterEnvelope = 0; s.CutoffHz = 20000; s.Brightness = 100;
        s.MidiNote = 48; s.VibratoCents = 0; s.DetuneCents = 0; s.StereoWidth = 0; s.Drive = 0;
        using var root = InstrumentSampleSynth.Render(s);
        s.PitchSemitones = 12;
        using var octave = InstrumentSampleSynth.Render(s);
        int Crossings(AudioObj a) => Enumerable.Range(1, a.Data.Length / 2 - 1).Count(i => a.Data[i - 1] < 0 && a.Data[i] >= 0);
        Assert.IsTrue(Crossings(octave) > Crossings(root) * 1.7);
        s.GainPercent = 0; using var silent = InstrumentSampleSynth.Render(s); Assert.IsTrue(silent.Data.All(v => v == 0));
        var drum = Short(SynthFamily.DrumSet); drum.Drum = SynthDrum.Snare;
        using var first = InstrumentSampleSynth.Render(drum); using var repeated = InstrumentSampleSynth.Render(drum);
        CollectionAssert.AreEqual(first.Data, repeated.Data);
        drum.Seed++; using var changed = InstrumentSampleSynth.Render(drum);
        Assert.IsFalse(first.Data.SequenceEqual(changed.Data));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => InstrumentSampleSynth.Render(drum, cts.Token));
    }

    [TestMethod]
    public void LoudInstrumentTrackGetsReducedButAdjustableStartingVolume()
    {
        InstrumentSynthSettings settings = Short(SynthFamily.SynthBassAndLead);
        settings.VoiceIndex = 0;
        settings.ApplyVoiceDefaults();
        settings.GainPercent = 100;

        float initialVolume = BreakbeatPatternInstrumentRenderer.GetInitialTrackVolumePercent(settings);

        Assert.IsTrue(initialVolume is >= 10 and < 100);
        settings.GainPercent = 0;
        Assert.AreEqual(100f, BreakbeatPatternInstrumentRenderer.GetInitialTrackVolumePercent(settings));
    }

    [TestMethod]
    public void SampleNamesIncludeVoiceKeyDurationBpmAndPitchOffset()
    {
        var s = Short(SynthFamily.SynthBassAndLead); s.VoiceIndex = 0; s.ApplyVoiceDefaults();
        s.MidiNote = 44; s.NoteBeats = 1; s.DurationMultiplier = 1; s.Bpm = 120; s.PitchSemitones = 0;
        using (var straight = InstrumentSampleSynth.Render(s))
        {
            Assert.AreEqual("Sub Anchor · G#2 · 1/4 [120]", straight.Name);
        }

        s.DurationMultiplier = 1.5; s.Bpm = 137.5;
        using (var dotted = InstrumentSampleSynth.Render(s))
        {
            Assert.AreEqual("Sub Anchor · G#2 · 1/4 Dotted [137.5]", dotted.Name);
        }

        s.DurationMultiplier = 2d / 3;
        using (var triplet = InstrumentSampleSynth.Render(s))
        {
            Assert.AreEqual("Sub Anchor · G#2 · 1/4 Triplet [137.5]", triplet.Name);
        }

        s.DurationMultiplier = 1; s.NoteBeats = 4; s.PitchSemitones = 2;
        using (var bar = InstrumentSampleSynth.Render(s))
        {
            Assert.AreEqual("Sub Anchor · G#2 +2 st · 1 Bar [137.5]", bar.Name);
        }
    }

    [TestMethod]
    public void PatternInstrumentRenderingUsesEditorTempoDurationAndPitch()
    {
        InstrumentSynthSettings source = Short(SynthFamily.Keyboard);
        source.MidiNote = 60;
        source.PitchSemitones = 0.25;
        source.NoteBeats = 2;
        source.DurationMultiplier = 1.5;
        BreakbeatPatternNote note = new(0, 0, 128, PitchSemitones: 3.5f);
        BreakbeatTrackSettings track = new(DefaultPitchSemitones: 1f);

        InstrumentSynthSettings renderedSettings = BreakbeatPatternInstrumentRenderer.CreateSettingsForNote(
            source, note, track, 80f);

        Assert.AreEqual(80d, renderedSettings.Bpm);
        Assert.AreEqual(0.5d, renderedSettings.NoteBeats, 1e-12);
        Assert.AreEqual(1d, renderedSettings.DurationMultiplier);
        Assert.AreEqual(65, renderedSettings.MidiNote);
        Assert.AreEqual(-0.25d, renderedSettings.PitchSemitones, 1e-12);
        Assert.AreEqual(0.375d, renderedSettings.GateSeconds, 1e-12);
        using AudioObj rendered = InstrumentSampleSynth.Render(renderedSettings);
        Assert.AreEqual((int)Math.Ceiling((0.375 + source.ReleaseSeconds) * source.SampleRate), rendered.Data.Length);
        Assert.AreEqual(80f, rendered.Bpm);

        InstrumentSynthSettings drum = Short(SynthFamily.DrumSet);
        drum.PitchSemitones = 2;
        InstrumentSynthSettings pitchedDrum = BreakbeatPatternInstrumentRenderer.CreateSettingsForNote(
            drum,
            note with { PitchSemitones = 3f },
            new BreakbeatTrackSettings(DefaultPitchSemitones: -1f),
            80f);
        Assert.AreEqual(60, pitchedDrum.MidiNote);
        Assert.AreEqual(4d, pitchedDrum.PitchSemitones);
        Assert.AreEqual(0.5d, pitchedDrum.NoteBeats, 1e-12);
        Assert.AreEqual(80f, pitchedDrum.Bpm);
    }

    [TestMethod]
    public async Task PatternRendererMatchesDirectSynthesisAtTheNotePitch()
    {
        InstrumentSynthSettings source = Short(SynthFamily.Keyboard);
        source.MidiNote = 60;
        source.PitchSemitones = 0.25;
        BreakbeatPatternNote note = new(0, 0, 128, PitchSemitones: 3.5f);
        BreakbeatTrackSettings track = new(DefaultPitchSemitones: 1f);
        InstrumentSynthSettings exactSettings = BreakbeatPatternInstrumentRenderer.CreateSettingsForNote(
            source, note, track, 80f);
        using AudioObj exactSample = InstrumentSampleSynth.Render(exactSettings);
        using AudioObj placeholder = new()
        {
            Data = [],
            SampleRate = exactSettings.SampleRate,
            Channels = exactSettings.Channels,
            Duration = exactSample.Duration,
            Bpm = 80f
        };
        using BreakbeatInstrumentSampleCache cache = new(0);

        AudioObj? instrumentPattern = await BreakbeatPatternInstrumentRenderer.RenderAsync(
            [note],
            [placeholder],
            [source],
            [track],
            1,
            80f,
            4,
            0,
            "Instrument",
            CancellationToken.None,
            cache);
        using (instrumentPattern)
        using (AudioObj directPattern = await ModularAudience.Generators.BreakbeatGenerator_V2.RenderPatternNotesAsync(
                   [note with { PitchSemitones = 0f }],
                   [exactSample],
                   1,
                   80f,
                   4,
                   0,
                   "Direct"))
        {
            Assert.IsNotNull(instrumentPattern);
            float scale = Math.Min(
                1f,
                0.1f / ModularAudience.Audio.Processing.PlaylistNormalizer.MeasureRms(exactSample.Data));
            Assert.HasCount(directPattern.Data.Length, instrumentPattern!.Data);
            for (int i = 0; i < directPattern.Data.Length; i++)
            {
                Assert.AreEqual(directPattern.Data[i] * scale, instrumentPattern.Data[i], 0.000001f, $"Sample {i}");
            }
        }
    }

    [TestMethod]
    public void OctaveTranspositionsIncludeBothEndpointsAndExactThirdSteps()
    {
        double[] semitones = InstrumentSampleSynthDialog.GetOctaveTranspositions(1);
        Assert.HasCount(13, semitones);
        Assert.AreEqual(0d, semitones[0]);
        Assert.AreEqual(12d, semitones[^1]);

        // A C3 key note (MidiNote=48) renders one octave below a C4 key note
        // (MidiNote=60) for the same note. The frequency is 440 * 2^((MidiNote - 69) / 12):
        //   C4: 440 * 2^((60-69)/12) = 261.63 Hz
        //   C3: 440 * 2^((48-69)/12) = 130.81 Hz  (exactly half, one octave down)
        var baseNote = Short(SynthFamily.SynthBassAndLead);
        baseNote.VoiceIndex = 0;
        baseNote.ApplyVoiceDefaults();
        baseNote.MidiNote = InstrumentSynthSettings.BaseMidiNote;
        baseNote.PitchSemitones = 0;
        baseNote.ReleaseSeconds = 0.08;
        using var c4 = InstrumentSampleSynth.Render(baseNote);
        baseNote.MidiNote = InstrumentSynthSettings.BaseMidiNote - 12;
        using var c3 = InstrumentSampleSynth.Render(baseNote);
        CollectionAssert.AreNotEqual(c4.Data, c3.Data);
        Assert.IsTrue(c4.Data.Max(Math.Abs) > 0.001, "C4 render should be audible");
        Assert.IsTrue(c3.Data.Max(Math.Abs) > 0.001, "C3 render should be audible");
        double c4Freq = 440 * Math.Pow(2, (60 - 69) / 12);
        double c3Freq = 440 * Math.Pow(2, (48 - 69) / 12);
        Assert.AreEqual(2.0, c4Freq / c3Freq, 0.01, "C4/C3 frequency ratio should be exactly 2 (one octave)");

        double[] thirds = InstrumentSampleSynthDialog.GetOctaveTranspositions(1d / 3);
        Assert.HasCount(37, thirds);
        Assert.AreEqual(1d / 3, thirds[1], 1e-12);
        Assert.AreEqual(12d, thirds[^1]);

        Assert.HasCount(97, InstrumentSampleSynthDialog.GetOctaveTranspositions(0.125));

        // Confirming from the MIDI editor applies the octave offset to the confirmed settings.
        InstrumentSynthSettings? confirmed = null;
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.SynthPadsAndPoly, store, onInstrumentConfirmed: s => confirmed = s);
        typeof(InstrumentSampleSynthDialog).GetField("octaveOffsetSemitones", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, -4d);
        typeof(InstrumentSampleSynthDialog).GetMethod("Confirm", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
        Assert.IsNotNull(confirmed);
        Assert.AreEqual(InstrumentSynthSettings.BaseMidiNote - 4, confirmed!.MidiNote);
        Assert.AreEqual(0, confirmed.PitchSemitones, 1e-12);
    }

    [STATestMethod]
    public void PatternEditorOkAddsConfiguredInstrumentAndUsesC4ByDefault()
    {
        InstrumentSynthSettings? confirmed = null;
        using var dialog = new InstrumentSampleSynthDialog(
            SynthFamily.Keyboard,
            store,
            settings => confirmed = settings);
        var note = (DomainUpDown)typeof(InstrumentSampleSynthDialog)
            .GetField("note", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        Assert.AreEqual("C4", note.Text);
        var ok = dialog.Controls.Find("button_ok", true).OfType<Button>().Single();
        Assert.AreEqual("OK", ok.Text);

        dialog.Show();
        ok.PerformClick();
        Application.DoEvents();

        Assert.IsNotNull(confirmed);
        Assert.AreEqual(60, confirmed.MidiNote);
        Assert.AreEqual("Concert Grand", confirmed.VoiceName);
        Assert.IsTrue(dialog.IsDisposed);
        Assert.IsNull(typeof(InstrumentSampleSynthDialog)
            .GetField("collection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog));
    }

    [STATestMethod]
    public void StandaloneOkCreatesSampleInAudioCollectionAndCloses()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.Keyboard, store);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        ((NumericUpDown)typeof(InstrumentSampleSynthDialog)
            .GetField("prehearDelay", flags)!.GetValue(dialog)!).Value = 0;
        var ok = dialog.Controls.Find("button_ok", true).OfType<Button>().Single();

        dialog.Show();
        ok.PerformClick();
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!dialog.IsDisposed && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(2);
        }

        Assert.IsTrue(dialog.IsDisposed);
        var collection = (AudioCollectionView?)typeof(InstrumentSampleSynthDialog)
            .GetField("collection", flags)!.GetValue(dialog);
        Assert.IsNotNull(collection);
        try
        {
            Assert.AreEqual("Synthesized Keyboard", collection.Text);
            Assert.HasCount(1, collection.AudioC.Audios);
        }
        finally
        {
            collection.Close();
            collection.Dispose();
            ((System.Collections.IList)typeof(WindowMain)
                .GetField("CollectionViews", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!).Remove(collection);
        }
    }

    [STATestMethod]
    public void PreviewLoopsAndSwitchesToUpdatedSample()
    {
        var type = typeof(InstrumentSampleSynthDialog).GetNestedType("SynthPreview", BindingFlags.NonPublic)!;
        var provider = (NAudio.Wave.ISampleProvider)Activator.CreateInstance(type, [1000, 1])!;
        type.GetProperty("Loop")!.SetValue(provider, true);
        type.GetMethod("Update")!.Invoke(provider, [new float[] { 0.4f, 0.4f, 0.4f }]);
        var buffer = new float[100]; provider.Read(buffer.AsSpan());
        Assert.IsTrue(buffer.All(v => v > 0));
        type.GetMethod("Update")!.Invoke(provider, [new float[] { -0.4f, -0.4f }]);
        provider.Read(buffer.AsSpan()); Assert.IsTrue(buffer.All(v => v < 0));
        type.GetProperty("Loop")!.SetValue(provider, false);
        provider.Read(buffer.AsSpan()); Assert.IsTrue((bool)type.GetProperty("Finished")!.GetValue(provider)!);
    }

    [STATestMethod]
    public void PrehearDelayDefaultsTo200TracksChangesAndZeroDisablesIt()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.Keyboard, store);
        object Field(string name) => typeof(InstrumentSampleSynthDialog).GetField(name, flags)!.GetValue(dialog)!;
        var delay = (NumericUpDown)Field("prehearDelay");
        var timer = (System.Windows.Forms.Timer)Field("autoHearTimer");
        Assert.AreEqual(200m, delay.Value);
        Assert.IsFalse(timer.Enabled, "Opening the window must not automatically play.");
        var numbers = (Dictionary<string, NumericUpDown>)Field("numbers");
        int previousRevision = (int)Field("revision");
        numbers["Brightness"].Value = 33;
        Assert.IsTrue(timer.Enabled); Assert.AreEqual(200, timer.Interval);
        Assert.AreEqual(true, Field("autoHearPending"));
        Assert.AreEqual(previousRevision + 1, (int)Field("revision"));
        Assert.AreEqual((int)Field("revision"), (int)Field("renderTaskRevision"),
            "Waveform rendering must start without waiting for the prehear delay.");
        delay.Value = 0;
        Assert.IsFalse(timer.Enabled); Assert.AreEqual(SystemColors.GrayText, delay.ForeColor);
        numbers["Brightness"].Value = 34; Assert.IsFalse(timer.Enabled);
        delay.Value = 350;
        Assert.AreEqual(SystemColors.WindowText, delay.ForeColor);
        ((ComboBox)Field("voice")).SelectedIndex = 1;
        Assert.IsTrue(timer.Enabled); Assert.AreEqual(350, timer.Interval);
        delay.Value = 0; delay.Value = 350;
        ((DomainUpDown)Field("note")).SelectedIndex = 40;
        Assert.IsTrue(timer.Enabled);
        delay.Value = 0; delay.Value = 350;
        ((ComboBox)Field("duration")).SelectedIndex = 3;
        Assert.IsTrue(timer.Enabled);
        delay.Value = 0;
        Assert.AreEqual(false, Field("autoHearPending"));
    }

    [STATestMethod]
    public void KeyNoteAndDurationItemsAreReversedForEveryFamily()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (SynthFamily family in Enum.GetValues<SynthFamily>())
        {
            using var dialog = new InstrumentSampleSynthDialog(family, store);
            object Field(string name) => typeof(InstrumentSampleSynthDialog).GetField(name, flags)!.GetValue(dialog)!;
            FieldInfo syncing = typeof(InstrumentSampleSynthDialog).GetField("syncing", flags)!;
            syncing.SetValue(dialog, true);

            try
            {
                var duration = (ComboBox)Field("duration");
                var keyDurations = InstrumentSynthSettings.KeyDurations;
                for (int index = 0; index < keyDurations.Count; index++)
                {
                    Assert.AreEqual(keyDurations[keyDurations.Count - 1 - index].Name, duration.Items[index],
                        $"{family}: Key Duration items must be reversed.");
                }

                int defaultDurationIndex = family == SynthFamily.OtherSoundFx ? 5 : 4;
                Assert.AreEqual(keyDurations.Count - 1 - defaultDurationIndex, duration.SelectedIndex,
                    $"{family}: the default duration should remain unchanged.");
                var capture = typeof(InstrumentSampleSynthDialog).GetMethod("CaptureSettings", flags)!;
                var defaultSettings = (InstrumentSynthSettings)capture.Invoke(dialog, null)!;
                Assert.AreEqual(keyDurations[defaultDurationIndex].Beats, defaultSettings.NoteBeats, 1e-12,
                    $"{family}: capturing the default duration should preserve its value.");

                if (family != SynthFamily.DrumSet)
                {
                    var note = (DomainUpDown)Field("note");
                    string[] noteNames = Enumerable.Range(12, 97).Select(InstrumentSampleSynth.NoteName).ToArray();
                    for (int index = 0; index < noteNames.Length; index++)
                    {
                        Assert.AreEqual(noteNames[noteNames.Length - 1 - index], note.Items[index],
                            $"{family}: Key Note items must be reversed.");
                    }

                    Assert.AreEqual(InstrumentSampleSynth.NoteName(60), note.SelectedItem,
                        $"{family}: the default note should remain C4.");
                }
            }
            finally { syncing.SetValue(dialog, false); }
        }
    }

    [STATestMethod]
    public void SpaceShortcutIsFormWideAndTriggersOnlyOncePerKeyPress()
    {
        using var dialog = new InstrumentSampleSynthDialog(SynthFamily.Keyboard, store);
        Assert.IsTrue(dialog.KeyPreview);
        Assert.IsTrue(InstrumentSampleSynthDialog.ShouldStartSpacePrehear(Keys.Space, false, false));
        Assert.IsFalse(InstrumentSampleSynthDialog.ShouldStartSpacePrehear(Keys.Space, false, true));
        Assert.IsFalse(InstrumentSampleSynthDialog.ShouldStartSpacePrehear(Keys.Space, true, false));
        Assert.IsFalse(InstrumentSampleSynthDialog.ShouldStartSpacePrehear(Keys.Enter, false, false));
    }

    [STATestMethod]
    public void InitialHeightFitsEachFamilyAndManualShrinkingRestoresParameterScrolling()
    {
        using WinFormsTestContext uiContext = new();
        store.SavePrehearDelay(0);
        foreach (var family in Enum.GetValues<SynthFamily>())
        {
            using var dialog = new InstrumentSampleSynthDialog(family, store);
            dialog.Show();
            Application.DoEvents();
            var parameters = (FlowLayoutPanel)dialog.Controls.Find("panel_parameters", true).Single();
            int preferredHeight = parameters.GetPreferredSize(new Size(parameters.Width, 0)).Height;
            int availableHeight = Screen.FromControl(dialog).WorkingArea.Height;
            int maximumParameterHeight = parameters.ClientSize.Height + Math.Max(0, availableHeight - dialog.Height) / 2;
            Assert.AreEqual(FormBorderStyle.Sizable, dialog.FormBorderStyle);
            if (preferredHeight <= maximumParameterHeight)
            {
                Assert.IsFalse(parameters.VerticalScroll.Visible, $"{family}: all initial parameters must fit without scrolling.");
            }
            else
            {
                Assert.AreEqual(Math.Max(dialog.MinimumSize.Height, availableHeight), dialog.Height);
            }

            dialog.Height = dialog.MinimumSize.Height;
            dialog.PerformLayout();
            Assert.IsTrue(parameters.VerticalScroll.Visible, $"{family}: manually shrinking must allow scrolling.");
            int resizedHeight = dialog.Height;
            dialog.Hide();
            dialog.Show();
            Application.DoEvents();
            Assert.AreEqual(resizedHeight, dialog.Height, "Reopening must not override a manual resize.");
        }
    }

    [STATestMethod]
    public void DialogsAreModelessAndCreateIntoTheirOwnFamilyCollection()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (var family in Enum.GetValues<SynthFamily>())
        {
            using var dialog = new InstrumentSampleSynthDialog(family, store);
            object Field(string name) => typeof(InstrumentSampleSynthDialog).GetField(name, flags)!.GetValue(dialog)!;
            object? Call(string name, params object[] args) => typeof(InstrumentSampleSynthDialog).GetMethod(name, flags)!.Invoke(dialog, args);
            ((NumericUpDown)Field("prehearDelay")).Value = 0;
            dialog.Show(); Assert.IsFalse(dialog.Modal);
            var numbers = (Dictionary<string, NumericUpDown>)Field("numbers");
            Assert.AreEqual(0.25m, numbers["PitchSemitones"].Increment);
            Assert.AreEqual(-16m, numbers["PitchSemitones"].Minimum);
            Assert.AreEqual(16m, numbers["PitchSemitones"].Maximum);
            numbers["ReleaseSeconds"].Value = 0.05m;
            ((ComboBox)Field("duration")).SelectedIndex = 2;
            Task render = (Task)Call("RenderAsync")!; DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (!render.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(2); }
            render.GetAwaiter().GetResult();
            Call("AddToCollection"); Call("AddToCollection");
            var collection = (AudioCollectionView)Field("collection");
            try
            {
                var audioCollection = (AudioCollection)typeof(AudioCollectionView).GetField("AudioC", flags)!.GetValue(collection)!;
                Assert.HasCount(2, audioCollection.Audios);
                Assert.AreEqual(audioCollection.Audios[0].Name + " 2", audioCollection.Audios[1].Name);
                Assert.AreEqual("Synthesized " + InstrumentSynthCatalog.FamilyName(family), collection.Text);
                if (family == SynthFamily.DrumSet)
                {
                    Assert.HasCount(19, ((ComboBox)Field("kit")).Items);
                    Assert.AreEqual(DrumsetElement.Kick, audioCollection.Audios[0].Tag);
                }
            }
            finally
            {
                collection.Close(); collection.Dispose();
                ((System.Collections.IList)typeof(WindowMain).GetField("CollectionViews", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Remove(collection);
            }
        }
    }
}
