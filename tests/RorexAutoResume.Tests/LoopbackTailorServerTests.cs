using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Http;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Tests;

public sealed class LoopbackTailorServerTests
{
    private const string AllowedOrigin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";

    [Fact]
    public async Task ExtensionApi_EnforcesCorsIdempotencyAndJobEndpoints()
    {
        if (!DefaultPortIsFree())
        {
            return;
        }

        using var temporary = new TemporaryDirectory();
        var artifactRoot = Path.Combine(temporary.Path, "artifacts");
        var screenshotRoot = Path.Combine(temporary.Path, "screenshots");
        Directory.CreateDirectory(artifactRoot);
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var dispatcher = new FakeDispatcher(repository);
        await using var server = new LoopbackTailorServer(
            repository,
            dispatcher,
            new LoopbackServerOptions
            {
                ArtifactRootDirectory = artifactRoot,
                ScreenshotRootDirectory = screenshotRoot
            });

        await server.StartAsync();
        using var client = new HttpClient
        {
            BaseAddress = server.BaseAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };

        using (var health = await client.GetAsync("/tailor/health"))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        using (var removedBootstrap = await client.GetAsync("/tailor/extension-auth"))
        {
            Assert.Equal(HttpStatusCode.NotFound, removedBootstrap.StatusCode);
        }

        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        using (var screenshotRequest = AuthorizedRequest(
                   HttpMethod.Post,
                   "/screenshots?filename=Example_Engineer.jpg"))
        {
            screenshotRequest.Headers.Add("Origin", AllowedOrigin);
            screenshotRequest.Content = new ByteArrayContent(jpeg);
            screenshotRequest.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            using var screenshot = await client.SendAsync(screenshotRequest);
            Assert.Equal(HttpStatusCode.OK, screenshot.StatusCode);
            Assert.Equal(jpeg, await File.ReadAllBytesAsync(
                Path.Combine(screenshotRoot, "Example_Engineer.jpg")));
        }

        using (var duplicateScreenshotRequest = AuthorizedRequest(
                   HttpMethod.Post,
                   "/screenshots?filename=Example_Engineer.jpg"))
        {
            duplicateScreenshotRequest.Headers.Add("Origin", AllowedOrigin);
            duplicateScreenshotRequest.Content = new ByteArrayContent(jpeg);
            duplicateScreenshotRequest.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            using var duplicateScreenshot = await client.SendAsync(duplicateScreenshotRequest);
            Assert.Equal(HttpStatusCode.OK, duplicateScreenshot.StatusCode);
            Assert.Equal(jpeg, await File.ReadAllBytesAsync(
                Path.Combine(screenshotRoot, "Example_Engineer (2).jpg")));
        }

        using (var screenshotPreview = await client.GetAsync(
                   "/screenshots?filename=Example_Engineer.jpg"))
        {
            Assert.Equal(HttpStatusCode.OK, screenshotPreview.StatusCode);
            Assert.Equal("image/jpeg", screenshotPreview.Content.Headers.ContentType!.MediaType);
            Assert.Equal(jpeg, await screenshotPreview.Content.ReadAsByteArrayAsync());
        }

        using (var forbiddenRequest = AuthorizedRequest(HttpMethod.Get, "/tailor/health"))
        {
            forbiddenRequest.Headers.Add(
                "Origin",
                "chrome-extension://qrstuvwxyzabcdefqrstuvwxyzabcdef");
            using var forbidden = await client.SendAsync(forbiddenRequest);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("origin_not_allowed", await ErrorCodeAsync(forbidden));
        }

        using (var preflightRequest = new HttpRequestMessage(HttpMethod.Options, "/tailor"))
        {
            preflightRequest.Headers.Add("Origin", AllowedOrigin);
            preflightRequest.Headers.Add("Access-Control-Request-Method", "POST");
            preflightRequest.Headers.Add(
                "Access-Control-Request-Headers",
                "Content-Type, Idempotency-Key");
            preflightRequest.Headers.Add("Access-Control-Request-Private-Network", "true");
            using var preflight = await client.SendAsync(preflightRequest);
            Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
            Assert.Equal(AllowedOrigin, preflight.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.DoesNotContain(
                "Authorization",
                preflight.Headers.GetValues("Access-Control-Allow-Headers").Single());
            Assert.Equal("true", preflight.Headers.GetValues("Access-Control-Allow-Private-Network").Single());
        }

        var payload = new SubmitTailorJobRequest
        {
            LegalName = "Hunter Galarneau",
            JobUrl = "https://jobs.example.test/api-role",
            Company = "Example Corp",
            Title = "Principal Engineer",
            JobDescription = new string('d', 200)
        };
        var first = await SubmitAsync(client, payload, "api-idempotency");
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var requestId = await RequestIdAsync(first);
        first.Dispose();
        Assert.Single(dispatcher.Enqueued);

        using (var replay = await SubmitAsync(client, payload, "api-idempotency"))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(requestId, await RequestIdAsync(replay));
            Assert.Single(dispatcher.Enqueued);
        }

        using (var conflict = await SubmitAsync(
                   client,
                   payload with { Title = "Different Engineer" },
                   "api-idempotency"))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("idempotency_conflict", await ErrorCodeAsync(conflict));
        }

