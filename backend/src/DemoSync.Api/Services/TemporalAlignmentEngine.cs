using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DemoSync.Api.Models;

namespace DemoSync.Api.Services;

public interface ITemporalAlignmentEngine
{
    AlignmentResult Align(
        IReadOnlyList<TechnicalEvent> events,
        IReadOnlyList<FrameOcrResult> ocrFrames,
        double videoDurationSeconds,
        double? manualReferenceOffsetSeconds);
}

/// <summary>Pre-tokenized text with a length index so fuzzy (1-edit) lookups stay cheap.</summary>
public sealed class TokenIndex
{
    private readonly Dictionary<int, List<string>> _fuzzyCandidatesByLength = [];

    public TokenIndex(IEnumerable<string> tokens)
    {
        Tokens = new HashSet<string>(tokens, StringComparer.Ordinal);

        foreach (var token in Tokens)
        {
            if (token.Length < LexicalSimilarity.MinFuzzyTokenLength)
            {
                continue;
            }

            if (!_fuzzyCandidatesByLength.TryGetValue(token.Length, out var bucket))
            {
                bucket = [];
                _fuzzyCandidatesByLength[token.Length] = bucket;
            }

            bucket.Add(token);
        }
    }

    public HashSet<string> Tokens { get; }

    public int Count => Tokens.Count;

    public bool ContainsFuzzy(string token)
    {
        if (Tokens.Contains(token))
        {
            return true;
        }

        if (token.Length < LexicalSimilarity.MinFuzzyTokenLength)
        {
            return false;
        }

        var canonical = LexicalSimilarity.Canonicalize(token);
        for (var length = token.Length - 1; length <= token.Length + 1; length++)
        {
            if (!_fuzzyCandidatesByLength.TryGetValue(length, out var bucket))
            {
                continue;
            }

            foreach (var candidate in bucket)
            {
                if (LexicalSimilarity.WithinOneEdit(token, candidate)
                    || string.Equals(canonical, LexicalSimilarity.Canonicalize(candidate), StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

public static class LexicalSimilarity
{
    public const int MinFuzzyTokenLength = 4;

    private static readonly Regex TokenPattern = new(
        "[a-z0-9_]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly HashSet<string> StopTokens = new(StringComparer.Ordinal)
    {
        "to", "in", "of", "is", "it", "on", "at", "an", "as", "by", "or", "if", "we", "the", "and", "for", "with", "from"
    };

    public static TokenIndex Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new TokenIndex([]);
        }

        try
        {
            var tokens = TokenPattern
                .Matches(text.ToLowerInvariant())
                .Select(match => match.Value)
                .Where(token => token.Length >= 2 && !StopTokens.Contains(token));

            return new TokenIndex(tokens);
        }
        catch (RegexMatchTimeoutException)
        {
            return new TokenIndex([]);
        }
    }

    /// <summary>Token containment recall |T(e) ∩ T(f)| / |T(e)| in [0, 1], tolerant to single-character OCR typos.</summary>
    public static double Containment(TokenIndex eventTokens, TokenIndex frameTokens)
    {
        if (eventTokens.Count == 0 || frameTokens.Count == 0)
        {
            return 0;
        }

        var hits = 0;
        foreach (var token in eventTokens.Tokens)
        {
            if (frameTokens.ContainsFuzzy(token))
            {
                hits++;
            }
        }

        return (double)hits / eventTokens.Count;
    }

    public static double Score(string? eventText, string? frameText) => Containment(Tokenize(eventText), Tokenize(frameText));

    /// <summary>Collapses glyphs OCR engines commonly confuse (0/o, 1/l/i, 5/s, 8/b).</summary>
    public static string Canonicalize(string token)
    {
        var chars = token.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                '0' => 'o',
                '1' => 'l',
                'i' => 'l',
                '5' => 's',
                '8' => 'b',
                var c => c
            };
        }

        return new string(chars);
    }

    public static bool WithinOneEdit(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1)
        {
            return false;
        }

        var i = 0;
        var j = 0;
        var edits = 0;

        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j])
            {
                i++;
                j++;
                continue;
            }

            if (++edits > 1)
            {
                return false;
            }

            if (a.Length == b.Length)
            {
                i++;
                j++;
            }
            else if (a.Length > b.Length)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return edits + (a.Length - i) + (b.Length - j) <= 1;
    }
}

