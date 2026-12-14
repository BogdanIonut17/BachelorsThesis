using DemoSync.Api.Models;
using DemoSync.Api.Services;
using Xunit;

namespace DemoSync.Api.Tests;

public class TemporalAlignmentEngineTests
{
    private readonly TemporalAlignmentEngine _engine = new();

    private AlignmentResult Align(IReadOnlyList<FrameOcrResult> frames, double? manual = null) =>
        _engine.Align(AlignmentScenario.Events, frames, AlignmentScenario.VideoDuration, manual);

    [Theory]
    [InlineData(12.0, false)]
    [InlineData(12.0, true)]
    [InlineData(5.0, true)]
    [InlineData(-0.0, false)]
    public void Align_RecoversShiftedOffsetWithRepeatedCommandsAndOcrTypos(double offset, bool typos)
    {
        var result = Align(AlignmentScenario.BuildFrames(offset, typos));

        Assert.Equal(AlignmentMethod.AutomaticDtw, result.Method);
        Assert.True(result.IsReliable);
        Assert.Null(result.WarningMessage);
        Assert.Null(result.AppliedManualOffsetSeconds);
        Assert.InRange(result.EstimatedOffsetSeconds, offset - 2.5, offset + 2.5);
        Assert.True(result.MatchedAnchorRatio >= 0.7, $"ratio was {result.MatchedAnchorRatio}");
        Assert.InRange(result.ConfidenceScore, 0.5, 1.0);

        Assert.Equal(AlignmentScenario.Events.Count, result.Matches.Count);
        foreach (var match in result.Matches)
        {
            var truth = Math.Clamp(match.LogTimestampSeconds + offset, 0, AlignmentScenario.VideoDuration);
            Assert.InRange(match.AlignedVideoSeconds, truth - 2.5, truth + 2.5);
        }
    }

    [Fact]
    public void Align_MatchesAreMonotonicAndRepeatedCommandsMapToDistinctFrames()
    {
        var result = Align(AlignmentScenario.BuildFrames(12, withOcrTypos: true));

        var matched = result.Matches.Where(m => m.IsMatched).OrderBy(m => m.EventIndex).ToList();
        Assert.True(matched.Count >= 5);
        for (var i = 1; i < matched.Count; i++)
        {
            Assert.True(
                matched[i].MatchedFrameIndex >= matched[i - 1].MatchedFrameIndex,
                $"Event {matched[i].EventIndex} matched an earlier frame than event {matched[i - 1].EventIndex}.");
        }

        var firstLs = result.Matches.Single(m => m.EventIndex == 2);
        var secondLs = result.Matches.Single(m => m.EventIndex == 5);
        Assert.True(firstLs.IsMatched && secondLs.IsMatched);
        Assert.True(secondLs.AlignedVideoSeconds > firstLs.AlignedVideoSeconds + 4);
    }

    [Fact]
    public void Align_MapsNonAnchorableEventsWithTheEstimatedOffset()
    {
        var result = Align(AlignmentScenario.BuildFrames(12, withOcrTypos: false));

        var chatter = result.Matches.Single(m => m.EventIndex == 3);
        Assert.False(chatter.IsMatched);
        Assert.Null(chatter.MatchedFrameIndex);
        Assert.Equal(chatter.LogTimestampSeconds + result.EstimatedOffsetSeconds, chatter.AlignedVideoSeconds, precision: 6);
    }

