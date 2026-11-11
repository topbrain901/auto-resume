using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Validation;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Infrastructure.Http;

public sealed record LoopbackServerOptions
{
    public const int DefaultPort = 8765;
    public string Address { get; init; } = "127.0.0.1";
    public int Port { get; init; } = DefaultPort;
    public string TokenName { get; init; } = "extension-api";
    public int MaximumRequestBodyBytes { get; init; } = 4_194_304;
    public int MaximumScreenshotBytes { get; init; } = 3_145_728;
    public long MaximumPdfBytes { get; init; } = PdfFileValidator.DefaultMaximumBytes;
    public int MaxAttempts { get; init; } = 5;
    public string ArtifactRootDirectory { get; init; } = string.Empty;
    public string ScreenshotRootDirectory { get; init; } = string.Empty;
    public IReadOnlyList<string> AdditionalArtifactRootDirectories { get; init; } = [];
}

public sealed partial class LoopbackTailorServer : IAsyncDisposable
{
    private readonly ITailorJobRepository _repository;
    private readonly ITailorJobQueryRepository _queries;
    private readonly IJobDispatcher _dispatcher;
    private readonly LoopbackServerOptions _options;
    private readonly SubmitTailorJobRequestValidator _validator = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private WebApplication? _application;

    public LoopbackTailorServer(
        ITailorJobRepository repository,
        IJobDispatcher dispatcher,
        LoopbackServerOptions options)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _queries = repository as ITailorJobQueryRepository
            ?? throw new ArgumentException("The repository must support job queries.", nameof(repository));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (_options.Address != "127.0.0.1" ||
            _options.Port != LoopbackServerOptions.DefaultPort ||
            _options.MaximumRequestBodyBytes is < 262_144 or > 4_194_304 ||
            _options.MaximumScreenshotBytes is < 65_536 or > 3_145_728 ||
            _options.MaximumScreenshotBytes > _options.MaximumRequestBodyBytes ||
            _options.MaximumPdfBytes <= 0 ||
            _options.MaxAttempts is < 1 or > 100 ||
            _options.AdditionalArtifactRootDirectories.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("The loopback server options are invalid.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(_options.ArtifactRootDirectory))
        {
            throw new ArgumentException("An artifact root directory is required.", nameof(options));
        }
    }

    public bool IsRunning => _application is not null;
    public Uri BaseAddress => new($"http://{_options.Address}:{_options.Port}");

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_application is not null)
            {
                return;
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server =>
            {
                server.AddServerHeader = false;
                server.Limits.MaxRequestBodySize = _options.MaximumRequestBodyBytes;
                server.Listen(IPAddress.Loopback, _options.Port);
            });
            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.SerializerOptions.MaxDepth = 32;
            });

            var application = builder.Build();
            application.Use(async (context, next) =>
            {
                try
                {
                    if (!ApplyCors(context))
                    {
                        await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "origin_not_allowed")
                            .ConfigureAwait(false);
                        return;
                    }

                    if (HttpMethods.IsOptions(context.Request.Method))
                    {
                        context.Response.StatusCode = StatusCodes.Status204NoContent;
                        return;
                    }

                    await next(context).ConfigureAwait(false);
                }
                catch (BadHttpRequestException exception)
                {
                    if (!context.Response.HasStarted)
                    {
                        var statusCode = exception.StatusCode is >= 400 and < 500
                            ? exception.StatusCode
                            : StatusCodes.Status400BadRequest;
                        await WriteErrorAsync(context, statusCode, "invalid_request")
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                }
                catch
                {
                    if (!context.Response.HasStarted)
                    {
                        await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "server_error")
                            .ConfigureAwait(false);
                    }
                }
            });

            MapEndpoints(application);
            await application.StartAsync(cancellationToken).ConfigureAwait(false);
            _application = application;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_application is null)
            {
                return;
            }

            await _application.StopAsync(cancellationToken).ConfigureAwait(false);
            await _application.DisposeAsync().ConfigureAwait(false);
            _application = null;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycle.Dispose();
    }

    private void MapEndpoints(WebApplication application)
    {
        application.MapGet("/tailor/health", () => Results.Json(new
        {
            ok = true,
            ready = _dispatcher.IsRunning,
            service = "Rorex Auto Resume",
            status = _dispatcher.IsRunning ? "ready" : "starting",
            workers = _dispatcher.WorkerCount
        }));

        application.MapPost("/tailor", (Delegate)SubmitAsync);
        application.MapGet("/tailor/recovery/latest", (Delegate)GetLatestRecoveryAsync);
        application.MapGet("/tailor/{requestId:guid}", (Delegate)GetStatusAsync);
        application.MapPost("/tailor/{requestId:guid}/cancel", (Delegate)CancelAsync);
        application.MapGet("/tailor/{requestId:guid}/pdf", (Delegate)GetPdfAsync);
        application.MapPost("/screenshots", (Delegate)SaveScreenshotAsync);
        application.MapGet("/screenshots", (Delegate)GetScreenshot);
    }

    private async Task<IResult> SaveScreenshotAsync(HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(_options.ScreenshotRootDirectory))
        {
            return Error(StatusCodes.Status503ServiceUnavailable, "screenshot_directory_not_configured");
        }

        if (!string.Equals(context.Request.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return Error(StatusCodes.Status415UnsupportedMediaType, "jpeg_content_type_required");
        }

        var filename = context.Request.Query["filename"].ToString().Trim();
        if (!IsValidScreenshotFilename(filename))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_screenshot_filename");
        }

        if (context.Request.ContentLength > _options.MaximumScreenshotBytes)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, "screenshot_too_large");
        }

        var initialCapacity = context.Request.ContentLength is > 0
            ? checked((int)context.Request.ContentLength.Value)
            : 64 * 1024;
        await using var buffer = new MemoryStream(initialCapacity);
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        if (buffer.Length is < 4 || buffer.Length > _options.MaximumScreenshotBytes)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, "screenshot_too_large");
        }

        var bytes = buffer.GetBuffer();
        var byteLength = checked((int)buffer.Length);
        if (bytes[0] != 0xFF || bytes[1] != 0xD8 ||
            bytes[byteLength - 2] != 0xFF || bytes[byteLength - 1] != 0xD9)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_jpeg");
        }

        var root = Path.GetFullPath(_options.ScreenshotRootDirectory);
        Directory.CreateDirectory(root);
        string? savedPath = null;
        for (var index = 0; index < 1_000; index++)
        {
            var candidateName = index == 0
                ? filename
                : $"{Path.GetFileNameWithoutExtension(filename)} ({index + 1}).jpg";
            var candidate = Path.GetFullPath(Path.Combine(root, candidateName));
            if (!candidate.StartsWith(
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_screenshot_filename");
            }

            try
            {
                await using var output = new FileStream(
                    candidate,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                await output.WriteAsync(
                    bytes.AsMemory(0, byteLength),
                    context.RequestAborted).ConfigureAwait(false);
                await output.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                savedPath = candidate;
                break;
            }
            catch (IOException) when (File.Exists(candidate))
            {
            }
            catch
            {
                try { File.Delete(candidate); } catch { }
                throw;
            }
        }

        if (savedPath is null)
        {
            return Error(StatusCodes.Status409Conflict, "screenshot_name_exhausted");
        }

        return Results.Json(new
        {
            ok = true,
            filename = Path.GetFileName(savedPath),
            bytes = buffer.Length
        });
    }

    private IResult GetScreenshot(HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(_options.ScreenshotRootDirectory))
        {
            return Error(StatusCodes.Status503ServiceUnavailable, "screenshot_directory_not_configured");
        }

        var filename = context.Request.Query["filename"].ToString().Trim();
        if (!IsValidScreenshotFilename(filename))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_screenshot_filename");
        }

        var root = Path.GetFullPath(_options.ScreenshotRootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, filename));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!path.StartsWith(root, comparison) || !File.Exists(path))
        {
            return Error(StatusCodes.Status404NotFound, "screenshot_not_found");
        }

        return Results.File(path, "image/jpeg", enableRangeProcessing: false);
    }

    private static bool IsValidScreenshotFilename(string filename) =>
        filename.Length is >= 5 and <= 180 &&
        Path.GetFileName(filename) == filename &&
        filename.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        Path.GetExtension(filename).Equals(".jpg", StringComparison.OrdinalIgnoreCase);

    private async Task<IResult> SubmitAsync(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            return Error(StatusCodes.Status415UnsupportedMediaType, "json_content_type_required");
        }

        var key = context.Request.Headers["Idempotency-Key"].ToString();
        if (!IsValidIdempotencyKey(key))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_idempotency_key");
        }

        SubmitTailorJobRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<SubmitTailorJobRequest>(
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_json");
        }

        if (request is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_json");
        }

        var validation = _validator.Validate(request);
        if (!validation.IsValid)
        {
            return Results.Json(
                new
                {
                    error = "validation_failed",
                    fields = validation.Errors.Select(value => new
                    {
                        field = value.Field,
                        code = value.Code,
                        message = value.Message
                    })
                },
                statusCode: StatusCodes.Status400BadRequest);
        }

        var input = _validator.ToInput(request);
        TailorSubmissionResult submission;
        try
        {
            submission = await _repository.SubmitLatestAsync(
                    input,
                    key,
                    DateTimeOffset.UtcNow,
                    _options.MaxAttempts,
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (DuplicateIdempotencyKeyException)
        {
            return Error(StatusCodes.Status409Conflict, "idempotency_conflict");
        }

        if (submission.Disposition == TailorSubmissionDisposition.Superseded)
        {
            return Error(StatusCodes.Status409Conflict, "submission_superseded");
        }

        if (submission.Disposition == TailorSubmissionDisposition.Replaced)
        {
            await _dispatcher.RestartAsync(
                    submission.Job.Id,
                    submission.Revision,
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        else if (submission.Disposition == TailorSubmissionDisposition.Created)
        {
            await _dispatcher.EnqueueAsync(submission.Job.Id, context.RequestAborted).ConfigureAwait(false);
        }

        var response = ToPublicSubmit(
            submission.Job,
            submission.RequestId,
            submission.Disposition == TailorSubmissionDisposition.Replaced);
        if (submission.Disposition == TailorSubmissionDisposition.Replayed)
        {
            return Results.Json(response);
        }

        return Results.Json(
            response,
            statusCode: StatusCodes.Status202Accepted);
    }

    private async Task<IResult> GetLatestRecoveryAsync(HttpContext context)
    {
        var rawRequestId = context.Request.Query["requestId"].ToString().Trim();
        var rawJobUrl = context.Request.Query["jobUrl"].ToString().Trim();
        var legalName = context.Request.Query["legalName"].ToString().Trim();
        var company = context.Request.Query["company"].ToString().Trim();
        var title = context.Request.Query["title"].ToString().Trim();
        var clientInstanceId = context.Request.Query["clientInstanceId"].ToString().Trim();
        if (rawRequestId.Length > 64 || rawJobUrl.Length > 2_048 ||
            legalName.Length > SubmitTailorJobRequestValidator.LegalNameMaximumLength ||
            company.Length > 80 || title.Length > 160 ||
            clientInstanceId.Length > SubmitTailorJobRequestValidator.ClientInstanceIdMaximumLength ||
            (clientInstanceId.Length > 0 &&
             !Guid.TryParseExact(clientInstanceId, "D", out _)))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_recovery_match");
        }

        if (clientInstanceId.Length > 0)
        {
            clientInstanceId = Guid.ParseExact(clientInstanceId, "D").ToString("D");
        }

        Guid? requestId = null;
        if (rawRequestId.Length > 0)
        {
            if (!Guid.TryParse(rawRequestId, out var parsedRequestId))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_recovery_match");
            }

            requestId = parsedRequestId;
        }

        Uri? jobUrl = null;
        if (rawJobUrl.Length > 0 &&
            (!Uri.TryCreate(rawJobUrl, UriKind.Absolute, out jobUrl) ||
             (jobUrl.Scheme != Uri.UriSchemeHttp && jobUrl.Scheme != Uri.UriSchemeHttps)))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_recovery_match");
        }

        var identityKey = legalName.Length > 0 && company.Length > 0 && title.Length > 0
            ? TailorJobIdentity.CreateKey(clientInstanceId, legalName, company, title)
            : null;
        if (requestId is null &&
            jobUrl is null &&
            (company.Length == 0 || title.Length == 0))
        {
            return Error(StatusCodes.Status400BadRequest, "recovery_match_required");
        }

        if (requestId is null && legalName.Length == 0)
        {
            return Error(StatusCodes.Status400BadRequest, "legal_name_required");
        }

        TailorJob? job;
        if (requestId is { } exactRequestId)
        {
            var resolution = await _repository.ResolveRequestAsync(
                    exactRequestId,
                    context.RequestAborted)
                .ConfigureAwait(false);
            job = resolution?.Job;
        }
        else
        {
            job = await _queries.FindLatestCompletedAsync(
                    jobUrl,
                    identityKey,
                    clientInstanceId,
                    legalName,
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        if (job?.Resume is null || job.Artifact is null)
        {
            return Error(StatusCodes.Status404NotFound, "recovery_not_found");
        }

        try
        {
            var path = ValidateArtifactPath(job.Artifact.FullPath);
            await PdfFileValidator.ValidateFileAsync(
                    path,
                    _options.MaximumPdfBytes,
                    context.RequestAborted)
                .ConfigureAwait(false);
            if (new FileInfo(path).Length != job.Artifact.ByteLength ||
                !await HashMatchesAsync(path, job.Artifact.Sha256, context.RequestAborted)
                    .ConfigureAwait(false))
            {
                return Error(StatusCodes.Status404NotFound, "recovery_not_found");
            }

            return Results.Json(TailorRecoveryResponse.FromJob(job));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Error(StatusCodes.Status404NotFound, "recovery_not_found");
        }
    }

    private async Task<IResult> GetStatusAsync(Guid requestId, HttpContext context)
    {
        var submission = await _repository.ResolveRequestAsync(requestId, context.RequestAborted)
            .ConfigureAwait(false);
        if (submission is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }

        return submission.IsCurrent
            ? Results.Json(ToPublicStatus(submission.Job, requestId))
            : Error(StatusCodes.Status409Conflict, "submission_superseded");
    }

    private async Task<IResult> CancelAsync(Guid requestId, HttpContext context)
    {
        string? reason = null;
        if (context.Request.ContentLength is > 0)
        {
            if (!context.Request.HasJsonContentType())
            {
                return Error(StatusCodes.Status415UnsupportedMediaType, "json_content_type_required");
            }

            CancelTailorJobRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<CancelTailorJobRequest>(
                    cancellationToken: context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_json");
            }

            reason = request?.Reason?.Trim();
            if (reason?.Length > 200)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_reason");
            }
        }

        var submission = await _repository.ResolveRequestAsync(requestId, context.RequestAborted)
            .ConfigureAwait(false);
        if (submission is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }

        if (!submission.IsCurrent)
        {
            return Error(StatusCodes.Status409Conflict, "submission_superseded");
        }

        TailorJob? job;
        try
        {
            job = await _dispatcher.CancelAsync(submission.Job.Id, reason, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            job = await _repository.GetAsync(submission.Job.Id, context.RequestAborted).ConfigureAwait(false);
        }

        return job is null
            ? Error(StatusCodes.Status404NotFound, "not_found")
            : Results.Json(ToPublicStatus(job, requestId));
    }

    private async Task<IResult> GetPdfAsync(Guid requestId, HttpContext context)
    {
        var submission = await _repository.ResolveRequestAsync(requestId, context.RequestAborted)
            .ConfigureAwait(false);
        if (submission is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }

        if (!submission.IsCurrent)
        {
            return Error(StatusCodes.Status409Conflict, "submission_superseded");
        }

        var job = submission.Job;
        if (job.Status != TailorJobStatus.Completed || job.Artifact is null)
        {
            return Error(StatusCodes.Status409Conflict, "pdf_not_available");
        }

        string path;
        try
        {
            path = ValidateArtifactPath(job.Artifact.FullPath);
            await PdfFileValidator.ValidateFileAsync(path, _options.MaximumPdfBytes, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch
        {
            return Error(StatusCodes.Status410Gone, "pdf_unavailable");
        }

        if (new FileInfo(path).Length != job.Artifact.ByteLength ||
            !await HashMatchesAsync(path, job.Artifact.Sha256, context.RequestAborted).ConfigureAwait(false))
        {
            return Error(StatusCodes.Status410Gone, "pdf_unavailable");
        }

        return Results.File(
            path,
            "application/pdf",
            job.Artifact.FileName,
            enableRangeProcessing: false);
    }

    private bool ApplyCors(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;
        }

        if (!ChromeExtensionOriginRegex().IsMatch(origin))
        {
            return false;
        }

        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.Vary = "Origin";
        context.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
        context.Response.Headers.AccessControlAllowHeaders = "Content-Type, Idempotency-Key";
        context.Response.Headers.AccessControlMaxAge = "600";
        if (context.Request.Headers["Access-Control-Request-Private-Network"]
            .ToString().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
        }

        return true;
    }

    private string ValidateArtifactPath(string candidate)
    {
        var path = Path.GetFullPath(candidate);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var isContained = _options.AdditionalArtifactRootDirectories
            .Prepend(_options.ArtifactRootDirectory)
            .Select(root => Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar)
            .Any(root => path.StartsWith(root, comparison));
        if (!isContained || Path.GetExtension(path) != ".pdf")
        {
            throw new InvalidDataException("The artifact path is invalid.");
        }

        return path;
    }

    private static TailorJobStatusResponse ToPublicStatus(TailorJob job, Guid? requestId = null)
    {
        var response = TailorJobStatusResponse.FromJob(job, requestId);
        return response with
        {
            Message = job.Status == TailorJobStatus.Failed
                ? "Tailoring failed. See the desktop app for details."
                : response.Message,
            Error = job.Status == TailorJobStatus.Failed
                ? "Tailoring failed. See the desktop app for details."
                : null
        };
    }

    private static SubmitTailorJobResponse ToPublicSubmit(
        TailorJob job,
        Guid? requestId = null,
        bool replaced = false)
    {
        var response = SubmitTailorJobResponse.FromJob(job, requestId, replaced);
        return response with
        {
            Message = job.Status == TailorJobStatus.Failed
                ? "Tailoring failed. See the desktop app for details."
                : response.Message
        };
    }

    private static bool IsValidIdempotencyKey(string value) =>
        value.Length is >= 1 and <= 128 &&
        value.All(character => character is >= '!' and <= '~');

    private static IResult Error(int statusCode, string code) =>
        Results.Json(new { error = code }, statusCode: statusCode);

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string code)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(
            new { error = code },
            context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<bool> HashMatchesAsync(
        string path,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (expectedHash.Length != 64)
        {
            return false;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actual = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        byte[] expected;
        try
        {
            expected = Convert.FromHexString(expectedHash);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    [GeneratedRegex("^chrome-extension://[a-p]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ChromeExtensionOriginRegex();
}
