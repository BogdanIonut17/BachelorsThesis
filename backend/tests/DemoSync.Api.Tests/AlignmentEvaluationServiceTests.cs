using DemoSync.Api.Models;
using DemoSync.Api.Services;
using Xunit;

namespace DemoSync.Api.Tests;

public class AlignmentEvaluationServiceTests
{
    private readonly AlignmentEvaluationService _service = new();

    private static TechnicalEvent Event(int index, double seconds) =>
        new(index, seconds, "o", TechnicalEventCategory.Command, $"$ cmd{index}", true);

    private static SessionArtifacts Artifacts(IReadOnlyList<TechnicalEvent> events, AlignmentResult? alignment, IReadOnlyList<FrameOcrResult>? ocr = null) =>
        new(new VideoMetadata(100, 1280, 720, 30, false), [], [], events, ocr, alignment);

    private static AlignmentResult Alignment(long timeMs, params (int Index, double Aligned, bool Matched)[] matches) =>
        new(
            AlignmentMethod.AutomaticDtw,
            12,
            null,
            0.9,
            1,
            true,
            null,
            timeMs,
            matches.Select(m => new AlignedEventMatch(m.Index, 0, m.Aligned, m.Matched ? m.Index : null, null, m.Matched ? 1 : 0, 0, m.Matched)).ToList());

    [Fact]
    public void Evaluate_ComputesMaeMedianMaxAndToleranceAccuracy()
    {
        var events = new[] { Event(0, 1), Event(1, 5), Event(2, 9), Event(3, 14) };
        var alignment = Alignment(7, (0, 13.0, true), (1, 17.5, true), (2, 22.0, true), (3, 23.5, false));
        var request = new AlignmentEvaluationRequest(
            [new GroundTruthPair(0, 13), new GroundTruthPair(1, 17), new GroundTruthPair(2, 21), new GroundTruthPair(3, 26)],
            ToleranceSeconds: 2.0);

        var report = _service.Evaluate(Artifacts(events, alignment), request);

        Assert.Equal(4, report.EvaluatedEventCount);
        Assert.Equal(2.0, report.ToleranceSeconds);

        var proposed = report.ProposedDtw;
        Assert.Equal("ProposedDtw", proposed.AlgorithmName);
        Assert.Equal(1.0, proposed.MeanAbsoluteErrorSeconds, precision: 6);
        Assert.Equal(0.75, proposed.MedianAbsoluteErrorSeconds, precision: 6);
        Assert.Equal(2.5, proposed.MaxErrorSeconds, precision: 6);
        Assert.Equal(75.0, proposed.WithinTolerancePercent, precision: 6);
        Assert.Equal(75.0, proposed.MatchedEventPercent, precision: 6);
        Assert.Equal(7, proposed.ProcessingTimeMs);
    }

