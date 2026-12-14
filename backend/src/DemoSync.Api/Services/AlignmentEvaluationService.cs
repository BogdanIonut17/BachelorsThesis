using System.Diagnostics;
using DemoSync.Api.Models;

namespace DemoSync.Api.Services;

public interface IAlignmentEvaluationService
{
    AlignmentEvaluationReport Evaluate(SessionArtifacts artifacts, AlignmentEvaluationRequest request);
}

public sealed class AlignmentEvaluationService : IAlignmentEvaluationService
{
    public const string ProposedName = "ProposedDtw";
    public const string RawTimestampName = "BaselineRawTimestamp";
    public const string GreedyOcrName = "BaselineGreedyOcr";

    public AlignmentEvaluationReport Evaluate(SessionArtifacts artifacts, AlignmentEvaluationRequest request)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(request);

        var eventsByIndex = artifacts.TechnicalEvents
            .GroupBy(e => e.Index)
            .ToDictionary(group => group.Key, group => group.First());

        var truth = request.GroundTruth
            .Where(pair => eventsByIndex.ContainsKey(pair.EventIndex) && double.IsFinite(pair.GroundTruthVideoSeconds))
            .GroupBy(pair => pair.EventIndex)
            .Select(group => group.First())
            .OrderBy(pair => pair.EventIndex)
            .ToList();

        var duration = artifacts.Video.DurationSeconds;

        var proposedMatches = (artifacts.Alignment?.Matches ?? [])
            .GroupBy(match => match.EventIndex)
            .ToDictionary(group => group.Key, group => group.First());

        var proposed = Score(
            ProposedName,
            truth,
            request.ToleranceSeconds,
            pair => proposedMatches.TryGetValue(pair.EventIndex, out var match)
                ? (match.AlignedVideoSeconds, match.IsMatched)
                : (eventsByIndex[pair.EventIndex].TimestampSeconds, false),
            artifacts.Alignment?.ProcessingTimeMs ?? 0);

        var raw = Score(
            RawTimestampName,
            truth,
            request.ToleranceSeconds,
            pair => (eventsByIndex[pair.EventIndex].TimestampSeconds, false),
            processingTimeMs: 0);

        var stopwatch = Stopwatch.StartNew();
        var greedyMatches = TemporalAlignmentEngine
            .ComputeGreedyBaseline(artifacts.TechnicalEvents, artifacts.FrameOcr ?? [], duration)
            .GroupBy(match => match.EventIndex)
            .ToDictionary(group => group.Key, group => group.First());
        stopwatch.Stop();

        var greedy = Score(
            GreedyOcrName,
            truth,
            request.ToleranceSeconds,
            pair => greedyMatches.TryGetValue(pair.EventIndex, out var match)
                ? (match.AlignedVideoSeconds, match.IsMatched)
                : (eventsByIndex[pair.EventIndex].TimestampSeconds, false),
            stopwatch.ElapsedMilliseconds);

        return new AlignmentEvaluationReport(request.ToleranceSeconds, truth.Count, proposed, raw, greedy);
    }

    private static AlgorithmMetrics Score(
        string name,
        IReadOnlyList<GroundTruthPair> truth,
        double tolerance,
        Func<GroundTruthPair, (double Predicted, bool IsMatched)> predict,
        long processingTimeMs)
    {
        if (truth.Count == 0)
        {
            return new AlgorithmMetrics(name, 0, 0, 0, 0, 0, processingTimeMs);
        }

        var errors = new List<double>(truth.Count);
        var matched = 0;
        foreach (var pair in truth)
        {
            var (predicted, isMatched) = predict(pair);
            errors.Add(Math.Abs(predicted - pair.GroundTruthVideoSeconds));
            if (isMatched)
            {
                matched++;
            }
        }

        var sorted = errors.Order().ToList();
        var middle = sorted.Count / 2;
        var median = sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;

        return new AlgorithmMetrics(
            name,
            errors.Average(),
            median,
            sorted[^1],
            100d * errors.Count(error => error <= tolerance) / errors.Count,
            100d * matched / truth.Count,
            processingTimeMs);
    }
}

