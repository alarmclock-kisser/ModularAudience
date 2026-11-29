using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModularAudience.Llama.Dj;
using System.Text.Json.Nodes;

namespace ModularAudience.Audio.Tests;

[TestClass]
public class DjProtocolTests
{
    [TestMethod]
    public void CompactParser_AcceptsShorthandHoldPairs()
    {
        (List<DjCompactOp> ops, List<string> errors) = DjCompactCommandParser.Parse("t1:40 t2:70 t3:10");

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(3, ops.Count);
        Assert.IsTrue(ops.All(o => o.Kind == DjCompactOpKind.Hold));
        CollectionAssert.AreEqual(new[] { "t1", "t2", "t3" }, ops.Select(o => o.Track).ToArray());
        CollectionAssert.AreEqual(new[] { 40d, 70d, 10d }, ops.Select(o => o.Value2).ToArray());
    }

    [TestMethod]
    public void CompactParser_ParsesOffsetOpsAndExplicitHolds()
    {
        (List<DjCompactOp> ops, List<string> errors) =
            DjCompactCommandParser.Parse("h t1 40 t2 70; +80 p t2; +120 r t2; v t3 1.02 500");

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(5, ops.Count);
        Assert.AreEqual("t2", ops[1].Track);
        Assert.AreEqual(70, ops[1].Value2);
        Assert.AreEqual(80, ops[2].DelayMs);
        Assert.AreEqual(DjCompactOpKind.Pause, ops[2].Kind);
        Assert.AreEqual(120, ops[3].DelayMs);
        Assert.AreEqual(DjCompactOpKind.Resume, ops[3].Kind);
        Assert.AreEqual(1.02, ops[4].Value1, 0.0001);
        Assert.AreEqual(500, ops[4].Value2);
    }

    [TestMethod]
    public void CompactParser_ParsesPreviewFeedback()
    {
        (List<DjCompactOp> ops, List<string> errors) = DjCompactCommandParser.Parse(
            "vo Intro coming up speed=1.1; pv last 8000 mono Does that sound right?");

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(2, ops.Count);
        Assert.AreEqual(DjCompactOpKind.Speak, ops[0].Kind);
        Assert.AreEqual("Intro coming up", ops[0].Text);
        Assert.AreEqual(DjCompactOpKind.Preview, ops[1].Kind);
        Assert.AreEqual("last", ops[1].Track);
        Assert.AreEqual(8000, ops[1].Value2);
        Assert.AreEqual(1, ops[1].Value4);
        StringAssert.Contains(ops[1].Text, "Does that sound right?");
    }

    [TestMethod]
    public void CompactParser_ParsesV1TimeStretch()
    {
        (List<DjCompactOp> ops, List<string> errors) = DjCompactCommandParser.Parse(
            "v t1 1.0; ts t1 bpm 175 from 140 threads 8 now");

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(2, ops.Count);
        Assert.AreEqual(DjCompactOpKind.Varispeed, ops[0].Kind);
        Assert.AreEqual(DjCompactOpKind.Stretch, ops[1].Kind);
        Assert.AreEqual("t1", ops[1].Track);
        Assert.AreEqual(175, ops[1].Value2);
        Assert.AreEqual("now", ops[1].Text);
        CollectionAssert.Contains(ops[1].TargetList.ToArray(), "from=140");
        CollectionAssert.Contains(ops[1].TargetList.ToArray(), "threads=8");
    }

    [TestMethod]
    public void CompactParser_ParsesImportTargetAndRelease()
    {
        (List<DjCompactOp> ops, List<string> errors) = DjCompactCommandParser.Parse(
            "itb 175 tag scan threads 8 delay 500 step 20 offset 50; rel t1 500 3 20 50");

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(2, ops.Count);
        Assert.AreEqual(DjCompactOpKind.ImportTarget, ops[0].Kind);
        Assert.AreEqual(175, ops[0].Value1);
        CollectionAssert.Contains(ops[0].TargetList.ToArray(), "threads=8");
        Assert.AreEqual(DjCompactOpKind.Release, ops[1].Kind);
        Assert.AreEqual("t1", ops[1].Track);
        Assert.AreEqual(500, ops[1].Value1);
        Assert.AreEqual(3, ops[1].Value2);
        Assert.AreEqual(20, ops[1].Value3);
        Assert.AreEqual(50, ops[1].Value4);
    }