public sealed class TemporalAlignmentEngine : ITemporalAlignmentEngine
{
    public const double CandidateSimilarityThreshold = 0.30;
    public const double ConsensusWindowSeconds = 3.0;
    public const double SkipPenalty = 0.72;
    public const double TemporalWeight = 0.35;
    public const double TemporalScaleSeconds = 8.0;
    public const double MinimumMatchedAnchorRatio = 0.40;
    public const int MinimumMatchedAnchors = 2;
    public const double MinimumMeanSimilarity = 0.35;

    private sealed record PreparedFrame(FrameOcrResult Frame, TokenIndex Tokens);

    public AlignmentResult Align(
        IReadOnlyList<TechnicalEvent> events,
        IReadOnlyList<FrameOcrResult> ocrFrames,
        double videoDurationSeconds,
        double? manualReferenceOffsetSeconds)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(ocrFrames);

        var stopwatch = Stopwatch.StartNew();

        var frames = PrepareFrames(ocrFrames);
        var anchors = events.Where(e => e.IsAnchorable).OrderBy(e => e.Index).ToList();
        var anchorTokens = anchors.Select(e => LexicalSimilarity.Tokenize(e.Text)).ToList();
        var similarity = ComputeSimilarityMatrix(anchorTokens, frames);

        var offset = manualReferenceOffsetSeconds ?? EstimateConsensusOffset(anchors, frames, similarity);
        var assignment = SolveMonotonicAlignment(anchors, frames, similarity, offset);

        var matchedCount = assignment.Count(frameIndex => frameIndex >= 0);
        var matchedSimilaritySum = 0d;
        for (var i = 0; i < assignment.Length; i++)
        {
            if (assignment[i] >= 0)
            {
                matchedSimilaritySum += similarity[i, assignment[i]];
            }
        }

        var ratio = anchors.Count == 0 ? 0 : (double)matchedCount / anchors.Count;
        var meanSimilarity = matchedCount == 0 ? 0 : matchedSimilaritySum / matchedCount;

        var automaticallyReliable = ratio >= MinimumMatchedAnchorRatio
            && matchedCount >= MinimumMatchedAnchors
            && meanSimilarity >= MinimumMeanSimilarity;

        if (manualReferenceOffsetSeconds.HasValue)
        {
            var matches = BuildMatches(events, anchors, frames, similarity, assignment, offset, videoDurationSeconds);
            stopwatch.Stop();

            return new AlignmentResult(
                AlignmentMethod.ManualOffset,
                offset,
                manualReferenceOffsetSeconds,
                // The offset was supplied explicitly by the user, so it is trusted fully.
                ConfidenceScore: 1.0,
                ratio,
                IsReliable: true,
                WarningMessage: null,
                stopwatch.ElapsedMilliseconds,
                matches);
        }

        if (automaticallyReliable)
        {
            var matches = BuildMatches(events, anchors, frames, similarity, assignment, offset, videoDurationSeconds);
            stopwatch.Stop();

            return new AlignmentResult(
                AlignmentMethod.AutomaticDtw,
                offset,
                null,
                Math.Clamp(ratio * meanSimilarity, 0, 1),
                ratio,
                IsReliable: true,
                WarningMessage: null,
                stopwatch.ElapsedMilliseconds,
                matches);
        }

        // Uncalibrated fallback: the weak visual evidence is discarded and raw log timestamps are used as-is.
        var unmatched = anchors.Select(_ => -1).ToArray();
        var fallbackMatches = BuildMatches(events, anchors, frames, similarity, unmatched, 0, videoDurationSeconds);
        stopwatch.Stop();

        var warning = string.Create(
            CultureInfo.InvariantCulture,
            $"Automatic alignment could not match enough technical events to on-screen text ({matchedCount} of {anchors.Count} anchorable events). Event times are uncalibrated; enter a manual reference offset to align them with the video.");