        using (var statusRequest = AuthorizedRequest(HttpMethod.Get, $"/tailor/{requestId}"))
        using (var status = await client.SendAsync(statusRequest))
        {
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            using var json = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
            Assert.Equal("queued", json.RootElement.GetProperty("status").GetString());
            Assert.False(json.RootElement.GetProperty("pdfAvailable").GetBoolean());
        }

        using (var unavailableRequest =
               AuthorizedRequest(HttpMethod.Get, $"/tailor/{requestId}/pdf"))
        using (var unavailable = await client.SendAsync(unavailableRequest))
        {
            Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
            Assert.Equal("pdf_not_available", await ErrorCodeAsync(unavailable));
        }

        using (var emptyRecoveryRequest =
               AuthorizedRequest(HttpMethod.Get, "/tailor/recovery/latest"))
        using (var emptyRecovery = await client.SendAsync(emptyRecoveryRequest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, emptyRecovery.StatusCode);
            Assert.Equal("recovery_match_required", await ErrorCodeAsync(emptyRecovery));
        }

        using (var unmatchedRecoveryRequest =
               AuthorizedRequest(
                   HttpMethod.Get,
                   "/tailor/recovery/latest?legalName=Hunter%20Galarneau&jobUrl=https%3A%2F%2Fjobs.example.test%2Fmissing"))
        using (var unmatchedRecovery = await client.SendAsync(unmatchedRecoveryRequest))
        {
            Assert.Equal(HttpStatusCode.NotFound, unmatchedRecovery.StatusCode);
            Assert.Equal("recovery_not_found", await ErrorCodeAsync(unmatchedRecovery));
        }

        using (var cancelRequest =
               AuthorizedRequest(HttpMethod.Post, $"/tailor/{requestId}/cancel"))
        {
            cancelRequest.Content = JsonContent.Create(new CancelTailorJobRequest
            {
                Reason = "No longer needed"
            });
            using var cancelled = await client.SendAsync(cancelRequest);
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
            using var json = JsonDocument.Parse(await cancelled.Content.ReadAsStringAsync());
            Assert.Equal(
                "cancellation_requested",
                json.RootElement.GetProperty("status").GetString());
            Assert.True(json.RootElement.GetProperty("cancellationRequested").GetBoolean());
        }

        Guid replacementRequestId;
        using (var replacement = await SubmitAsync(
                   client,
                   payload with
                   {
                       JobUrl = "https://jobs.example.test/api-role-new",
                       Company = " example corp ",
                       Title = "PRINCIPAL   ENGINEER",
                       JobDescription = new string('n', 220)
                   },
                   "replacement-idempotency"))
        {
            Assert.Equal(HttpStatusCode.Accepted, replacement.StatusCode);
            using var json = JsonDocument.Parse(await replacement.Content.ReadAsStringAsync());
            replacementRequestId = Guid.Parse(json.RootElement.GetProperty("requestId").GetString()!);
            Assert.True(json.RootElement.GetProperty("replaced").GetBoolean());
        }