    [TestMethod]
    public void McpRegistry_HidesDisabledToolsAndLoadsSchemaOnDemand()
    {
        var registry = new DjMcpRegistry();
        Assert.IsTrue(registry.IsEnabled("q"));
        Assert.IsNull(registry.Schema("not_a_tool"));

        registry.SetEnabled("speak", false);
        Assert.IsFalse(registry.IsEnabled("vo"));
        Assert.IsNull(registry.Schema("vo"));
        JsonObject list = registry.List("speak");
        Assert.IsFalse(ContainTool(list, "speak"));

        registry.SetEnabled("speak", true);
        Assert.IsNotNull(registry.Schema("vo"));
        Assert.IsTrue(ContainTool(registry.List("speak"), "speak"));
    }

    [TestMethod]
    public void FeedbackLog_ExportsCopilotMarkdown()
    {
        var entries = new[]
        {
            new DjFeedbackEntry(DateTimeOffset.UtcNow, "ask", "What does threads=0 mean?", "stretch_track",
                "After itb 175", "Document the default", 12.5)
        };
        string markdown = DjAgentFeedbackLog.ExportMarkdown(entries);

        StringAssert.Contains(markdown, "ModularAudience LLM DJ");
        StringAssert.Contains(markdown, "## [");
        StringAssert.Contains(markdown, "ASK");
        StringAssert.Contains(markdown, "`stretch_track`");
        StringAssert.Contains(markdown, "12.50 ms");
        StringAssert.Contains(markdown, "Document the default");
    }

    [TestMethod]
    public void Humanizer_DistinguishesVarispeedFromV1TimeStretch()
    {
        var call = new DjToolCall
        {
            Name = "q",
            ArgumentsJson = "{\"seq\":\"v t1 1.05; ts t1 bpm 175 from 140 now\"}"
        };
        string line = DjToolCallHumanizer.Describe(call);

        StringAssert.Contains(line, "VARISPEED t1 to 1.05x sample-rate (pitch changes)");
        StringAssert.Contains(line, "V1 TIME-STRETCH t1 to 175 BPM");
        StringAssert.Contains(line, "no pitch change");
        StringAssert.Contains(line, "dispatch only");
        Assert.IsFalse(line.Contains('\n'));
    }

    [TestMethod]
    public void TimingStations_ExposePerStageMilliseconds()
    {
        var stations = new DjTimingStations();
        stations.Mark("dispatch", "q");
        stations.Add("llm_audio_roundtrip", 12.34, "cached preview WAV");
        JsonObject json = stations.ToJson();

        JsonArray array = (JsonArray)json["stations"]!;
        Assert.AreEqual("dispatch", array[0]?["station"]?.GetValue<string>());
        Assert.AreEqual("llm_audio_roundtrip", array[1]?["station"]?.GetValue<string>());
        Assert.IsTrue(Math.Abs(12.34 - (array[1]?["segment_ms"]?.GetValue<double>() ?? 0)) < 0.001);

        string attached = DjTimingStations.Attach("{\"ok\":true}", stations);
        StringAssert.Contains(attached, "timings");
        StringAssert.Contains(attached, "llm_audio_roundtrip");
    }

    [TestMethod]
    public void JsonParser_RecoversCompactLineAsQCall()
    {
        List<DjToolCall> calls = DjJsonToolParser.Parse("q: h t1 40; h t2 70", DjToolCatalog.AllNames.ToArray());

        Assert.AreEqual(1, calls.Count);
        Assert.AreEqual("q", calls[0].Name);
        StringAssert.Contains(calls[0].GetString("seq"), "t1 40");
        StringAssert.Contains(calls[0].GetString("seq"), "t2 70");
    }

