namespace DemoSync.Api.Models;

public sealed record FrameOcrResult(
    int FrameIndex,
    double TimestampSeconds,
    string FileName,
    string ExtractedText,
    double MeanConfidence);

public sealed record AlignedEventMatch(
    int EventIndex,
    double LogTimestampSeconds,
    double AlignedVideoSeconds,
    int? MatchedFrameIndex,
    string? MatchedFrameFileName,
    double SimilarityScore,
    double TemporalResidualSeconds,
    bool IsMatched);

public enum AlignmentMethod
{
    AutomaticDtw,
    ManualOffset,
    FallbackUncalibrated
}

public sealed record AlignmentResult(
    AlignmentMethod Method,
    double EstimatedOffsetSeconds,
    double? AppliedManualOffsetSeconds,
    double ConfidenceScore,
    double MatchedAnchorRatio,
    bool IsReliable,
    string? WarningMessage,
    long ProcessingTimeMs,
    IReadOnlyList<AlignedEventMatch> Matches);

public sealed record GroundTruthPair(int EventIndex, double GroundTruthVideoSeconds);

public sealed record AlignmentEvaluationRequest(
    IReadOnlyList<GroundTruthPair> GroundTruth,
    double ToleranceSeconds = 2.0);

public sealed record AlgorithmMetrics(
    string AlgorithmName,
    double MeanAbsoluteErrorSeconds,
    double MedianAbsoluteErrorSeconds,
    double MaxErrorSeconds,
    double WithinTolerancePercent,
    double MatchedEventPercent,
    long ProcessingTimeMs);

public sealed record AlignmentEvaluationReport(
    double ToleranceSeconds,
    int EvaluatedEventCount,
    AlgorithmMetrics ProposedDtw,
    AlgorithmMetrics BaselineRawTimestamp,
    AlgorithmMetrics BaselineGreedyOcr);

