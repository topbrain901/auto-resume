using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Retry;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Http;
using RorexAutoResume.Infrastructure.Persistence;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace RorexAutoResume.Tests;

public sealed class FullPipelineIntegrationTests
{
    [Fact]
    public async Task HttpRequest_CompletesAndPersistsAllArtifactsAcrossRestart()
    {
        if (!DefaultPortIsFree())
        {
            return;
        }

        using var temporary = new TemporaryDirectory();
        var databasePath = Path.Combine(temporary.Path, "jobs.db");
        var artifactRoot = Path.Combine(temporary.Path, "artifacts");
        var expectedResume = InfrastructureTestData.Resume();
        var expectedPdf = CreateValidPdf();
        Guid requestId;

        await using (var repository = new SqliteTailorJobRepository(databasePath))
        {
            var pipeline = new ResumeArtifactPipeline(
                artifactRoot,
                new OpenXmlResumeDocxRenderer(),
                new FakePdfConverter(expectedPdf));
            await using var dispatcher = new JobDispatcher(
                repository,
                pipeline,
                [new FakeTailorWorker(expectedResume)],
                new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
                {
                    MaximumAttempts = 1,
                    BaseDelay = TimeSpan.FromMilliseconds(1),
                    MaximumDelay = TimeSpan.FromMilliseconds(1),
                    JitterRatio = 0
                }),
                pollInterval: TimeSpan.FromMilliseconds(25),
                workerTimeout: TimeSpan.FromSeconds(5));
            await using var server = new LoopbackTailorServer(
                repository,
                dispatcher,
                new LoopbackServerOptions { ArtifactRootDirectory = artifactRoot });

            await dispatcher.StartAsync();
            try
            {
                await server.StartAsync();
            }
            catch (IOException) when (!DefaultPortIsFree())
            {
                return;
            }

            using var client = new HttpClient
            {
                BaseAddress = server.BaseAddress,
                Timeout = TimeSpan.FromSeconds(10)
            };
            using var submitRequest = AuthorizedRequest(HttpMethod.Post, "/tailor");
            submitRequest.Headers.Add("Idempotency-Key", "full-pipeline-integration");
            submitRequest.Content = JsonContent.Create(new SubmitTailorJobRequest
            {
                LegalName = "Hunter Galarneau",
                JobUrl = "https://jobs.example.test/deterministic-role",
                Company = "Deterministic Systems",
                Title = "Pipeline Engineer",
                JobDescription = new string('d', 200)
            });

            using var submitResponse = await client.SendAsync(submitRequest);
            Assert.Equal(HttpStatusCode.Accepted, submitResponse.StatusCode);
            using (var submitJson = JsonDocument.Parse(
                       await submitResponse.Content.ReadAsStringAsync()))
            {
                requestId = Guid.Parse(
                    submitJson.RootElement.GetProperty("requestId").GetString()!);
            }

            var completedStatus = await PollUntilCompletedAsync(client, requestId);
            Assert.True(completedStatus.GetProperty("pdfAvailable").GetBoolean());
            Assert.Equal(100, completedStatus.GetProperty("progress").GetInt32());

            using var pdfRequest = AuthorizedRequest(
                HttpMethod.Get,
                $"/tailor/{requestId:D}/pdf");
            using var pdfResponse = await client.SendAsync(pdfRequest);
            Assert.Equal(HttpStatusCode.OK, pdfResponse.StatusCode);
            Assert.Equal(
                "application/pdf",
                pdfResponse.Content.Headers.ContentType?.MediaType);
            Assert.Equal(expectedPdf, await pdfResponse.Content.ReadAsByteArrayAsync());

            var docxPath = Assert.Single(
                Directory.GetFiles(artifactRoot, "*.docx", SearchOption.TopDirectoryOnly));
            var pdfPath = Assert.Single(
                Directory.GetFiles(artifactRoot, "*.pdf", SearchOption.TopDirectoryOnly));
            Assert.All([docxPath, pdfPath], path => Assert.True(File.Exists(path)));
            Assert.Empty(Directory.GetDirectories(artifactRoot));
            Assert.Empty(Directory.GetFiles(artifactRoot, "*.json", SearchOption.AllDirectories));

            using (var docx = ZipFile.OpenRead(docxPath))
            {
                Assert.NotNull(docx.GetEntry("word/document.xml"));
            }

            Assert.Equal(expectedPdf, await File.ReadAllBytesAsync(pdfPath));
            await server.StopAsync();
            await dispatcher.StopAsync();
        }

        await using var restartedRepository = new SqliteTailorJobRepository(databasePath);
        var persisted = await restartedRepository.GetAsync(requestId);
        Assert.NotNull(persisted);
        Assert.Equal(TailorJobStatus.Completed, persisted.Status);
        Assert.Equal(
            JsonSerializer.Serialize(expectedResume),
            JsonSerializer.Serialize(persisted.Resume));
        Assert.NotNull(persisted.Artifact);
        Assert.Equal("application/pdf", persisted.Artifact.MimeType);
        Assert.Equal(expectedPdf.LongLength, persisted.Artifact.ByteLength);
        Assert.True(File.Exists(persisted.Artifact.FullPath));
    }

    private static async Task<JsonElement> PollUntilCompletedAsync(
        HttpClient client,
        Guid requestId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            using var request = AuthorizedRequest(
                HttpMethod.Get,
                $"/tailor/{requestId:D}");
            using var response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(timeout.Token));
            var root = json.RootElement;
            var status = root.GetProperty("status").GetString();
            if (status == "completed")
            {
                return root.Clone();
            }

            Assert.False(
                status is "failed" or "cancelled",
                $"Pipeline entered terminal status '{status}': {root}");
            await Task.Delay(25, timeout.Token);
        }
    }

    private static HttpRequestMessage AuthorizedRequest(HttpMethod method, string path)
        => new(method, path);

    private static bool DefaultPortIsFree()
    {
        try
        {
            var listener = new TcpListener(
                IPAddress.Parse("127.0.0.1"),
                LoopbackServerOptions.DefaultPort)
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

    private static byte[] CreateValidPdf()
    {
        var builder = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>",
            "<< /Length 0 >>\nstream\n\nendstream"
        };

        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(builder.ToString()));
            builder.Append(index + 1)
                .Append(" 0 obj\n")
                .Append(objects[index])
                .Append("\nendobj\n");
        }

        var xrefOffset = Encoding.ASCII.GetByteCount(builder.ToString());
        builder.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            builder.Append(offset.ToString("D10")).Append(" 00000 n \n");
        }

        builder.Append("trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n")
            .Append(xrefOffset)
            .Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    private sealed class FakeTailorWorker(
        RorexAutoResume.Core.Models.ResumeDocument resume) : ITailorWorker
    {
        public Task<TailorWorkerResult> ExecuteAsync(
            TailorWorkerRequest request,
            IProgress<WorkerProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new WorkerProgress(75, "tailoring", "Fake worker completed."));
            return Task.FromResult(new TailorWorkerResult(resume));
        }
    }

    private sealed class FakePdfConverter(byte[] pdf) : IPdfConverter
    {
        public string Name => "Deterministic test PDF";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }

        public async Task ConvertAsync(
            PdfConversionRequest request,
            CancellationToken cancellationToken = default)
        {
            Assert.True(File.Exists(request.DocxPath));
            await File.WriteAllBytesAsync(request.PdfPath, pdf, cancellationToken);
        }
    }

}
