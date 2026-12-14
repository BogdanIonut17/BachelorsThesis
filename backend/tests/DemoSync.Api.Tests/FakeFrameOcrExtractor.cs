using DemoSync.Api.Models;
using DemoSync.Api.Services;

namespace DemoSync.Api.Tests;

/// <summary>Deterministic OCR stand-in: each fake keyframe "shows" the log lines that happened up to it.</summary>
public sealed class FakeFrameOcrExtractor : IFrameOcrExtractor
{
    private readonly string? _unavailableWarning;

    public FakeFrameOcrExtractor(string? unavailableWarning = null)
    {
        _unavailableWarning = unavailableWarning;
    }

    public Task<OcrExtractionOutput> ExtractTextAsync(
        string sessionDirectory,
        IReadOnlyList<ExtractedFrame> frames,
        CancellationToken cancellationToken)
    {
        if (_unavailableWarning is not null)
        {
            var empty = frames.Select(f => new FrameOcrResult(f.Index, f.TimestampSeconds, f.FileName, string.Empty, 0)).ToList();
            return Task.FromResult(new OcrExtractionOutput(empty, false, _unavailableWarning));
        }

        var results = frames
            .Select(frame => new FrameOcrResult(
                frame.Index,
                frame.TimestampSeconds,
                frame.FileName,
                frame.Index == 0
                    ? "user@host:~$ dotnet build"
                    : "Build succeeded. process exited with code 0",
                92))
            .ToList();

        return Task.FromResult(new OcrExtractionOutput(results, true, null));
    }
}

