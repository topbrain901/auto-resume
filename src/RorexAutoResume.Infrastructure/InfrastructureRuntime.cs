using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Configuration;
using RorexAutoResume.Core.Retry;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Dispatching;
using RorexAutoResume.Infrastructure.Http;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Infrastructure;

public sealed record InfrastructureRuntimeOptions
{
    public required AutoResumeSettings Settings { get; init; }
    public IReadOnlyList<CandidateProjectSettings> CandidateProjects { get; init; } = [];
    public string? LibreOfficeExecutablePath { get; init; }
    public string? ScreenshotDirectory { get; init; }
    public IHtmlToPdfCallback? HtmlToPdfCallback { get; init; }
    public Func<string, ResumeAppearance?>? AppearanceResolver { get; init; }
}

/// <summary>
/// Composition-facing owner for persistence, dispatching, artifacts, and the
/// loopback server.
/// </summary>
public sealed class InfrastructureRuntime : IAsyncDisposable
{
    private InfrastructureRuntime(
        SqliteTailorJobRepository jobs,
        JsonAutoResumeSettingsStore settingsStore,
        JsonInfrastructureAppSettingsStore appSettingsStore,
        ResumeArtifactPipeline artifacts,
        LayeredPdfConverter pdfConverters,
        JobDispatcher dispatcher,
        LoopbackTailorServer server)
    {
        Jobs = jobs;
        SettingsStore = settingsStore;
        AppSettingsStore = appSettingsStore;
        Artifacts = artifacts;
        PdfConverters = pdfConverters;
        Dispatcher = dispatcher;
        Server = server;
    }

    public SqliteTailorJobRepository Jobs { get; }
    public ITailorJobQueryRepository JobQueries => Jobs;
    public ITailorJobMaintenanceRepository JobMaintenance => Jobs;
    public JsonAutoResumeSettingsStore SettingsStore { get; }
    public JsonInfrastructureAppSettingsStore AppSettingsStore { get; }
    public ResumeArtifactPipeline Artifacts { get; }
    public LayeredPdfConverter PdfConverters { get; }
    public JobDispatcher Dispatcher { get; }
    public LoopbackTailorServer Server { get; }

    public static async Task<InfrastructureRuntime> CreateAsync(
        InfrastructureRuntimeOptions options,
        IEnumerable<ITailorWorker> workers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Settings);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Rorex Auto Resume Infrastructure requires Windows.");
        }

        var workerPool = workers?.ToArray() ?? throw new ArgumentNullException(nameof(workers));
        if (workerPool.Length is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(workers), "Supply between 1 and 10 workers.");
        }

        var settings = options.Settings;
        if (workerPool.Length != settings.MaxConcurrentJobs)
        {
            throw new ArgumentException(
                "The browser worker pool must match the configured maximum concurrent jobs.",
                nameof(workers));
        }

        var dataDirectory = Path.GetFullPath(settings.DataDirectory);
        var artifactDirectory = Path.GetFullPath(settings.ArtifactDirectory);
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(artifactDirectory);

        var jobs = new SqliteTailorJobRepository(Path.Combine(dataDirectory, "tailor-jobs.sqlite3"));
        await jobs.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var settingsStore = new JsonAutoResumeSettingsStore(Path.Combine(dataDirectory, "settings.json"));
        var appSettingsStore = new JsonInfrastructureAppSettingsStore(
            Path.Combine(dataDirectory, "infrastructure-settings.json"));

        var converterCandidates = new List<IPdfConverter>
        {
            // Prefer Word for exact DOCX layout, but do not make it a single
            // point of failure when Word is busy or has a document lock.
            new WordComPdfConverter(),
            new LibreOfficePdfConverter(options.LibreOfficeExecutablePath)
        };
        if (options.HtmlToPdfCallback is not null)
        {
            converterCandidates.Add(new HtmlCallbackPdfConverter(options.HtmlToPdfCallback));
        }

        var pdfConverters = new LayeredPdfConverter(
            converterCandidates,
            settings.MaximumArtifactBytes);
        var artifacts = new ResumeArtifactPipeline(
            artifactDirectory,
            new OpenXmlResumeDocxRenderer(),
            pdfConverters,
            settings.MaximumArtifactBytes,
            legalName => CandidateProjectRouting.ResolveArtifactDirectory(
                options.CandidateProjects,
                legalName),
            options.AppearanceResolver);
        var retryPolicy = new ExponentialBackoffRetryPolicy(new RetryPolicyOptions
        {
            MaximumAttempts = settings.MaxAttempts,
            BaseDelay = settings.RetryBaseDelay,
            MaximumDelay = settings.RetryMaximumDelay
        });
        var dispatcher = new JobDispatcher(
            jobs,
            artifacts,
            workerPool,
            retryPolicy,
            settings.PollInterval,
            settings.WorkerTimeout,
            usageGate: new SharedUsageGate(
                // One configured browser worker prepares one resume at a time.
                // Keep the shared gate only for account-wide throttle cooldowns.
                maximumConcurrency: workerPool.Length,
                minimumStartInterval: TimeSpan.Zero));
        var server = new LoopbackTailorServer(
            jobs,
            dispatcher,
            new LoopbackServerOptions
            {
                ArtifactRootDirectory = artifactDirectory,
                ScreenshotRootDirectory = string.IsNullOrWhiteSpace(options.ScreenshotDirectory)
                    ? Path.Combine(artifactDirectory, "Submission Screenshots")
                    : Path.GetFullPath(options.ScreenshotDirectory),
                AdditionalArtifactRootDirectories = options.CandidateProjects
                    .Select(candidate => candidate.ArtifactDirectory)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(Path.GetFullPath)
                    .Distinct(OperatingSystem.IsWindows()
                        ? StringComparer.OrdinalIgnoreCase
                        : StringComparer.Ordinal)
                    .ToArray(),
                MaximumPdfBytes = settings.MaximumArtifactBytes,
                MaximumRequestBodyBytes = 4_194_304,
                MaxAttempts = settings.MaxAttempts
            });
        return new InfrastructureRuntime(
            jobs,
            settingsStore,
            appSettingsStore,
            artifacts,
            pdfConverters,
            dispatcher,
            server);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await Dispatcher.StartAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Server.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await Dispatcher.StopAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await Server.StopAsync(cancellationToken).ConfigureAwait(false);
        await Dispatcher.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync().ConfigureAwait(false);
        await Dispatcher.DisposeAsync().ConfigureAwait(false);
        await Jobs.DisposeAsync().ConfigureAwait(false);
    }
}
