using System.Drawing;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModularAudience.Forms.Modules;

namespace ModularAudience.Audio.Tests;

[TestClass]
[DoNotParallelize]
public sealed class TrackViewSettingsPersistenceTests
{
    private string directory = "";
    private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static MethodInfo Method(string name) => typeof(TrackViewSettings).GetMethod(name, StaticMembers)!;

    [TestInitialize]
    public void Initialize()
    {
        directory = Path.Combine(Path.GetTempPath(), "trackview-settings-" + Guid.NewGuid().ToString("N"));
        typeof(TrackViewSettings).GetProperty("RememberedSettingsDirectoryOverride", StaticMembers)!
            .SetValue(null, directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        typeof(TrackViewSettings).GetProperty("RememberedSettingsDirectoryOverride", StaticMembers)!
            .SetValue(null, null);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, true);
        }
    }

    private static object CreateSnapshot()
    {
        Type snapshotType = typeof(TrackViewSettings).GetNestedType("SettingsSnapshot", BindingFlags.NonPublic)!;
        object snapshot = Activator.CreateInstance(snapshotType, nonPublic: true)!;
        void Set(string name, object value) => snapshotType.GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(snapshot, value);
        Set("ColorWave", Color.FromArgb(255, 12, 34, 56));
        Set("ColorBack", Color.FromArgb(255, 200, 100, 50));
        Set("ColorCaret", Color.FromArgb(255, 1, 2, 3));
        Set("ColorSelection", Color.FromArgb(255, 4, 5, 6));
        Set("SmoothWaveform", true);
        Set("DrawChannelsSeparately", false);
        Set("ShowTimeMarkers", true);
        Set("TimeMarkersInterval", 0.5m);
        Set("CaretWidth", 2);
        Set("CaretPosition", 30);
        Set("FrameRate", 60.0m);
        Set("HueEnabled", true);
        Set("HueValue", 1.75m);
        Set("StrobeEnabled", false);
        Set("HueColor", Color.FromArgb(255, 99, 88, 77));
        Set("StoredHueValue", 1.75f);
        Set("HueAdjustment", -0.25f);
        return snapshot;
    }

    [TestMethod]
    public void RememberedSettingsRoundTripThroughDiskPreservesEveryValue()
    {
        object snapshot = CreateSnapshot();
        Method("SaveRememberedSettings").Invoke(null, new[] { snapshot });
        Assert.IsTrue(File.Exists(Path.Combine(directory, "TrackViewSettings.json")));

        object? loaded = Method("LoadRememberedSettings").Invoke(null, null);
        Assert.IsNotNull(loaded);
        Type snapshotType = typeof(TrackViewSettings).GetNestedType("SettingsSnapshot", BindingFlags.NonPublic)!;
        object? Get(string name) => snapshotType.GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(loaded);

        Assert.AreEqual(Color.FromArgb(255, 12, 34, 56), Get("ColorWave"));
        Assert.AreEqual(Color.FromArgb(255, 200, 100, 50), Get("ColorBack"));
        Assert.AreEqual(Color.FromArgb(255, 1, 2, 3), Get("ColorCaret"));
        Assert.AreEqual(Color.FromArgb(255, 4, 5, 6), Get("ColorSelection"));
        Assert.AreEqual(true, Get("SmoothWaveform"));
        Assert.AreEqual(false, Get("DrawChannelsSeparately"));
        Assert.AreEqual(true, Get("ShowTimeMarkers"));
        Assert.AreEqual(0.5m, Get("TimeMarkersInterval"));
        Assert.AreEqual(2, Get("CaretWidth"));
        Assert.AreEqual(30, Get("CaretPosition"));
        Assert.AreEqual(60.0m, Get("FrameRate"));
        Assert.AreEqual(true, Get("HueEnabled"));
        Assert.AreEqual(1.75m, Get("HueValue"));
        Assert.AreEqual(false, Get("StrobeEnabled"));
        Assert.AreEqual(Color.FromArgb(255, 99, 88, 77), Get("HueColor"));
        Assert.AreEqual(1.75f, Get("StoredHueValue"));
        Assert.AreEqual(-0.25f, Get("HueAdjustment"));
    }

    [TestMethod]
    public void MissingFileLoadsNullAndDeleteRemovesTheProfile()
    {
        Assert.IsNull(Method("LoadRememberedSettings").Invoke(null, null));

        Method("SaveRememberedSettings").Invoke(null, new[] { CreateSnapshot() });
        Assert.IsNotNull(Method("LoadRememberedSettings").Invoke(null, null));

        Method("DeleteRememberedSettings").Invoke(null, null);
        Assert.IsFalse(File.Exists(Path.Combine(directory, "TrackViewSettings.json")));
        Assert.IsNull(Method("LoadRememberedSettings").Invoke(null, null));
    }

    [TestMethod]
    public void CorruptProfileLoadsNullInsteadOfThrowing()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "TrackViewSettings.json"), "{ not json at all");
        Assert.IsNull(Method("LoadRememberedSettings").Invoke(null, null));
    }
}