    [Fact]
    public void Align_WhenOcrTextDoesNotMatchLog_IsUnreliableAndFallsBack()
    {
        var result = Align(AlignmentScenario.BuildUnrelatedFrames());

        Assert.Equal(AlignmentMethod.FallbackUncalibrated, result.Method);
        Assert.False(result.IsReliable);
        Assert.Equal(0, result.EstimatedOffsetSeconds);
        Assert.Equal(0, result.MatchedAnchorRatio);
        Assert.Contains("manual reference offset", result.WarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.All(result.Matches, m =>
        {
            Assert.False(m.IsMatched);
            Assert.Equal(m.LogTimestampSeconds, m.AlignedVideoSeconds, precision: 6);
        });
    }

    [Fact]
    public void Align_WithoutOcrFrames_IsUnreliable()
    {
        var result = Align([]);

        Assert.False(result.IsReliable);
        Assert.Equal(AlignmentMethod.FallbackUncalibrated, result.Method);
        Assert.NotNull(result.WarningMessage);
    }

    [Fact]
    public void Align_WithManualOffset_UsesItDirectly()
    {
        var result = Align(AlignmentScenario.BuildFrames(12, withOcrTypos: false), manual: 9.0);

        Assert.Equal(AlignmentMethod.ManualOffset, result.Method);
        Assert.Equal(9.0, result.EstimatedOffsetSeconds);
        Assert.Equal(9.0, result.AppliedManualOffsetSeconds);
        Assert.True(result.IsReliable);
        Assert.Null(result.WarningMessage);
        Assert.Equal(1.0, result.ConfidenceScore);
    }

    [Fact]
    public void Align_WithManualOffsetAndUnrelatedOcr_ProjectsEveryEventByTheOffset()
    {
        var result = Align(AlignmentScenario.BuildUnrelatedFrames(), manual: 12.0);

        Assert.Equal(AlignmentMethod.ManualOffset, result.Method);
        Assert.True(result.IsReliable);
        Assert.All(result.Matches, m =>
        {
            Assert.False(m.IsMatched);
            Assert.Equal(m.LogTimestampSeconds + 12.0, m.AlignedVideoSeconds, precision: 6);
        });
    }

    [Fact]
    public void Align_ClampsAlignedTimesIntoVideoDuration()
    {
        var events = new[]
        {
            new TechnicalEvent(0, 5, "o", TechnicalEventCategory.Output, "x", false),
            new TechnicalEvent(1, 50, "o", TechnicalEventCategory.Output, "y", false)
        };

        var late = _engine.Align(events, [], 30, 20);
        var early = _engine.Align(events, [], 30, -10);

        Assert.Equal([25.0, 30.0], late.Matches.Select(m => m.AlignedVideoSeconds));
        Assert.Equal([0.0, 30.0], early.Matches.Select(m => m.AlignedVideoSeconds));
    }

    [Fact]
    public void Align_RecordsProcessingTime()
    {
        var result = Align(AlignmentScenario.BuildFrames(12, withOcrTypos: false));

        Assert.True(result.ProcessingTimeMs >= 0);
    }

    [Fact]
    public void Align_WithNoEvents_IsUnreliable()
    {
        var result = _engine.Align([], AlignmentScenario.BuildFrames(0, false), 60, null);

        Assert.False(result.IsReliable);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public void GreedyBaseline_MatchesIndependentlyAndIgnoresMonotonicity()
    {
        var frames = AlignmentScenario.BuildFrames(12, withOcrTypos: false);

        var greedy = TemporalAlignmentEngine.ComputeGreedyBaseline(AlignmentScenario.Events, frames, AlignmentScenario.VideoDuration);

        Assert.Equal(AlignmentScenario.Events.Count, greedy.Count);
        var firstLs = greedy.Single(m => m.EventIndex == 2);
        var secondLs = greedy.Single(m => m.EventIndex == 5);
        Assert.True(firstLs.IsMatched && secondLs.IsMatched);
        Assert.Equal(firstLs.MatchedFrameIndex, secondLs.MatchedFrameIndex);
        Assert.True(greedy.Single(m => m.EventIndex == 3).IsMatched);
    }

    [Fact]
    public void GreedyBaseline_WithoutOcrKeepsRawTimestamps()
    {
        var greedy = TemporalAlignmentEngine.ComputeGreedyBaseline(AlignmentScenario.Events, [], AlignmentScenario.VideoDuration);

        Assert.All(greedy, m =>
        {
            Assert.False(m.IsMatched);
            Assert.Equal(m.LogTimestampSeconds, m.AlignedVideoSeconds);
        });
    }

    [Theory]
    [InlineData("docker build demo", "d0cker build demo", 1.0)]
    [InlineData("docker build demo", "docker bulld demo", 1.0)]
    [InlineData("docker build demo", "lorem ipsum", 0.0)]
    [InlineData("docker build", "build only here", 0.5)]
    [InlineData("", "anything", 0.0)]
    public void LexicalSimilarity_IsTolerantToSingleCharacterOcrTypos(string eventText, string frameText, double expected)
    {
        Assert.Equal(expected, LexicalSimilarity.Score(eventText, frameText), precision: 6);
    }

    [Theory]
    [InlineData("abcd", "abcd", true)]
    [InlineData("abcd", "abxd", true)]
    [InlineData("abcd", "abcde", true)]
    [InlineData("abcd", "abd", true)]
    [InlineData("abcd", "axyd", false)]
    [InlineData("abcd", "abcdef", false)]
    public void LexicalSimilarity_WithinOneEdit(string a, string b, bool expected)
    {
        Assert.Equal(expected, LexicalSimilarity.WithinOneEdit(a, b));
    }
}