    [Fact]
    public void Evaluate_ProposedDtwOutperformsRawTimestampsOnShiftedSequence()
    {
        var offset = 12.0;
        var frames = AlignmentScenario.BuildFrames(offset, withOcrTypos: true);
        var alignment = new TemporalAlignmentEngine().Align(
            AlignmentScenario.Events,
            frames,
            AlignmentScenario.VideoDuration,
            manualReferenceOffsetSeconds: null);
        var artifacts = AlignmentScenario.BuildArtifacts(alignment, frames);
        var request = new AlignmentEvaluationRequest(
            AlignmentScenario.Events.Select(e => new GroundTruthPair(e.Index, e.TimestampSeconds + offset)).ToList(),
            ToleranceSeconds: 2.5);

        var report = _service.Evaluate(artifacts, request);

        Assert.Equal(AlignmentScenario.Events.Count, report.EvaluatedEventCount);
        Assert.Equal("BaselineRawTimestamp", report.BaselineRawTimestamp.AlgorithmName);
        Assert.Equal("BaselineGreedyOcr", report.BaselineGreedyOcr.AlgorithmName);

        Assert.Equal(offset, report.BaselineRawTimestamp.MeanAbsoluteErrorSeconds, precision: 6);
        Assert.Equal(0, report.BaselineRawTimestamp.WithinTolerancePercent);
        Assert.Equal(0, report.BaselineRawTimestamp.ProcessingTimeMs);

        Assert.True(report.ProposedDtw.MeanAbsoluteErrorSeconds < report.BaselineRawTimestamp.MeanAbsoluteErrorSeconds / 3);
        Assert.True(report.ProposedDtw.MedianAbsoluteErrorSeconds < report.BaselineRawTimestamp.MedianAbsoluteErrorSeconds);
        Assert.True(report.ProposedDtw.WithinTolerancePercent > report.BaselineRawTimestamp.WithinTolerancePercent);
        Assert.True(report.ProposedDtw.WithinTolerancePercent >= 90);
        Assert.Equal(alignment.ProcessingTimeMs, report.ProposedDtw.ProcessingTimeMs);

        // Repeated commands are where the independent greedy baseline collapses onto the earliest frame.
        var repeated = _service.Evaluate(
            artifacts,
            new AlignmentEvaluationRequest(
                [new GroundTruthPair(2, 9 + offset), new GroundTruthPair(5, 18 + offset)],
                ToleranceSeconds: 2.5));

        Assert.True(repeated.ProposedDtw.MeanAbsoluteErrorSeconds < repeated.BaselineGreedyOcr.MeanAbsoluteErrorSeconds);
        Assert.True(repeated.ProposedDtw.WithinTolerancePercent > repeated.BaselineGreedyOcr.WithinTolerancePercent);
    }

    [Fact]
    public void Evaluate_IgnoresUnknownEventsAndDuplicateGroundTruth()
    {
        var events = new[] { Event(0, 1), Event(1, 2) };
        var request = new AlignmentEvaluationRequest(
            [new GroundTruthPair(0, 11), new GroundTruthPair(0, 99), new GroundTruthPair(42, 5), new GroundTruthPair(1, 12)]);

        var report = _service.Evaluate(Artifacts(events, null), request);

        Assert.Equal(2, report.EvaluatedEventCount);
        Assert.Equal(10.0, report.BaselineRawTimestamp.MeanAbsoluteErrorSeconds, precision: 6);
        Assert.Equal(report.BaselineRawTimestamp.MeanAbsoluteErrorSeconds, report.ProposedDtw.MeanAbsoluteErrorSeconds, precision: 6);
        Assert.Equal(0, report.ProposedDtw.MatchedEventPercent);
    }

    [Fact]
    public void Evaluate_WithNoResolvableGroundTruth_ReturnsZeroedMetrics()
    {
        var report = _service.Evaluate(
            Artifacts([Event(0, 1)], null),
            new AlignmentEvaluationRequest([new GroundTruthPair(7, 3)]));

        Assert.Equal(0, report.EvaluatedEventCount);
        Assert.Equal(0, report.ProposedDtw.MeanAbsoluteErrorSeconds);
        Assert.Equal(0, report.BaselineGreedyOcr.WithinTolerancePercent);
    }

    [Fact]
    public void Evaluate_MedianOfOddCountUsesMiddleValue()
    {
        var events = new[] { Event(0, 0), Event(1, 0), Event(2, 0) };
        var alignment = Alignment(1, (0, 1, true), (1, 4, true), (2, 10, true));
        var request = new AlignmentEvaluationRequest(
            [new GroundTruthPair(0, 0), new GroundTruthPair(1, 0), new GroundTruthPair(2, 0)],
            ToleranceSeconds: 4);

        var proposed = _service.Evaluate(Artifacts(events, alignment), request).ProposedDtw;

        Assert.Equal(4, proposed.MedianAbsoluteErrorSeconds);
        Assert.Equal(10, proposed.MaxErrorSeconds);
        Assert.Equal(200d / 3, proposed.WithinTolerancePercent, precision: 6);
    }
}