        Assert.NotEqual(requestId, replacementRequestId);
        Assert.Single(await repository.ListAsync(new TailorJobQuery(Limit: 10)));
        using (var staleRequest = AuthorizedRequest(HttpMethod.Get, $"/tailor/{requestId}"))
        using (var stale = await client.SendAsync(staleRequest))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal("submission_superseded", await ErrorCodeAsync(stale));
        }

        var completed = InfrastructureTestData.Job(
            "completed-api-job",
            legalName: "Hunter Galarneau");
        completed.Queue(InfrastructureTestData.Epoch);
        completed.Start(InfrastructureTestData.Epoch.AddSeconds(1));
        var pdfPath = Path.Combine(artifactRoot, "completed.pdf");
        await File.WriteAllBytesAsync(pdfPath, InfrastructureTestData.PdfBytes);
        completed.Complete(
            InfrastructureTestData.Resume(),
            InfrastructureTestData.Artifact(pdfPath),
            InfrastructureTestData.Epoch.AddSeconds(2));
        await repository.AddAsync(completed);

        var newer = TailorJob.Create(
            new TailorJobInput(
                new Uri("https://jobs.example.test/newest-other-role"),
                "Other Corp",
                "Other Engineer",
                new string('o', 200),
                LegalName: "Hunter Galarneau"),
            "newer-completed-api-job",
            InfrastructureTestData.Epoch.AddHours(1));
        newer.Queue(InfrastructureTestData.Epoch.AddHours(1));
        newer.Start(InfrastructureTestData.Epoch.AddHours(1).AddSeconds(1));
        var newerPdfPath = Path.Combine(artifactRoot, "newer.pdf");
        await File.WriteAllBytesAsync(newerPdfPath, InfrastructureTestData.PdfBytes);
        newer.Complete(
            InfrastructureTestData.Resume() with { Title = "Other Engineer" },
            InfrastructureTestData.Artifact(newerPdfPath),
            InfrastructureTestData.Epoch.AddHours(1).AddSeconds(2));
        await repository.AddAsync(newer);

        using (var recoveryRequest =
               AuthorizedRequest(
                   HttpMethod.Get,
                   $"/tailor/recovery/latest?legalName={Uri.EscapeDataString(completed.Input.LegalName)}&jobUrl={Uri.EscapeDataString(completed.Input.JobUrl.AbsoluteUri)}"))
        using (var recovery = await client.SendAsync(recoveryRequest))
        {
            Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
            using var json = JsonDocument.Parse(await recovery.Content.ReadAsStringAsync());
            Assert.Equal(completed.CurrentRequestId.ToString("D"), json.RootElement.GetProperty("requestId").GetString());
            Assert.Equal("completed", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(completed.Input.JobUrl.AbsoluteUri, json.RootElement.GetProperty("jobUrl").GetString());
            Assert.Equal(completed.Input.LegalName, json.RootElement.GetProperty("legalName").GetString());
            Assert.Equal(completed.Input.Company, json.RootElement.GetProperty("company").GetString());
            Assert.Equal(completed.Input.Title, json.RootElement.GetProperty("title").GetString());
            Assert.Equal(completed.Input.JobDescription, json.RootElement.GetProperty("jobDescription").GetString());
            Assert.Equal(completed.Resume!.Name, json.RootElement.GetProperty("resume").GetProperty("name").GetString());
            Assert.Equal(completed.Artifact!.FileName, json.RootElement.GetProperty("artifact").GetProperty("filename").GetString());
        }

        using (var newerRecoveryRequest =
               AuthorizedRequest(
                   HttpMethod.Get,
                   $"/tailor/recovery/latest?legalName={Uri.EscapeDataString(newer.Input.LegalName)}&company={Uri.EscapeDataString(newer.Input.Company)}&title={Uri.EscapeDataString(newer.Input.Title)}"))
        using (var newerRecovery = await client.SendAsync(newerRecoveryRequest))
        {
            Assert.Equal(HttpStatusCode.OK, newerRecovery.StatusCode);
            using var json = JsonDocument.Parse(await newerRecovery.Content.ReadAsStringAsync());
            Assert.Equal(newer.CurrentRequestId.ToString("D"), json.RootElement.GetProperty("requestId").GetString());
            Assert.Equal(newer.Input.JobUrl.AbsoluteUri, json.RootElement.GetProperty("jobUrl").GetString());
        }

        using (var requestIdentityRecoveryRequest =
               AuthorizedRequest(
                   HttpMethod.Get,
                   $"/tailor/recovery/latest?requestId={completed.CurrentRequestId:D}&jobUrl={Uri.EscapeDataString(newer.Input.JobUrl.AbsoluteUri)}"))
        using (var requestIdentityRecovery = await client.SendAsync(requestIdentityRecoveryRequest))
        {
            Assert.Equal(HttpStatusCode.OK, requestIdentityRecovery.StatusCode);
            using var json = JsonDocument.Parse(await requestIdentityRecovery.Content.ReadAsStringAsync());
            Assert.Equal(completed.CurrentRequestId.ToString("D"), json.RootElement.GetProperty("requestId").GetString());
            Assert.Equal(completed.Input.JobUrl.AbsoluteUri, json.RootElement.GetProperty("jobUrl").GetString());
        }

        using (var pdfRequest =
               AuthorizedRequest(HttpMethod.Get, $"/tailor/{completed.Id}/pdf"))
        using (var pdf = await client.SendAsync(pdfRequest))
        {
            Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
            Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
            Assert.Equal(InfrastructureTestData.PdfBytes, await pdf.Content.ReadAsByteArrayAsync());
        }
    }

    private static async Task<HttpResponseMessage> SubmitAsync(
        HttpClient client,
        SubmitTailorJobRequest payload,
        string idempotencyKey)
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/tailor");
        request.Headers.Add("Origin", AllowedOrigin);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = JsonContent.Create(payload);
        var response = await client.SendAsync(request);
        Assert.Equal(
            AllowedOrigin,
            response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        return response;
    }

    private static HttpRequestMessage AuthorizedRequest(HttpMethod method, string path)
        => new(method, path);

    private static async Task<Guid> RequestIdAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Guid.Parse(json.RootElement.GetProperty("requestId").GetString()!);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString()!;
    }

    private static bool DefaultPortIsFree()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, LoopbackServerOptions.DefaultPort)
            {
                ExclusiveAddressUse = true
            };
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private sealed class FakeDispatcher(ITailorJobRepository repository) : IJobDispatcher
    {
        internal List<Guid> Enqueued { get; } = [];

        public bool IsRunning => true;

        public int WorkerCount => 1;

        public Task StartAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask EnqueueAsync(
            Guid jobId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Enqueued.Add(jobId);
            return ValueTask.CompletedTask;
        }

        public ValueTask RestartAsync(
            Guid jobId,
            long submissionRevision,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Enqueued.Add(jobId);
            return ValueTask.CompletedTask;
        }

        public async Task<TailorJob?> CancelAsync(
            Guid jobId,
            string? reason = null,
            CancellationToken cancellationToken = default)
        {
            var job = await repository.GetAsync(jobId, cancellationToken);
            if (job is null)
            {
                return null;
            }

            var expectedVersion = job.Version;
            if (job.RequestCancellation(reason, InfrastructureTestData.Epoch.AddMinutes(1)))
            {
                await repository.SaveAsync(job, expectedVersion, cancellationToken);
            }

            return job;
        }

        public Task<TailorJob?> RetryAsync(
            Guid jobId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<TailorJob?>(null);
    }

}
