using DemoSync.Api.Models;

namespace DemoSync.Api.Tests;

/// <summary>
/// Synthetic screen recording: terminal frames sampled every 2s that show the last three log events
/// (scrolling terminal), with the recording shifted by a known offset relative to the log clock.
/// </summary>
internal static class AlignmentScenario
{
    public const double VideoDuration = 60;

    public static readonly IReadOnlyList<TechnicalEvent> Events =
    [
        Event(0, 1, "$ docker build -t demo .", TechnicalEventCategory.Command, true),
        Event(1, 5, "Step 3/5 : RUN dotnet restore", TechnicalEventCategory.Container, true),
        Event(2, 9, "$ ls -la", TechnicalEventCategory.Command, true),
        Event(3, 11, "some unrelated chatter", TechnicalEventCategory.Output, false),
        Event(4, 14, "$ docker run demo", TechnicalEventCategory.Command, true),
        Event(5, 18, "$ ls -la", TechnicalEventCategory.Command, true),
        Event(6, 22, "Container demo Started", TechnicalEventCategory.Container, true),
        Event(7, 26, "process exited with code 0", TechnicalEventCategory.ExitCode, true)
    ];

    public static IReadOnlyList<FrameOcrResult> BuildFrames(double offsetSeconds, bool withOcrTypos)
    {
        var frames = new List<FrameOcrResult>();
        for (var index = 0; index * 2.0 < VideoDuration; index++)
        {
            var videoTime = index * 2.0;
            var visible = Events
                .Where(e => e.TimestampSeconds + offsetSeconds <= videoTime)
                .TakeLast(3)
                .Select(e => withOcrTypos ? IntroduceTypos(e.Text) : e.Text);

            frames.Add(new FrameOcrResult(index, videoTime, $"frame_{index + 1:0000}.jpg", string.Join('\n', visible), 90));
        }

        return frames;
    }

    public static IReadOnlyList<FrameOcrResult> BuildUnrelatedFrames() =>
        Enumerable.Range(0, 30)
            .Select(index => new FrameOcrResult(
                index,
                index * 2.0,
                $"frame_{index + 1:0000}.jpg",
                "lorem ipsum dolor sit amet consectetur adipiscing elit",
                85))
            .ToList();

    public static SessionArtifacts BuildArtifacts(AlignmentResult? alignment, IReadOnlyList<FrameOcrResult>? frameOcr) =>
        new(
            new VideoMetadata(VideoDuration, 1280, 720, 30, false),
            [],
            [],
            Events,
            frameOcr,
            alignment);

    private static string IntroduceTypos(string text) => text
        .Replace("docker", "d0cker")
        .Replace("restore", "rest0re")
        .Replace("Container", "Contalner");

    private static TechnicalEvent Event(int index, double seconds, string text, TechnicalEventCategory category, bool anchorable) =>
        new(index, seconds, "o", category, text, anchorable);
}