    [TestMethod]
    public void JsonParser_AcceptsAliasesAndFlatEnvelope()
    {
        List<DjToolCall> calls = DjJsonToolParser.Parse(
            "{\"tool\":\"bulk\",\"seq\":\"h t1 40; h t2 70\"}", DjToolCatalog.AllNames.ToArray());

        Assert.AreEqual(1, calls.Count);
        Assert.AreEqual("q", calls[0].Name);
        StringAssert.Contains(calls[0].GetString("seq"), "t2 70");
    }

    private static readonly DjTrackMatcher.Candidate[] Candidates =
    [
        new("C:/music/01 - Summer Rain (Original Mix) [128 BPM].mp3", "Summer Rain (Original Mix) [128 BPM]", "C:/music/01 - Summer Rain (Original Mix) [128 BPM].mp3"),
        new("C:/music/02 - Neon_Nights.mp3", "Neon_Nights", "C:/music/02 - Neon_Nights.mp3"),
        new("ram://11111111-2222-3333-4444-555555555555", "Café_Überraschung (Extended)", "")
    ];

    [TestMethod]
    public void TrackMatcher_ResolvesRefAndIndex()
    {
        Assert.AreEqual(0, DjTrackMatcher.FindIndex(Candidates, "t1"));
        Assert.AreEqual(1, DjTrackMatcher.FindIndex(Candidates, "t2"));
        Assert.AreEqual(1, DjTrackMatcher.FindIndex(Candidates, "1"));
        Assert.AreEqual(0, DjTrackMatcher.FindIndex(Candidates, "index 0"));
        Assert.AreEqual(2, DjTrackMatcher.FindIndex(Candidates, "#3"));
    }

    [TestMethod]
    public void TrackMatcher_FuzzyMatchesTagsAndUmlauts()
    {
        Assert.AreEqual(0, DjTrackMatcher.FindIndex(Candidates, "summer rain"));
        Assert.AreEqual(0, DjTrackMatcher.FindIndex(Candidates, "Summer Rain Original Mix"));
        Assert.AreEqual(1, DjTrackMatcher.FindIndex(Candidates, "neon nights"));
        Assert.AreEqual(2, DjTrackMatcher.FindIndex(Candidates, "Cafe Ueberraschung"));
        Assert.AreEqual(2, DjTrackMatcher.FindIndex(Candidates, "ueberraschung"));
    }

    [TestMethod]
    public void TrackMatcher_ResolvesShortIdAndPathWithSpaces()
    {
        Assert.AreEqual(0, DjTrackMatcher.FindIndex(Candidates, "PM).mp3"));
        Assert.AreEqual(2, DjTrackMatcher.FindIndex(Candidates, "11111111"));
        Assert.AreEqual(0, DjTrackMatcher.FindIndex(Candidates,
            "p C:/music/01 - Summer Rain (Original Mix) [128 BPM].mp3"));
    }

    [TestMethod]
    public void ToolCall_TolerantArgumentConversion()
    {
        var call = new DjToolCall
        {
            Name = "get_track_info",
            ArgumentsJson = "{\"ID\":2,\"hold_ms\":\"40ms\",\"level\":\"on\"}"
        };

        Assert.AreEqual("2", call.GetString("track_id"));
        Assert.AreEqual(40, call.GetInt("hold_ms"));
        Assert.IsTrue(call.GetBool("level"));
    }

    private static bool ContainTool(JsonObject list, string name) =>
        list["tools"] is JsonArray array &&
        array.Any(node => node?["name"]?.GetValue<string>()?.Equals(name, StringComparison.OrdinalIgnoreCase) == true);

    [TestMethod]
    public void JsonParser_MapsPositionalArguments()
    {
        List<DjToolCall> calls = DjJsonToolParser.Parse(
            "{\"tool\":\"play_track\",\"arguments\":[\"t2\",12.5]}", DjToolCatalog.AllNames.ToArray());

        Assert.AreEqual(1, calls.Count);
        Assert.AreEqual("play_track", calls[0].Name);
        Assert.AreEqual("t2", calls[0].GetString("track_id"));
        Assert.AreEqual(12.5, calls[0].GetDouble("at_seconds"), 0.0001);
    }
}
