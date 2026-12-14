using System.Globalization;
using System.Text;
using DemoSync.Api.Models;
using Microsoft.Extensions.Options;

namespace DemoSync.Api.Services;

public sealed record OcrExtractionOutput(
    IReadOnlyList<FrameOcrResult> Frames,
    bool OcrAvailable,
    string? WarningMessage);

public interface IFrameOcrExtractor
{
    Task<OcrExtractionOutput> ExtractTextAsync(
        string sessionDirectory,
        IReadOnlyList<ExtractedFrame> frames,
        CancellationToken cancellationToken);
}

public sealed record ParsedOcrText(string Text, double MeanConfidence);

/// <summary>Pure parser for Tesseract's TSV output (no binary required).</summary>
public static class TesseractTsvParser
{
    private const int WordLevel = 5;
    private const int ColumnCount = 12;

    public static ParsedOcrText Parse(string? tsv, double minConfidence)
    {
        if (string.IsNullOrWhiteSpace(tsv))
        {
            return new ParsedOcrText(string.Empty, 0);
        }

        var lines = new List<(int Block, int Paragraph, int Line)>();
        var wordsByLine = new Dictionary<(int, int, int), List<string>>();
        var confidenceSum = 0d;
        var wordCount = 0;

        foreach (var rawRow in tsv.Split('\n'))
        {
            var row = rawRow.TrimEnd('\r');
            var columns = row.Split('\t');
            if (columns.Length < ColumnCount)
            {
                continue;
            }

            if (!int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var level)
                || level != WordLevel
                || !int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var block)
                || !int.TryParse(columns[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var paragraph)
                || !int.TryParse(columns[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var line)
                || !double.TryParse(columns[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence)
                || !double.IsFinite(confidence))
            {
                continue;
            }

            var word = columns[11].Trim();
            if (word.Length == 0 || confidence < minConfidence)
            {
                continue;
            }

            var key = (block, paragraph, line);
            if (!wordsByLine.TryGetValue(key, out var words))
            {
                words = [];
                wordsByLine[key] = words;
                lines.Add(key);
            }

            words.Add(word);
            confidenceSum += confidence;
            wordCount++;
        }

        if (wordCount == 0)
        {
            return new ParsedOcrText(string.Empty, 0);
        }

        var text = string.Join('\n', lines.Select(key => string.Join(' ', wordsByLine[(key.Block, key.Paragraph, key.Line)])));
        return new ParsedOcrText(text, confidenceSum / wordCount);
    }
}

/// <summary>
/// Runs the local Tesseract binary on extracted keyframes. No frame data ever leaves the machine;
/// when Tesseract is missing or disabled the extractor degrades to empty text plus a warning.
/// </summary>
public sealed class TesseractOcrExtractor : IFrameOcrExtractor
{
    private const int MaxParallelism = 4;

    private readonly OcrOptions _options;
    private readonly IProcessRunner _runner;

    public TesseractOcrExtractor(IOptions<OcrOptions> options, IProcessRunner runner)
    {
        _options = options.Value;
        _runner = runner;
    }

    public async Task<OcrExtractionOutput> ExtractTextAsync(
        string sessionDirectory,
        IReadOnlyList<ExtractedFrame> frames,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return Unavailable(frames, "Local OCR is disabled; alignment cannot use on-screen text.");
        }

        if (frames.Count == 0)
        {
            return new OcrExtractionOutput([], true, null);
        }

        var results = new FrameOcrResult[frames.Count];
        var framesDirectory = Path.Combine(sessionDirectory, FfmpegMediaExtractor.FramesDirectoryName);
        var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.ProcessTimeoutSeconds));
        string? toolUnavailable = null;
        var succeeded = 0;
        var failed = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, frames.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(MaxParallelism, Environment.ProcessorCount),
                CancellationToken = cancellationToken
            },
            async (index, token) =>
            {
                var frame = frames[index];
                results[index] = Empty(frame);

                if (Volatile.Read(ref toolUnavailable) is not null)
                {
                    return;
                }

                try
                {
                    var result = await _runner.RunAsync(
                        _options.TesseractPath,
                        [
                            Path.Combine(framesDirectory, frame.FileName),
                            "stdout",
                            "-l", _options.Language,
                            "--psm", _options.PageSegmentationMode.ToString(CultureInfo.InvariantCulture),
                            "tsv"
                        ],
                        timeout,
                        token);

                    if (result.ExitCode != 0)
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    var parsed = TesseractTsvParser.Parse(result.StandardOutput, _options.MinWordConfidence);
                    results[index] = new FrameOcrResult(
                        frame.Index,
                        frame.TimestampSeconds,
                        frame.FileName,
                        parsed.Text,
                        parsed.MeanConfidence);
                    Interlocked.Increment(ref succeeded);
                }
                catch (MediaExtractionException exception) when (exception.ToolUnavailable)
                {
                    Interlocked.CompareExchange(ref toolUnavailable, exception.Message, null);
                }
                catch (MediaExtractionException)
                {
                    Interlocked.Increment(ref failed);
                }
            });

        if (toolUnavailable is not null)
        {
            return Unavailable(frames, $"Local OCR is unavailable: {toolUnavailable}");
        }

        if (succeeded == 0)
        {
            return Unavailable(frames, "Local OCR failed on every keyframe; alignment cannot use on-screen text.");
        }

        var warning = failed > 0
            ? new StringBuilder().Append("Local OCR failed on ").Append(failed.ToString(CultureInfo.InvariantCulture)).Append(" of ")
                .Append(frames.Count.ToString(CultureInfo.InvariantCulture)).Append(" keyframes.").ToString()
            : null;

        return new OcrExtractionOutput(results, true, warning);
    }

    private static OcrExtractionOutput Unavailable(IReadOnlyList<ExtractedFrame> frames, string warning) =>
        new(frames.Select(Empty).ToList(), false, warning);

    private static FrameOcrResult Empty(ExtractedFrame frame) =>
        new(frame.Index, frame.TimestampSeconds, frame.FileName, string.Empty, 0);
}

