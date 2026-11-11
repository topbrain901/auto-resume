using System.Text.Json;
using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Tests;

public sealed class DtoWireBehaviorTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);

    public static TheoryData<TailorJobStatus, string> StatusCases => new()
    {
        { TailorJobStatus.Accepted, "accepted" },
        { TailorJobStatus.Queued, "queued" },
        { TailorJobStatus.Running, "running" },
        { TailorJobStatus.Retrying, "retrying" },
        { TailorJobStatus.CancellationRequested, "cancellation_requested" },
        { TailorJobStatus.Completed, "completed" },
        { TailorJobStatus.Failed, "failed" },
        { TailorJobStatus.Cancelled, "cancelled" }
    };

    [Theory]
    [MemberData(nameof(StatusCases))]
    public void StatusNames_RoundTripEveryWireValue(TailorJobStatus status, string wireValue)
    {
        Assert.Equal(wireValue, TailorStatusNames.ToWireValue(status));
        Assert.True(TailorStatusNames.TryParse($"  {wireValue.ToUpperInvariant()}  ", out var parsed));
        Assert.Equal(status, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("cancellation-requested")]
    public void StatusNames_RejectUnknownWireValues(string? wireValue)
    {
        Assert.False(TailorStatusNames.TryParse(wireValue, out var parsed));
        Assert.Equal(default, parsed);
    }

    [Fact]
    public void StatusNames_ThrowsForUndefinedEnumValue()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TailorStatusNames.ToWireValue((TailorJobStatus)999));
    }

    [Fact]
    public void FromJob_MapsActiveJobAndOmitsNullableWireFields()
    {
        var job = CreateJob();
        job.Queue(Epoch.AddSeconds(1));
        job.Start(Epoch.AddSeconds(2));
        job.ReportProgress(35, "tailoring", "Working.", Epoch.AddSeconds(3));

        var submit = SubmitTailorJobResponse.FromJob(job);
        var status = TailorJobStatusResponse.FromJob(job);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(status));

        Assert.Equal(job.Id.ToString("D"), submit.RequestId);
        Assert.Equal("running", submit.Status);
        Assert.Equal(35, submit.Progress);
        Assert.False(submit.PdfAvailable);
        Assert.Equal("running", status.Status);
        Assert.Equal(1, status.Attempt);
        Assert.Equal(5, status.MaxAttempts);
        Assert.False(status.CancellationRequested);
        Assert.False(status.PdfAvailable);
        Assert.Null(status.Artifact);
        Assert.False(json.RootElement.TryGetProperty("error", out _));
        Assert.False(json.RootElement.TryGetProperty("artifact", out _));
        Assert.False(json.RootElement.TryGetProperty("finishedAtUtc", out _));
        Assert.True(json.RootElement.TryGetProperty("requestId", out _));
        Assert.False(json.RootElement.TryGetProperty("RequestId", out _));
    }

    [Fact]
    public void FromJob_MapsCancellationStatusAndLastErrorToWireContract()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        job.RequestCancellation("user request", Epoch.AddSeconds(1));
        job.ScheduleCancellationRetry("cancel failed", Epoch.AddMinutes(1), Epoch.AddSeconds(2));

        var response = TailorJobStatusResponse.FromJob(job);

        Assert.Equal("cancellation_requested", response.Status);
        Assert.True(response.CancellationRequested);
        Assert.Equal("cancel failed", response.Error);
        Assert.Equal(Epoch.AddMinutes(1), response.NextAttemptAtUtc);
    }

    [Fact]
    public void FromJob_MapsCompletedArtifactWithoutExposingFullPath()
    {
        var job = CreateJob();
        job.Queue(Epoch);
        job.Start(Epoch);
        var artifact = new TailorArtifact(
            "Ada - Engineer.pdf",
            @"C:\private\artifacts\Ada - Engineer.pdf",
            "application/pdf",
            4096,
            new string('f', 64),
            Epoch.AddMinutes(1));
        job.Complete(
            new ResumeDocument { Name = "Ada", Experience = [new ResumeExperience { Role = "Engineer" }] },
            artifact,
            Epoch.AddMinutes(1));

        var submit = SubmitTailorJobResponse.FromJob(job);
        var status = TailorJobStatusResponse.FromJob(job);
        var json = JsonSerializer.Serialize(status);

        Assert.Equal("completed", submit.Status);
        Assert.True(submit.PdfAvailable);
        Assert.Equal("completed", status.Status);
        Assert.True(status.PdfAvailable);
        Assert.False(status.CancellationRequested);
        Assert.Equal(Epoch.AddMinutes(1), status.FinishedAtUtc);
        Assert.Equal(artifact.FileName, status.Artifact!.Filename);
        Assert.Equal(artifact.MimeType, status.Artifact.MimeType);
        Assert.Equal(artifact.ByteLength, status.Artifact.ByteLength);
        Assert.Equal(artifact.Sha256, status.Artifact.Sha256);
        Assert.DoesNotContain(artifact.FullPath, json);
        Assert.Contains("\"filename\":\"Ada - Engineer.pdf\"", json);
    }

    [Fact]
    public void RequestDtos_UseSpecifiedJsonPropertyNames()
    {
        var submit = new SubmitTailorJobRequest
        {
            LegalName = "Hunter Galarneau",
            JobUrl = "https://example.test/job",
            Company = "Example",
            Title = "Engineer",
            JobDescription = "Description",
            JobMetadata = new Dictionary<string, string> { ["workplace"] = "Remote" }
        };
        var cancel = new CancelTailorJobRequest { Reason = null };

        var submitJson = JsonSerializer.Serialize(submit);
        var cancelJson = JsonSerializer.Serialize(cancel);

        Assert.Contains("\"jobUrl\":", submitJson);
        Assert.Contains("\"legalName\":", submitJson);
        Assert.Contains("\"jobDescription\":", submitJson);
        Assert.Contains("\"jobMetadata\":", submitJson);
        Assert.DoesNotContain("\"JobUrl\":", submitJson);
        Assert.Equal("""{"reason":null}""", cancelJson);
    }

    [Fact]
    public void FromJobMethods_RejectNull()
    {
        Assert.Throws<ArgumentNullException>(() => SubmitTailorJobResponse.FromJob(null!));
        Assert.Throws<ArgumentNullException>(() => TailorJobStatusResponse.FromJob(null!));
    }

    private static TailorJob CreateJob() => TailorJob.Create(
        new TailorJobInput(
            new Uri("https://example.test/job"),
            "Example",
            "Engineer",
            new string('x', 200)),
        "wire-test",
        Epoch,
        maxAttempts: 5,
        id: Guid.Parse("62139d34-28a4-40df-9422-3f153e69fa68"));
}