        return new AlignmentResult(
            AlignmentMethod.FallbackUncalibrated,
            0,
            null,
            Math.Clamp(ratio * meanSimilarity, 0, 1),
            ratio,
            IsReliable: false,
            warning,
            stopwatch.ElapsedMilliseconds,
            fallbackMatches);
    }

    /// <summary>
    /// Baseline: every event is independently matched to its highest-similarity frame, with no offset
    /// consensus and no monotonicity constraint. Events without a frame above the candidate threshold keep
    /// their raw log timestamp.
    /// </summary>
    public static IReadOnlyList<AlignedEventMatch> ComputeGreedyBaseline(
        IReadOnlyList<TechnicalEvent> events,
        IReadOnlyList<FrameOcrResult> ocrFrames,
        double videoDurationSeconds)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(ocrFrames);

        var frames = PrepareFrames(ocrFrames);
        var matches = new List<AlignedEventMatch>(events.Count);

        foreach (var technicalEvent in events)
        {
            var tokens = LexicalSimilarity.Tokenize(technicalEvent.Text);
            var bestScore = 0d;
            PreparedFrame? best = null;

            foreach (var frame in frames)
            {
                var score = LexicalSimilarity.Containment(tokens, frame.Tokens);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = frame;
                }
            }

            if (best is not null && bestScore >= CandidateSimilarityThreshold)
            {
                var aligned = Clamp(best.Frame.TimestampSeconds, videoDurationSeconds);
                matches.Add(new AlignedEventMatch(
                    technicalEvent.Index,
                    technicalEvent.TimestampSeconds,
                    aligned,
                    best.Frame.FrameIndex,
                    best.Frame.FileName,
                    bestScore,
                    aligned - technicalEvent.TimestampSeconds,
                    IsMatched: true));
            }
            else
            {
                matches.Add(new AlignedEventMatch(
                    technicalEvent.Index,
                    technicalEvent.TimestampSeconds,
                    Clamp(technicalEvent.TimestampSeconds, videoDurationSeconds),
                    null,
                    null,
                    0,
                    0,
                    IsMatched: false));
            }
        }

        return matches;
    }

    private static List<PreparedFrame> PrepareFrames(IReadOnlyList<FrameOcrResult> ocrFrames) =>
        ocrFrames
            .OrderBy(frame => frame.TimestampSeconds)
            .ThenBy(frame => frame.FrameIndex)
            .Select(frame => new PreparedFrame(frame, LexicalSimilarity.Tokenize(frame.ExtractedText)))
            .ToList();

    private static double[,] ComputeSimilarityMatrix(IReadOnlyList<TokenIndex> anchorTokens, IReadOnlyList<PreparedFrame> frames)
    {
        var matrix = new double[anchorTokens.Count, frames.Count];
        for (var i = 0; i < anchorTokens.Count; i++)
        {
            for (var j = 0; j < frames.Count; j++)
            {
                matrix[i, j] = LexicalSimilarity.Containment(anchorTokens[i], frames[j].Tokens);
            }
        }

        return matrix;
    }

    /// <summary>
    /// 1-D consensus: gathers candidate offsets t(f) - t(e) for sufficiently similar pairs, finds the
    /// 2 * ConsensusWindowSeconds window with the largest similarity-weighted support and returns the
    /// weighted median of that window.
    /// </summary>
    private static double EstimateConsensusOffset(
        IReadOnlyList<TechnicalEvent> anchors,
        IReadOnlyList<PreparedFrame> frames,
        double[,] similarity)
    {
        var candidates = new List<(double Delta, double Weight)>();
        for (var i = 0; i < anchors.Count; i++)
        {
            // A terminal keeps showing a command long after it ran, so every later frame also matches. Only the
            // onset of each run of matching frames carries timing information; the rest would bias the offset late.
            var previousMatched = false;
            for (var j = 0; j < frames.Count; j++)
            {
                var score = similarity[i, j];
                var qualifies = score >= CandidateSimilarityThreshold;
                if (qualifies && !previousMatched)
                {
                    candidates.Add((frames[j].Frame.TimestampSeconds - anchors[i].TimestampSeconds, score));
                }

                previousMatched = qualifies;
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        candidates.Sort((a, b) => a.Delta.CompareTo(b.Delta));

        var windowWidth = 2 * ConsensusWindowSeconds;
        var bestWeight = double.NegativeInfinity;
        var bestStart = 0;
        var bestEnd = 0;
        var runningWeight = 0d;
        var right = 0;

        for (var left = 0; left < candidates.Count; left++)
        {
            while (right < candidates.Count && candidates[right].Delta - candidates[left].Delta <= windowWidth)
            {
                runningWeight += candidates[right].Weight;
                right++;
            }

            if (runningWeight > bestWeight + 1e-12)
            {
                bestWeight = runningWeight;
                bestStart = left;
                bestEnd = right;
            }

            runningWeight -= candidates[left].Weight;
        }

        var members = candidates.GetRange(bestStart, bestEnd - bestStart);
        var half = members.Sum(m => m.Weight) / 2;
        var cumulative = 0d;
        foreach (var (delta, weight) in members)
        {
            cumulative += weight;
            if (cumulative >= half)
            {
                return delta;
            }
        }

        return members[^1].Delta;
    }

    /// <summary>
    /// Subsequence DP enforcing j1 &lt;= j2 &lt;= ... Each anchor is either matched to a frame at cost
    /// C(i, j) or skipped at the fixed penalty, so off-screen events are not forced onto wrong frames.
    /// Returns the matched frame index per anchor, or -1 when skipped.
    /// </summary>
    private static int[] SolveMonotonicAlignment(
        IReadOnlyList<TechnicalEvent> anchors,
        IReadOnlyList<PreparedFrame> frames,
        double[,] similarity,
        double offset)
    {
        var m = anchors.Count;
        var n = frames.Count;
        var assignment = Enumerable.Repeat(-1, m).ToArray();

        if (m == 0 || n == 0)
        {
            return assignment;
        }

        // cost[i, j]: minimum cost of the first i anchors using only frames 1..j (frame index j - 1).
        var cost = new double[m + 1, n + 1];
        var choice = new byte[m + 1, n + 1]; // 0 = frame unused, 1 = anchor skipped, 2 = anchor matched

        for (var i = 1; i <= m; i++)
        {
            cost[i, 0] = i * SkipPenalty;
            choice[i, 0] = 1;
        }

        for (var i = 1; i <= m; i++)
        {
            for (var j = 1; j <= n; j++)
            {
                var matchCost = cost[i - 1, j] + MatchCost(anchors[i - 1], frames[j - 1].Frame, similarity[i - 1, j - 1], offset);
                var best = matchCost;
                byte bestChoice = 2;

                var skipCost = cost[i - 1, j] + SkipPenalty;
                if (skipCost < best)
                {
                    best = skipCost;
                    bestChoice = 1;
                }

                var leftCost = cost[i, j - 1];
                if (leftCost < best)
                {
                    best = leftCost;
                    bestChoice = 0;
                }

                cost[i, j] = best;
                choice[i, j] = bestChoice;
            }
        }

        var row = m;
        var column = n;
        while (row > 0)
        {
            switch (choice[row, column])
            {
                case 0:
                    column--;
                    break;
                case 2:
                    assignment[row - 1] = column - 1;
                    row--;
                    break;
                default:
                    row--;
                    break;
            }
        }

        return assignment;
    }

    private static double MatchCost(TechnicalEvent anchor, FrameOcrResult frame, double similarity, double offset)
    {
        var deviation = Math.Abs(frame.TimestampSeconds - anchor.TimestampSeconds - offset);
        return (1 - similarity) + TemporalWeight * Math.Min(1, deviation / TemporalScaleSeconds);
    }

    private static List<AlignedEventMatch> BuildMatches(
        IReadOnlyList<TechnicalEvent> events,
        IReadOnlyList<TechnicalEvent> anchors,
        IReadOnlyList<PreparedFrame> frames,
        double[,] similarity,
        int[] assignment,
        double offset,
        double videoDurationSeconds)
    {
        var anchorPositions = new Dictionary<int, int>(anchors.Count);
        for (var i = 0; i < anchors.Count; i++)
        {
            anchorPositions[anchors[i].Index] = i;
        }

        var matches = new List<AlignedEventMatch>(events.Count);
        foreach (var technicalEvent in events)
        {
            var projected = Clamp(technicalEvent.TimestampSeconds + offset, videoDurationSeconds);

            if (anchorPositions.TryGetValue(technicalEvent.Index, out var position) && assignment[position] >= 0)
            {
                var frameIndex = assignment[position];
                var frame = frames[frameIndex].Frame;
                var aligned = Clamp(frame.TimestampSeconds, videoDurationSeconds);

                matches.Add(new AlignedEventMatch(
                    technicalEvent.Index,
                    technicalEvent.TimestampSeconds,
                    aligned,
                    frame.FrameIndex,
                    frame.FileName,
                    similarity[position, frameIndex],
                    aligned - projected,
                    IsMatched: true));
            }
            else
            {
                matches.Add(new AlignedEventMatch(
                    technicalEvent.Index,
                    technicalEvent.TimestampSeconds,
                    projected,
                    null,
                    null,
                    0,
                    0,
                    IsMatched: false));
            }
        }

        return matches;
    }

    private static double Clamp(double seconds, double videoDurationSeconds) =>
        Math.Clamp(seconds, 0, Math.Max(0, videoDurationSeconds));
}
