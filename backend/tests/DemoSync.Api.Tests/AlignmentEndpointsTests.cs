using System.Net;
using System.Net.Http.Json;
using DemoSync.Api.Contracts;
using DemoSync.Api.Models;
using Xunit;

namespace DemoSync.Api.Tests;

public class AlignmentEndpointsTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public AlignmentEndpointsTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<Guid> UploadReadySessionAsync(double? manualOffset = null)
    {
        var created = await MediaTestHelpers.UploadAsync(_client, manualOffset: manualOffset);
        await MediaTestHelpers.WaitForStatusAsync(_client, created.Id, SessionStatus.ReadyForReview);
        return created.Id;
    }

    private Task<SessionArtifactsDto> GetArtifactsAsync(Guid id) =>
        _client.GetFromJsonAsync<SessionArtifactsDto>($"/api/sessions/{id}/artifacts", MediaTestHelpers.JsonOptions)!;

    private static object Truth(params (int Index, double Seconds)[] pairs) => new
    {
        groundTruth = pairs.Select(p => new { eventIndex = p.Index, groundTruthVideoSeconds = p.Seconds }).ToArray(),
        toleranceSeconds = 1.0
    };

    [Fact]
    public async Task Artifacts_IncludeOcrFramesAndAutomaticAlignment()
    {
        var id = await UploadReadySessionAsync();

        var artifacts = await GetArtifactsAsync(id);

        Assert.Equal(2, artifacts.FrameOcr!.Count);
        Assert.Contains("dotnet build", artifacts.FrameOcr[0].ExtractedText);
        var alignment = artifacts.Alignment!;
        Assert.Equal(AlignmentMethod.AutomaticDtw, alignment.Method);
        Assert.True(alignment.IsReliable);
        Assert.Equal(3, alignment.Matches.Count);
        Assert.All(alignment.Matches, m => Assert.True(m.IsMatched));
        Assert.Null(alignment.AppliedManualOffsetSeconds);

        var json = await File.ReadAllTextAsync(Path.Combine(_factory.StorageRoot, "Sessions", id.ToString("D"), "artifacts.json"));
        Assert.Contains("AutomaticDtw", json);
    }

    [Fact]
    public async Task Upload_WithManualOffset_UsesManualAlignment()
    {
        var id = await UploadReadySessionAsync(manualOffset: 1.5);

        var alignment = (await GetArtifactsAsync(id)).Alignment!;

        Assert.Equal(AlignmentMethod.ManualOffset, alignment.Method);
        Assert.Equal(1.5, alignment.EstimatedOffsetSeconds);
        Assert.Equal(1.5, alignment.AppliedManualOffsetSeconds);
    }

    [Fact]
    public async Task ReferencePoint_OnReadySession_ReAlignsWithoutReprocessing()
    {
        var id = await UploadReadySessionAsync();

        var response = await _client.PatchAsJsonAsync($"/api/sessions/{id}/reference-point", new { manualReferenceOffsetSeconds = 5.0 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<ProcessingSessionDto>(MediaTestHelpers.JsonOptions))!;
        Assert.Equal(SessionStatus.ReadyForReview, dto.Status);
        Assert.Equal(100, dto.ProgressPercent);
        Assert.Equal(AlignmentMethod.ManualOffset, dto.Artifacts!.Alignment!.Method);

        var artifacts = await GetArtifactsAsync(id);
        Assert.Equal(5.0, artifacts.AppliedReferenceOffsetSeconds);
        Assert.Equal(AlignmentMethod.ManualOffset, artifacts.Alignment!.Method);
        Assert.Equal(5.0, artifacts.Alignment.EstimatedOffsetSeconds);
        Assert.Equal(5.0, artifacts.Alignment.AppliedManualOffsetSeconds);
        Assert.True(artifacts.Alignment.IsReliable);
        Assert.Equal(2, artifacts.FrameOcr!.Count);

        var json = await File.ReadAllTextAsync(Path.Combine(_factory.StorageRoot, "Sessions", id.ToString("D"), "artifacts.json"));
        Assert.Contains("ManualOffset", json);
    }

    [Fact]
    public async Task Evaluate_WithValidGroundTruth_Returns200WithReport()
    {
        var id = await UploadReadySessionAsync();

        var response = await _client.PostAsJsonAsync($"/api/sessions/{id}/alignment/evaluate", Truth((0, 0), (1, 2), (2, 2)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = (await response.Content.ReadFromJsonAsync<AlignmentEvaluationReport>(MediaTestHelpers.JsonOptions))!;
        Assert.Equal(3, report.EvaluatedEventCount);
        Assert.Equal(1.0, report.ToleranceSeconds);
        Assert.Equal("ProposedDtw", report.ProposedDtw.AlgorithmName);
        Assert.True(report.ProposedDtw.MeanAbsoluteErrorSeconds <= report.BaselineRawTimestamp.MeanAbsoluteErrorSeconds);
        Assert.Equal(100, report.ProposedDtw.WithinTolerancePercent);
    }

    [Fact]
    public async Task Evaluate_UsesDefaultToleranceWhenOmitted()
    {
        var id = await UploadReadySessionAsync();

        var response = await _client.PostAsJsonAsync(
            $"/api/sessions/{id}/alignment/evaluate",
            new { groundTruth = new[] { new { eventIndex = 0, groundTruthVideoSeconds = 0.0 } } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = (await response.Content.ReadFromJsonAsync<AlignmentEvaluationReport>(MediaTestHelpers.JsonOptions))!;
        Assert.Equal(2.0, report.ToleranceSeconds);
    }

    [Theory]
    [InlineData("""{"groundTruth":[],"toleranceSeconds":2.0}""")]
    [InlineData("""{"toleranceSeconds":2.0}""")]
    [InlineData("""{"groundTruth":[{"eventIndex":0,"groundTruthVideoSeconds":1.0}],"toleranceSeconds":0}""")]
    [InlineData("""{"groundTruth":[{"eventIndex":0,"groundTruthVideoSeconds":1.0}],"toleranceSeconds":-3}""")]
    [InlineData("""{"groundTruth":[{"eventIndex":999,"groundTruthVideoSeconds":1.0}],"toleranceSeconds":2.0}""")]
    [InlineData("not json")]
    public async Task Evaluate_WithInvalidRequest_Returns400(string body)
    {
        var id = await UploadReadySessionAsync();

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var response = await _client.PostAsync($"/api/sessions/{id}/alignment/evaluate", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Evaluate_ForUnknownSession_Returns404()
    {
        var response = await _client.PostAsJsonAsync($"/api/sessions/{Guid.NewGuid()}/alignment/evaluate", Truth((0, 1)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Evaluate_ForSessionThatIsNotReady_Returns409()
    {
        var created = await MediaTestHelpers.UploadAsync(_client, TestFiles.JsonlWithoutTimestamps, "demo.jsonl");
        Assert.Equal(SessionStatus.RequiresManualReference, created.Status);

        var response = await _client.PostAsJsonAsync($"/api/sessions/{created.Id}/alignment/evaluate", Truth((0, 1)));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}

public class OcrUnavailableTests : IClassFixture<NoOcrApiFactory>
{
    private readonly HttpClient _client;

    public OcrUnavailableTests(NoOcrApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Session_StillCompletesWithUncalibratedAlignmentAndOcrWarning()
    {
        var created = await MediaTestHelpers.UploadAsync(_client);
        await MediaTestHelpers.WaitForStatusAsync(_client, created.Id, SessionStatus.ReadyForReview);

        var artifacts = (await _client.GetFromJsonAsync<SessionArtifactsDto>(
            $"/api/sessions/{created.Id}/artifacts",
            MediaTestHelpers.JsonOptions))!;

        var alignment = artifacts.Alignment!;
        Assert.Equal(AlignmentMethod.FallbackUncalibrated, alignment.Method);
        Assert.False(alignment.IsReliable);
        Assert.Contains("manual reference offset", alignment.WarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tesseract was not found", alignment.WarningMessage);
        Assert.All(artifacts.FrameOcr!, frame => Assert.Equal(string.Empty, frame.ExtractedText));
    }

    [Fact]
    public async Task ManualOffset_AppendsOcrWarningAndRecalibrationClearsIt()
    {
        var created = await MediaTestHelpers.UploadAsync(_client, manualOffset: 3.0);
        await MediaTestHelpers.WaitForStatusAsync(_client, created.Id, SessionStatus.ReadyForReview);

        var alignment = (await _client.GetFromJsonAsync<SessionArtifactsDto>(
            $"/api/sessions/{created.Id}/artifacts",
            MediaTestHelpers.JsonOptions))!.Alignment!;

        Assert.Equal(AlignmentMethod.ManualOffset, alignment.Method);
        Assert.True(alignment.IsReliable);
        Assert.Equal("Local OCR is unavailable: tesseract was not found.", alignment.WarningMessage);

        var patch = await _client.PatchAsJsonAsync(
            $"/api/sessions/{created.Id}/reference-point",
            new { manualReferenceOffsetSeconds = 4.0 });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        var recalibrated = (await _client.GetFromJsonAsync<SessionArtifactsDto>(
            $"/api/sessions/{created.Id}/artifacts",
            MediaTestHelpers.JsonOptions))!.Alignment!;
        Assert.Equal(4.0, recalibrated.EstimatedOffsetSeconds);
        Assert.Null(recalibrated.WarningMessage);
    }
}

