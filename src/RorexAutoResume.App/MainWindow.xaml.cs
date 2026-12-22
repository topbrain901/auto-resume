using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Configuration;
using RorexAutoResume.Core.Contracts;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Json;
using RorexAutoResume.Core.Models;
using RorexAutoResume.Core.Validation;
using RorexAutoResume.Infrastructure;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Codex;
using RorexAutoResume.Infrastructure.Persistence;
using RorexAutoResume.Infrastructure.Proxy;
using RorexAutoResume.Infrastructure.Security;

namespace RorexAutoResume.App;

public partial class MainWindow : Window
{
    private const int MaximumWorkerCount = 10;
    private const int JobPageSize = 50;
    private const int MaximumSearchResults = 500;
    private const int MaximumLoadedJobs = 100_000;
    private const int RuntimeHealthFailureThreshold = 3;
    private static readonly TimeSpan RuntimeHealthInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RuntimeHealthTimeout = TimeSpan.FromSeconds(5);

    public const string DefaultProjectUrl =
        "https://chatgpt.com/g/g-p-6aaabab01bd0819195c9797956260ad3/project";

    private readonly ObservableCollection<WorkerCardViewModel> _workerCards = [];
    private readonly ObservableCollection<JobRowViewModel> _jobs = [];
    private readonly ObservableCollection<JobRowViewModel> _searchResults = [];
    private readonly ObservableCollection<CandidateProjectRowViewModel> _candidateProjects = [];
    private readonly List<WebView2CompositionControl> _workerViews = [];
    private readonly List<ResumeSourceRoutingWorker> _workers = [];
    private readonly Dictionary<Guid, int> _jobWorkers = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _jobRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _runtimeRecoveryLock = new(1, 1);
    private readonly HttpClient _runtimeHealthClient = new(new SocketsHttpHandler
    {
        UseProxy = false
    });
    private readonly ProxyProbeService _proxyProbeService = new();
    private readonly SubmitTailorJobRequestValidator _manualJobValidator = new();
    private readonly ResumeResponseParser _manualResumeParser = new();
    private readonly string _bootstrapDataDirectory;
    private JsonInfrastructureAppSettingsStore? _settingsStore;
    private DpapiProxyCredentialStore? _proxyCredentialStore;
    private ProxyCredentials? _proxyCredentials;
    private InfrastructureAppSettings? _settings;
    private CoreWebView2Environment? _webViewEnvironment;
    private WebView2? _pdfView;
    private InfrastructureRuntime? _runtime;
    private Task? _runtimeHealthWatchdog;
    private bool _initialized;
    private bool _allowClose;
    private bool _isClosing;
    private bool _hasMoreJobs;
    private bool _isLoadingMoreJobs;
    private bool _updatingJobSelection;
    private bool _updatingWorkerPreviewSelection;
    private int _loadedJobLimit = JobPageSize;
    private int _previewWorkerIndex;

    public MainWindow()
    {
        InitializeComponent();
        _bootstrapDataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RorexAutoResume");
        WorkerList.ItemsSource = _workerCards;
        JobsGrid.ItemsSource = _jobs;
        SearchResultsGrid.ItemsSource = _searchResults;
        CandidateProjectsGrid.ItemsSource = _candidateProjects;
        CustomizeCandidateCombo.ItemsSource = _candidateProjects;
        CustomizeCandidateCombo.DisplayMemberPath = nameof(CandidateProjectRowViewModel.DisplayName);
        LoadResumeFonts();
        InitializeTheme();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            SetStatus("Loading settings and shared browser session…");
            Directory.CreateDirectory(_bootstrapDataDirectory);
            _settingsStore = new JsonInfrastructureAppSettingsStore(
                Path.Combine(_bootstrapDataDirectory, "infrastructure-settings.json"));
            _proxyCredentialStore = new DpapiProxyCredentialStore(
                Path.Combine(_bootstrapDataDirectory, "secrets"));
            _settings = await _settingsStore.LoadAsync(_lifetime.Token) ?? CreateDefaults();
            _proxyCredentials = await _proxyCredentialStore.GetAsync(_lifetime.Token);
            _settings = _settings with
            {
                Proxy = ProxyConfiguration.NormalizeAndValidate(_settings.Proxy) with
                {
                    HasCredentials = _proxyCredentials is not null
                }
            };
            PopulateSettingsControls(_settings);
            await InitializeWebViewsAsync(_settings, _lifetime.Token);

            if (_settings.ArtifactDirectoryConfirmed)
            {
                await StartRuntimeAsync(_lifetime.Token);
            }
            else
            {
                ShowApiState(false, "Confirm an output folder in Settings to start the service.");
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowError("Startup failed", exception);
            ShowApiState(false, "Startup failed. Review Settings and try again.");
        }
        finally
        {
            _runtimeHealthWatchdog ??= RunRuntimeHealthWatchdogAsync(_lifetime.Token);
        }
    }

    private InfrastructureAppSettings CreateDefaults()
    {
        var output = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Rorex Auto Resume");
        return new InfrastructureAppSettings
        {
            Runtime = new AutoResumeSettings
            {
                DataDirectory = _bootstrapDataDirectory,
                ArtifactDirectory = output,
                WorkerExecutablePath = Environment.ProcessPath ?? AppContext.BaseDirectory,
                MaxConcurrentJobs = 1,
                MaxAttempts = 3,
                WorkerTimeout = TimeSpan.FromMinutes(5),
                PollInterval = TimeSpan.FromSeconds(2),
                RetryBaseDelay = TimeSpan.FromSeconds(3),
                RetryMaximumDelay = TimeSpan.FromMinutes(2),
                MaximumArtifactBytes = 6L * 1024 * 1024
            },
            ChatGptProjectUrl = DefaultProjectUrl,
            SharedWebViewUserDataDirectory = Path.Combine(_bootstrapDataDirectory, "WebView2"),
            LibreOfficeExecutablePath = string.Empty,
            ScreenshotDirectory = Path.Combine(output, "Submission Screenshots"),
            ArtifactDirectoryConfirmed = false
        };
    }

    private async Task InitializeWebViewsAsync(
        InfrastructureAppSettings settings,
        CancellationToken cancellationToken)
    {
        var initialProjectUrl = settings.CandidateProjects
            .Where(candidate => candidate.ResumeSource == ResumeJsonSource.ChatGpt)
            .Select(candidate => candidate.ChatGptProjectUrl)
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));
        if (string.IsNullOrWhiteSpace(initialProjectUrl))
        {
            initialProjectUrl = settings.ChatGptProjectUrl;
        }

        // Saving from Settings rebuilds the browsers while another tab is shown.
        // Return there once they are ready.
        var returnTab = MainTabs.SelectedItem;
        try
        {
            await CreateWebViewsAsync(settings, initialProjectUrl, cancellationToken);
        }
        finally
        {
            if (!_isClosing &&
                returnTab is not null &&
                ReferenceEquals(MainTabs.SelectedItem, DashboardTab))
            {
                MainTabs.SelectedItem = returnTab;
            }
        }
    }

    /// <summary>
    /// The browsers live on the Dashboard tab, and a WebView2 control does not
    /// finish initializing until it has a window, which only happens while its
    /// tab is shown. Without this, a restart started from Settings waits forever.
    /// </summary>
    private void ShowBrowserHost()
    {
        if (!ReferenceEquals(MainTabs.SelectedItem, DashboardTab))
        {
            MainTabs.SelectedItem = DashboardTab;
        }
    }

    private async Task CreateWebViewsAsync(
        InfrastructureAppSettings settings,
        string initialProjectUrl,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(settings.SharedWebViewUserDataDirectory);
        var browserArguments = ProxyConfiguration.BuildBrowserArguments(settings.Proxy);
        var environmentOptions = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = browserArguments
        };
        _webViewEnvironment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: settings.SharedWebViewUserDataDirectory,
            options: environmentOptions);

        var pdfView = new WebView2
        {
            Width = 2,
            Height = 2,
            Visibility = Visibility.Hidden,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        Panel.SetZIndex(pdfView, -100);
        PreviewHost.Children.Add(pdfView);
        ShowBrowserHost();
        await pdfView.EnsureCoreWebView2Async(_webViewEnvironment);
        _pdfView = pdfView;

        for (var number = 1; number <= settings.Runtime.MaxConcurrentJobs; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var view = new WebView2CompositionControl
            {
                DefaultBackgroundColor = System.Drawing.Color.White,
                Visibility = Visibility.Visible,
                IsHitTestVisible = number == 1
            };
            Panel.SetZIndex(view, number == 1 ? 100 : 0);
            PreviewHost.Children.Add(view);
            // Shown again for each worker in case the tab was changed meanwhile.
            ShowBrowserHost();
            await view.EnsureCoreWebView2Async(_webViewEnvironment);
            var core = view.CoreWebView2;
            ConfigureBrowser(core, settings.Proxy, _proxyCredentials);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                ChatGptDomAdapter.StatusObserverScript);

            var card = new WorkerCardViewModel
            {
                Number = number,
                State = WorkerUiState.Idle,
                Url = initialProjectUrl
            };
            core.SourceChanged += (_, _) => card.Url = core.Source;
            var diagnosticsDirectory = Path.Combine(settings.Runtime.DataDirectory, "diagnostics");
            var chatGptWorker = new ChatGptWebViewWorker(
                number,
                view,
                input => CandidateProjectRouting.Resolve(
                    _settings?.CandidateProjects ?? [],
                    input.LegalName),
                () => _settings?.Runtime.PollInterval ?? TimeSpan.FromSeconds(2),
                diagnosticsDirectory);
            var codexWorker = new CodexCliTailorWorker(
                number,
                () => _settings?.Codex ?? new CodexCliSettings(),
                input => CandidateProjectRouting.ResolveCodexPrompt(
                    _settings?.CandidateProjects ?? [],
                    input.LegalName),
                Path.Combine(settings.Runtime.DataDirectory, "codex"),
                diagnosticsDirectory);
            var worker = new ResumeSourceRoutingWorker(
                number,
                chatGptWorker,
                codexWorker,
                input => CandidateProjectRouting.ResolveSource(
                    _settings?.CandidateProjects ?? [],
                    input.LegalName));
            worker.StatusChanged += Worker_StatusChanged;
            _workerViews.Add(view);
            _workerCards.Add(card);
            _workers.Add(worker);
        }

        WorkerList.SelectedIndex = 0;
        _workerViews[0].CoreWebView2.Navigate(initialProjectUrl);
        var proxyStatus = settings.Proxy.Enabled
            ? $" through {ProxyConfiguration.Describe(settings.Proxy)}"
            : string.Empty;
        SetStatus($"Browser workers initialized{proxyStatus}. Sign in through the preview if needed.");
    }

    private static void ConfigureBrowser(
        CoreWebView2 core,
        GlobalProxySettings proxy,
        ProxyCredentials? credentials)
    {
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        if (proxy.Enabled && credentials is not null)
        {
            core.BasicAuthenticationRequested += (_, args) =>
            {
                if (ProxyConfiguration.MatchesChallengeUri(proxy, args.Uri))
                {
                    args.Response.UserName = credentials.UserName;
                    args.Response.Password = credentials.Password;
                }
                else
                {
                    args.Cancel = true;
                }
            };
        }
    }

    private async Task StartRuntimeAsync(CancellationToken cancellationToken)
    {
        if (_runtime is not null || _settings is null)
        {
            return;
        }

        ValidateWritableOutput(_settings.Runtime.ArtifactDirectory);
        SetStatus("Starting queue and loopback API…");
        var runtime = await InfrastructureRuntime.CreateAsync(
            new InfrastructureRuntimeOptions
            {
                Settings = _settings.Runtime,
                CandidateProjects = _settings.CandidateProjects,
                LibreOfficeExecutablePath = NullIfWhiteSpace(_settings.LibreOfficeExecutablePath),
                ScreenshotDirectory = string.IsNullOrWhiteSpace(_settings.ScreenshotDirectory)
                    ? Path.Combine(_settings.Runtime.ArtifactDirectory, "Submission Screenshots")
                    : _settings.ScreenshotDirectory,
                HtmlToPdfCallback = _pdfView is null ? null : new WebViewPdfCallback(_pdfView),
                AppearanceResolver = legalName => CandidateProjectRouting.ResolveAppearance(
                    _settings?.CandidateProjects,
                    legalName)
            },
            _workers,
            cancellationToken);
        try
        {
            runtime.Dispatcher.JobChanged += Dispatcher_JobChanged;
            await runtime.StartAsync(cancellationToken);
            _runtime = runtime;
            ShowApiState(true, $"Listening on {runtime.Server.BaseAddress}");
            await RefreshJobsAsync(cancellationToken);

            var converters = await runtime.PdfConverters.GetStatusAsync(cancellationToken);
            var available = string.Join(", ", converters.Where(value => value.Available).Select(value => value.Name));
            SetStatus($"API ready • PDF: {(available.Length == 0 ? "no converter available" : available)}");
        }
        catch
        {
            runtime.Dispatcher.JobChanged -= Dispatcher_JobChanged;
            await runtime.DisposeAsync();
            throw;
        }
    }

    private async Task StopRuntimeAsync(CancellationToken cancellationToken)
    {
        var runtime = _runtime;
        _runtime = null;
        if (runtime is null)
        {
            return;
        }

        runtime.Dispatcher.JobChanged -= Dispatcher_JobChanged;
        await runtime.StopAsync(cancellationToken);
        await runtime.DisposeAsync();
        ShowApiState(false, "Queue and API stopped.");
    }

    private async Task RestartBrowserRuntimeAsync(CancellationToken cancellationToken)
    {
        await StopRuntimeAsync(cancellationToken);
        DisposeWebViews();
        await InitializeWebViewsAsync(
            _settings ?? throw new InvalidOperationException("Settings have not loaded."),
            cancellationToken);
        await StartRuntimeAsync(cancellationToken);
    }

    private async Task RunRuntimeHealthWatchdogAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(RuntimeHealthInterval, cancellationToken);
                var runtime = _runtime;
                if (runtime is null)
                {
                    consecutiveFailures = 0;
                    continue;
                }

                var healthy = await ProbeRuntimeHealthAsync(runtime, cancellationToken);
                if (!ReferenceEquals(runtime, _runtime))
                {
                    consecutiveFailures = 0;
                    continue;
                }

                if (healthy)
                {
                    consecutiveFailures = 0;
                    continue;
                }

                consecutiveFailures++;
                if (consecutiveFailures < RuntimeHealthFailureThreshold)
                {
                    SetStatus(
                        $"Local API health check failed ({consecutiveFailures}/{RuntimeHealthFailureThreshold}); retrying…");
                    continue;
                }

                consecutiveFailures = 0;
                await RecoverUnhealthyRuntimeAsync(runtime, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> ProbeRuntimeHealthAsync(
        InfrastructureRuntime runtime,
        CancellationToken cancellationToken)
    {
        if (!runtime.Server.IsRunning || !runtime.Dispatcher.IsRunning)
        {
            return false;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RuntimeHealthTimeout);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(runtime.Server.BaseAddress, "/tailor/health"));
            using var response = await _runtimeHealthClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: timeout.Token);
            var root = document.RootElement;
            return root.TryGetProperty("ok", out var ok) &&
                   ok.ValueKind == JsonValueKind.True &&
                   root.TryGetProperty("ready", out var ready) &&
                   ready.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task RecoverUnhealthyRuntimeAsync(
        InfrastructureRuntime unhealthyRuntime,
        CancellationToken cancellationToken)
    {
        if (_isClosing || !ReferenceEquals(unhealthyRuntime, _runtime))
        {
            return;
        }

        if (!await _runtimeRecoveryLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            if (_isClosing || !ReferenceEquals(unhealthyRuntime, _runtime))
            {
                return;
            }

            ShowApiState(false, "Local API is unresponsive. Restarting queue and API…");
            SetStatus("Recovering the local API without clearing jobs or browser sessions…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await StopRuntimeAsync(timeout.Token);
            if (!_isClosing && _settings?.ArtifactDirectoryConfirmed == true)
            {
                await StartRuntimeAsync(timeout.Token);
                SetStatus("Local API recovered automatically.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ShowApiState(false, "Automatic API recovery timed out. Restart the application.");
        }
        catch (Exception exception)
        {
            ShowApiState(false, $"Automatic API recovery failed: {exception.Message}");
        }
        finally
        {
            _runtimeRecoveryLock.Release();
        }
    }

    private void DisposeWebViews()
    {
        PreviewHost.Children.Clear();
        foreach (var worker in _workers)
        {
            worker.Dispose();
        }

        foreach (var view in _workerViews)
        {
            view.Dispose();
        }

        _pdfView?.Dispose();
        _pdfView = null;
        _workerViews.Clear();
        _workers.Clear();
        _workerCards.Clear();
        _jobWorkers.Clear();
        _previewWorkerIndex = 0;
        _webViewEnvironment = null;
    }

    private void Worker_StatusChanged(object? sender, WorkerStatusChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var card = _workerCards[e.WorkerNumber - 1];
            card.State = e.State;
            card.Stage = e.Detail is null ? e.Stage : $"{e.Stage}: {e.Detail}";
            card.Job = e.JobId is { } id ? id.ToString("D") : "No job assigned";
            if (e.JobId is { } jobId)
            {
                _jobWorkers[jobId] = e.WorkerNumber;
            }
        });
    }

    private void Dispatcher_JobChanged(object? sender, Guid jobId) =>
        Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await RefreshJobsAsync(_lifetime.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                SetStatus($"Job refresh failed: {exception.Message}");
            }
        });

    private async Task RefreshJobsAsync(CancellationToken cancellationToken)
    {
        await _jobRefreshLock.WaitAsync(cancellationToken);
        try
        {
            if (_runtime is null)
            {
                _jobs.Clear();
                UpdateJobMetrics(new Dictionary<TailorJobStatus, int>());
                JobsLoadedText.Text = "Showing 0";
                _hasMoreJobs = false;
                UpdateJobSelectionState();
                return;
            }

            var statuses = GetSelectedStatuses();
            var queryLimit = Math.Min(_loadedJobLimit + 1, MaximumLoadedJobs);
            var valuesTask = _runtime.JobQueries.ListAsync(
                new TailorJobQuery(statuses, Limit: queryLimit),
                cancellationToken);
            var countsTask = _runtime.JobQueries.CountByStatusAsync(cancellationToken);
            await Task.WhenAll(valuesTask, countsTask);

            var values = await valuesTask;
            var counts = await countsTask;
            UpdateJobMetrics(counts);
            var selectedIds = _jobs.Where(value => value.IsSelected).Select(value => value.Id).ToHashSet();
            var selectedId = (JobsGrid.SelectedItem as JobRowViewModel)?.Id;
            _hasMoreJobs = values.Count > _loadedJobLimit;
            _updatingJobSelection = true;
            try
            {
                _jobs.Clear();
                foreach (var job in values.Take(_loadedJobLimit))
                {
                    _jobs.Add(new JobRowViewModel
                    {
                        Job = job,
                        IsSelected = selectedIds.Contains(job.Id),
                        WorkerName = _jobWorkers.TryGetValue(job.Id, out var worker) ? worker.ToString("00") : "—"
                    });
                }
            }
            finally
            {
                _updatingJobSelection = false;
            }

            if (selectedId is { } id)
            {
                JobsGrid.SelectedItem = _jobs.FirstOrDefault(value => value.Id == id);
            }

            var total = statuses is null
                ? counts.Values.Sum()
                : statuses.Sum(status => counts.GetValueOrDefault(status));
            JobsLoadedText.Text = _hasMoreJobs
                ? $"Showing {_jobs.Count} of {total} · scroll for more"
                : $"Showing {_jobs.Count} of {total}";
            UpdateJobSelectionState();
        }
        finally
        {
            _jobRefreshLock.Release();
        }
    }

    private async Task ResetAndRefreshJobsAsync(CancellationToken cancellationToken)
    {
        _loadedJobLimit = JobPageSize;
        await RefreshJobsAsync(cancellationToken);
        if (_jobs.Count > 0)
        {
            JobsGrid.ScrollIntoView(_jobs[0]);
        }
    }

    private void UpdateJobMetrics(IReadOnlyDictionary<TailorJobStatus, int> counts)
    {
        QueuedCountText.Text = (
            counts.GetValueOrDefault(TailorJobStatus.Accepted) +
            counts.GetValueOrDefault(TailorJobStatus.Queued) +
            counts.GetValueOrDefault(TailorJobStatus.Retrying)).ToString();
        RunningCountText.Text = (
            counts.GetValueOrDefault(TailorJobStatus.Running) +
            counts.GetValueOrDefault(TailorJobStatus.CancellationRequested)).ToString();
        CompletedCountText.Text = counts.GetValueOrDefault(TailorJobStatus.Completed).ToString();
        IssueCountText.Text = (
            counts.GetValueOrDefault(TailorJobStatus.Failed) +
            counts.GetValueOrDefault(TailorJobStatus.Cancelled)).ToString();
    }

    private IReadOnlyCollection<TailorJobStatus>? GetSelectedStatuses()
    {
        var name = (JobFilterCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
        return name switch
        {
            "Queued" =>
                [TailorJobStatus.Accepted, TailorJobStatus.Queued, TailorJobStatus.Retrying],
            "Running" =>
                [TailorJobStatus.Running, TailorJobStatus.CancellationRequested],
            "Completed" => [TailorJobStatus.Completed],
            "Failed" => [TailorJobStatus.Failed],
            "Cancelled" => [TailorJobStatus.Cancelled],
            _ => null
        };
    }

    private void PopulateSettingsControls(InfrastructureAppSettings settings)
    {
        var selectedName = CandidateProjectRouting.NormalizeLegalName(
            (CustomizeCandidateCombo.SelectedItem as CandidateProjectRowViewModel)?.LegalName);
        _loadingCustomizeAppearance = true;
        _candidateProjects.Clear();
        foreach (var candidate in settings.CandidateProjects)
        {
            _candidateProjects.Add(new CandidateProjectRowViewModel
            {
                LegalName = candidate.LegalName,
                ResumeSource = candidate.ResumeSource,
                ChatGptProjectUrl = candidate.ChatGptProjectUrl,
                CodexPrompt = candidate.CodexPrompt,
                ArtifactDirectory = string.IsNullOrWhiteSpace(candidate.ArtifactDirectory)
                    ? settings.Runtime.ArtifactDirectory
                    : candidate.ArtifactDirectory,
                Appearance = candidate.Appearance?.Normalize() ?? ResumeAppearance.Default
            });
        }

        if (_candidateProjects.Count == 0)
        {
            _candidateProjects.Add(new CandidateProjectRowViewModel
            {
                ChatGptProjectUrl = settings.ChatGptProjectUrl,
                ArtifactDirectory = settings.Runtime.ArtifactDirectory
            });
        }

        OutputFolderTextBox.Text = settings.Runtime.ArtifactDirectory;
        OutputConfirmedCheckBox.IsChecked = settings.ArtifactDirectoryConfirmed;
        WorkerCountTextBox.Text = settings.Runtime.MaxConcurrentJobs.ToString();
        MaxAttemptsTextBox.Text = settings.Runtime.MaxAttempts.ToString();
        WorkerTimeoutTextBox.Text = settings.Runtime.WorkerTimeout.TotalSeconds.ToString("0.##");
        PollIntervalTextBox.Text = settings.Runtime.PollInterval.TotalSeconds.ToString("0.##");
        RetryBaseTextBox.Text = settings.Runtime.RetryBaseDelay.TotalSeconds.ToString("0.##");
        RetryMaximumTextBox.Text = settings.Runtime.RetryMaximumDelay.TotalSeconds.ToString("0.##");
        LibreOfficeTextBox.Text = settings.LibreOfficeExecutablePath;
        ScreenshotFolderTextBox.Text = string.IsNullOrWhiteSpace(settings.ScreenshotDirectory)
            ? Path.Combine(settings.Runtime.ArtifactDirectory, "Submission Screenshots")
            : settings.ScreenshotDirectory;
        var codex = settings.Codex ?? new CodexCliSettings();
        CodexExecutableTextBox.Text = string.IsNullOrWhiteSpace(codex.ExecutablePath)
            ? CodexCliCommand.DefaultExecutable
            : codex.ExecutablePath;
        CodexModelTextBox.Text = codex.Model;
        SelectCodexReasoningEffort(codex.ReasoningEffort);
        ProxyEnabledCheckBox.IsChecked = settings.Proxy.Enabled;
        ProxySchemeCombo.SelectedIndex =
            settings.Proxy.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ProxyHostTextBox.Text = settings.Proxy.Host;
        ProxyPortTextBox.Text = settings.Proxy.Port.ToString();
        ProxyBypassTextBox.Text = settings.Proxy.BypassList;
        ProxyUserNameTextBox.Text = _proxyCredentials?.UserName ?? string.Empty;
        ProxyPasswordBox.Password = string.Empty;
        _loadingCustomizeAppearance = false;
        RestoreCustomizeCandidate(selectedName);
    }

    private InfrastructureAppSettings ReadSettingsControls()
    {
        if (_settings is null)
        {
            throw new InvalidOperationException("Settings have not loaded.");
        }

        var candidateProjects = ReadCandidateProjects();

        var output = Path.GetFullPath(OutputFolderTextBox.Text.Trim());
        if (OutputConfirmedCheckBox.IsChecked != true)
        {
            throw new ArgumentException("Confirm the output folder before starting the service.");
        }

        ValidateWritableOutput(output);
        var workers = ParseInt(WorkerCountTextBox.Text, "Simultaneous resumes", 1, MaximumWorkerCount);
        var attempts = ParseInt(MaxAttemptsTextBox.Text, "Maximum attempts", 1, 100);
        var timeout = ParseDouble(WorkerTimeoutTextBox.Text, "Worker timeout", 10, 7200);
        var poll = ParseDouble(PollIntervalTextBox.Text, "Poll interval", .25, 30);
        var retryBase = ParseDouble(RetryBaseTextBox.Text, "Retry base delay", .25, 3600);
        var retryMaximum = ParseDouble(RetryMaximumTextBox.Text, "Retry maximum delay", retryBase, 7200);
        var libreOffice = LibreOfficeTextBox.Text.Trim();
        if (libreOffice.Length > 0 && !File.Exists(libreOffice))
        {
            throw new FileNotFoundException("The configured LibreOffice executable does not exist.", libreOffice);
        }
        if (string.IsNullOrWhiteSpace(ScreenshotFolderTextBox.Text))
        {
            throw new ArgumentException("Choose a submission screenshot folder.");
        }
        var screenshotDirectory = Path.GetFullPath(ScreenshotFolderTextBox.Text.Trim());
        ValidateWritableOutput(screenshotDirectory);

        var proxy = ProxyConfiguration.NormalizeAndValidate(new GlobalProxySettings
        {
            Enabled = ProxyEnabledCheckBox.IsChecked == true,
            Scheme = (ProxySchemeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "http",
            Host = ProxyHostTextBox.Text,
            Port = ParseInt(ProxyPortTextBox.Text, "Proxy port", 1, 65535),
            BypassList = ProxyBypassTextBox.Text,
            HasCredentials = ReadProxyCredentials() is not null
        });

        var codex = ReadCodexSettings();

        // The top-level URL is the fallback page for the browser preview. Keep a
        // valid one even when every candidate uses Codex CLI.
        var defaultProjectUrl = candidateProjects
            .Where(candidate => candidate.ResumeSource == ResumeJsonSource.ChatGpt)
            .Select(candidate => candidate.ChatGptProjectUrl)
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url))
            ?? (string.IsNullOrWhiteSpace(_settings.ChatGptProjectUrl)
                ? DefaultProjectUrl
                : _settings.ChatGptProjectUrl);

        return _settings with
        {
            Runtime = _settings.Runtime with
            {
                ArtifactDirectory = output,
                MaxConcurrentJobs = workers,
                MaxAttempts = attempts,
                WorkerTimeout = TimeSpan.FromSeconds(timeout),
                PollInterval = TimeSpan.FromSeconds(poll),
                RetryBaseDelay = TimeSpan.FromSeconds(retryBase),
                RetryMaximumDelay = TimeSpan.FromSeconds(retryMaximum)
            },
            ChatGptProjectUrl = defaultProjectUrl,
            CandidateProjects = candidateProjects,
            LibreOfficeExecutablePath = libreOffice,
            ScreenshotDirectory = screenshotDirectory,
            ArtifactDirectoryConfirmed = true,
            Proxy = proxy,
            Codex = codex
        };
    }

    private CodexCliSettings ReadCodexSettings()
    {
        var executable = CodexExecutableTextBox.Text.Trim().Trim('"');
        if (executable.Length == 0)
        {
            executable = CodexCliCommand.DefaultExecutable;
        }

        var model = CodexModelTextBox.Text.Trim();
        if (model.Length > 0)
        {
            try
            {
                CodexCliCommand.ValidateModel(model);
            }
            catch (TailorWorkerConfigurationException exception)
            {
                throw new ArgumentException(exception.Message);
            }
        }

        var reasoningEffort =
            ((CodexReasoningEffortCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty).Trim();
        if (reasoningEffort.Length > 0)
        {
            try
            {
                CodexCliCommand.ValidateReasoningEffort(reasoningEffort);
            }
            catch (TailorWorkerConfigurationException exception)
            {
                throw new ArgumentException(exception.Message);
            }
        }

        return new CodexCliSettings
        {
            ExecutablePath = executable,
            Model = model,
            ReasoningEffort = reasoningEffort
        };
    }

    private void SelectCodexReasoningEffort(string? value)
    {
        var effort = value?.Trim().ToLowerInvariant() ?? string.Empty;
        var match = CodexReasoningEffortCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, effort, StringComparison.Ordinal));
        if (match is null)
        {
            // Keep a level saved outside this list (for example a model-specific one).
            match = new ComboBoxItem { Content = effort, Tag = effort };
            CodexReasoningEffortCombo.Items.Add(match);
        }

        CodexReasoningEffortCombo.SelectedItem = match;
    }

    /// <summary>
    /// A scrollable text box swallows the mouse wheel even when it cannot scroll
    /// further. Hand the wheel to the Settings page at its top and bottom.
    /// </summary>
    private void NestedScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not TextBox box)
        {
            return;
        }

        var atTop = box.VerticalOffset <= 0;
        var atBottom = box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 1;
        if ((e.Delta > 0 && !atTop) || (e.Delta < 0 && !atBottom))
        {
            return;
        }

        e.Handled = true;
        if (VisualTreeHelper.GetParent(box) is UIElement parent)
        {
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = box
            });
        }
    }

    private IReadOnlyList<CandidateProjectSettings> ReadCandidateProjects()
    {
        if (_candidateProjects.Count == 0)
        {
            throw new ArgumentException("Add at least one candidate and ChatGPT project URL.");
        }

        var result = new List<CandidateProjectSettings>(_candidateProjects.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in _candidateProjects)
        {
            var legalName = row.LegalName.Trim();
            if (legalName.Length == 0)
            {
                throw new ArgumentException("Enter the Legal Name for every candidate project.");
            }

            if (legalName.Length > SubmitTailorJobRequestValidator.LegalNameMaximumLength)
            {
                throw new ArgumentException(
                    $"Legal Name must be {SubmitTailorJobRequestValidator.LegalNameMaximumLength} characters or fewer.");
            }

            var normalizedName = CandidateProjectRouting.NormalizeLegalName(legalName);
            if (!names.Add(normalizedName))
            {
                throw new ArgumentException($"Legal Name '{legalName}' is configured more than once.");
            }

            var projectUrl = row.ChatGptProjectUrl.Trim();
            var codexPrompt = row.CodexPrompt.Trim();
            if (row.UsesCodexCli)
            {
                if (codexPrompt.Length == 0)
                {
                    throw new ArgumentException(
                        $"'{legalName}' uses Codex CLI. Enter the prompt Codex should follow for this candidate.");
                }
            }
            else if (!Uri.TryCreate(projectUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !uri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Enter a valid https://chatgpt.com project URL for '{legalName}'.");
            }
            else
            {
                projectUrl = uri.AbsoluteUri;
            }

            if (string.IsNullOrWhiteSpace(row.ArtifactDirectory))
            {
                throw new ArgumentException(
                    $"Choose a resume output folder for '{legalName}'.");
            }

            var artifactDirectory = Path.GetFullPath(row.ArtifactDirectory.Trim());
            ValidateWritableOutput(artifactDirectory);

            result.Add(new CandidateProjectSettings
            {
                LegalName = legalName,
                ResumeSource = row.ResumeSource,
                ChatGptProjectUrl = projectUrl,
                CodexPrompt = codexPrompt,
                ArtifactDirectory = artifactDirectory,
                Appearance = row.Appearance.Normalize()
            });
        }

        return result;
    }

    private void AddCandidateProject_Click(object sender, RoutedEventArgs e)
    {
        var row = new CandidateProjectRowViewModel();
        _candidateProjects.Add(row);
        CandidateProjectsGrid.SelectedItem = row;
        CandidateProjectsGrid.ScrollIntoView(row);
    }

    private void RemoveCandidateProject_Click(object sender, RoutedEventArgs e)
    {
        if (CandidateProjectsGrid.SelectedItem is CandidateProjectRowViewModel selected)
        {
            _candidateProjects.Remove(selected);
        }
    }

    private void BrowseCandidateOutput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CandidateProjectRowViewModel candidate })
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = string.IsNullOrWhiteSpace(candidate.LegalName)
                ? "Choose this candidate's resume output folder"
                : $"Choose the resume output folder for {candidate.LegalName.Trim()}",
            InitialDirectory = Directory.Exists(candidate.ArtifactDirectory)
                ? candidate.ArtifactDirectory
                : null
        };
        if (dialog.ShowDialog(this) == true)
        {
            candidate.ArtifactDirectory = dialog.FolderName;
        }
    }

    private void LoadCodexPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CandidateProjectRowViewModel candidate })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = string.IsNullOrWhiteSpace(candidate.LegalName)
                ? "Load a Codex CLI prompt"
                : $"Load the Codex CLI prompt for {candidate.LegalName.Trim()}",
            Filter = "Text and Markdown (*.txt;*.md)|*.txt;*.md|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidDataException("The selected prompt file is empty.");
            }

            candidate.CodexPrompt = text;
            SettingsResultText.Text =
                $"Loaded {Path.GetFileName(dialog.FileName)} as the Codex prompt. Save to apply it.";
        }
        catch (Exception exception)
        {
            ShowError("Could not load the prompt file", exception);
        }
    }

    private void BrowseCodexExecutable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the Codex CLI executable",
            Filter = "Codex CLI (codex.exe;codex.cmd)|codex.exe;codex.cmd|Programs (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat"
        };
        if (dialog.ShowDialog(this) == true)
        {
            CodexExecutableTextBox.Text = dialog.FileName;
        }
    }

    private async void TestCodex_Click(object sender, RoutedEventArgs e)
    {
        TestCodexButton.IsEnabled = false;
        SetThemeBrush(CodexTestResultText, TextBlock.ForegroundProperty, "Theme.TextMuted");
        CodexTestResultText.Text = "Checking Codex CLI and sending a one-line test prompt…";
        try
        {
            var codex = ReadCodexSettings();
            var workRoot = Path.Combine(
                _settings?.Runtime.DataDirectory ?? _bootstrapDataDirectory,
                "codex");
            var result = await CodexCliProbe.RunAsync(codex, workRoot, _lifetime.Token);
            SetThemeBrush(CodexTestResultText, TextBlock.ForegroundProperty, result.IsSuccess ? "Theme.SuccessText" : "Theme.DangerText");
            CodexTestResultText.Text = result.Message;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetThemeBrush(CodexTestResultText, TextBlock.ForegroundProperty, "Theme.DangerText");
            CodexTestResultText.Text = exception.Message;
        }
        finally
        {
            if (!_isClosing)
            {
                TestCodexButton.IsEnabled = true;
            }
        }
    }

    private ProxyCredentials? ReadProxyCredentials()
    {
        var userName = ProxyUserNameTextBox.Text.Trim();
        var password = ProxyPasswordBox.Password;
        if (userName.Length == 0 && password.Length == 0)
        {
            return null;
        }

        if (password.Length == 0 &&
            _proxyCredentials is { } existing &&
            existing.UserName.Equals(userName, StringComparison.Ordinal))
        {
            return existing;
        }

        if (userName.Length == 0 || password.Length == 0)
        {
            throw new ArgumentException(
                "Enter both proxy username and password, or clear both fields to disable proxy authentication.");
        }

        return new ProxyCredentials(userName, password);
    }

    private GlobalProxySettings ReadProxySettingsForTest(out ProxyCredentials? credentials)
    {
        credentials = ReadProxyCredentials();
        return ProxyConfiguration.NormalizeAndValidate(new GlobalProxySettings
        {
            Enabled = true,
            Scheme = (ProxySchemeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "http",
            Host = ProxyHostTextBox.Text,
            Port = ParseInt(ProxyPortTextBox.Text, "Proxy port", 1, 65535),
            BypassList = ProxyBypassTextBox.Text,
            HasCredentials = credentials is not null
        });
    }

    private async void TestProxy_Click(object sender, RoutedEventArgs e)
    {
        TestProxyButton.IsEnabled = false;
        SetThemeBrush(ProxyTestResultText, TextBlock.ForegroundProperty, "Theme.TextMuted");
        ProxyTestResultText.Text = "Testing unsaved proxy settings…";
        try
        {
            var proxy = ReadProxySettingsForTest(out var credentials);
            var result = await _proxyProbeService.ProbeAsync(proxy, credentials, _lifetime.Token);
            SetThemeBrush(ProxyTestResultText, TextBlock.ForegroundProperty, result.IsSuccess ? "Theme.SuccessText" : "Theme.DangerText");
            ProxyTestResultText.Text = result.ToDisplayText();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetThemeBrush(ProxyTestResultText, TextBlock.ForegroundProperty, "Theme.DangerText");
            ProxyTestResultText.Text = exception.Message;
        }
        finally
        {
            if (!_isClosing)
            {
                TestProxyButton.IsEnabled = true;
            }
        }
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SettingsResultText.Text = "Saving…";
            var value = ReadSettingsControls();
            var credentials = ReadProxyCredentials();
            var credentialStore = _proxyCredentialStore
                ?? throw new InvalidOperationException("Proxy credential storage is unavailable.");
            if (credentials is null)
            {
                await credentialStore.DeleteAsync(_lifetime.Token);
            }
            else
            {
                await credentialStore.SaveAsync(credentials, _lifetime.Token);
            }

            await (_settingsStore ?? throw new InvalidOperationException("Settings store is unavailable."))
                .SaveAsync(value, _lifetime.Token);
            _settings = value;
            _proxyCredentials = credentials;
            SettingsResultText.Text = "Saved. Restarting browser workers and service…";
            await RestartBrowserRuntimeAsync(_lifetime.Token);
            ProxyPasswordBox.Password = string.Empty;
            SettingsResultText.Text = "Saved. Browser workers and service restarted.";
        }
        catch (Exception exception)
        {
            SettingsResultText.Text = exception.Message;
        }
    }

    private async void StartStop_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StartStopButton.IsEnabled = false;
            if (_runtime is null)
            {
                await StartRuntimeAsync(_lifetime.Token);
            }
            else
            {
                await StopRuntimeAsync(_lifetime.Token);
            }
        }
        catch (Exception exception)
        {
            ShowError("Service operation failed", exception);
        }
        finally
        {
            StartStopButton.IsEnabled = true;
        }
    }

    private void WorkerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingWorkerPreviewSelection)
        {
            return;
        }

        var selected = WorkerList.SelectedIndex;
        ShowWorkerPreview(selected);
    }

    private void ShowWorkerPreview(int selected)
    {
        if (selected < 0 || selected >= _workerViews.Count)
        {
            return;
        }

        _previewWorkerIndex = selected;
        _updatingWorkerPreviewSelection = true;
        try
        {
            WorkerList.SelectedIndex = selected;
        }
        finally
        {
            _updatingWorkerPreviewSelection = false;
        }

        for (var index = 0; index < _workerViews.Count; index++)
        {
            // Keep every WebView rendered so background ChatGPT pages continue
            // streaming and updating their DOM. Only the selected view is
            // interactive and placed above the others.
            _workerViews[index].Visibility = Visibility.Visible;
            _workerViews[index].IsHitTestVisible = index == selected;
            Panel.SetZIndex(_workerViews[index], index == selected ? 100 : 0);
        }

        PreviewTitleText.Text = $"WORKER {selected + 1:00} · CHATGPT";
    }

    private void WorkerUrl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox addressBox)
        {
            return;
        }

        e.Handled = true;
        try
        {
            if (addressBox.Tag is not int workerNumber ||
                workerNumber < 1 ||
                workerNumber > _workerViews.Count)
            {
                throw new InvalidOperationException("This worker browser is not ready yet.");
            }

            var address = addressBox.Text.Trim();
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("Enter a complete http:// or https:// URL.");
            }

            addressBox.Text = uri.AbsoluteUri;
            _workerCards[workerNumber - 1].Url = uri.AbsoluteUri;
            ShowWorkerPreview(workerNumber - 1);
            _workerViews[workerNumber - 1].CoreWebView2.Navigate(uri.AbsoluteUri);
            SetStatus($"Worker {workerNumber:00} opened {uri.Host}.");
        }
        catch (Exception exception)
        {
            ShowError("Could not open URL", exception);
            addressBox.SelectAll();
        }
    }

    private async void RefreshJobs_Click(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync(() => ResetAndRefreshJobsAsync(_lifetime.Token), "Could not refresh jobs");

    private async void SearchJobs_Click(object sender, RoutedEventArgs e) =>
        await RunSearchAsync();

    private async void SearchInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await RunSearchAsync();
    }

    private async Task RunSearchAsync()
    {
        var jobDescription = SearchJobDescriptionTextBox.Text.Trim();
        var company = SearchCompanyTextBox.Text.Trim();
        var title = SearchTitleTextBox.Text.Trim();
        if (jobDescription.Length == 0 && company.Length == 0 && title.Length == 0)
        {
            _searchResults.Clear();
            SearchResultsText.Text = "Enter at least one search term.";
            return;
        }

        SearchJobsButton.IsEnabled = false;
        SearchResultsText.Text = "Searching…";
        try
        {
            var runtime = _runtime ?? throw new InvalidOperationException(
                "The service is stopped. Start it before searching.");
            var jobs = await runtime.JobQueries.SearchAsync(
                new TailorJobSearchQuery(
                    JobDescription: jobDescription,
                    Company: company,
                    Title: title,
                    Limit: MaximumSearchResults + 1),
                _lifetime.Token);

            _searchResults.Clear();
            foreach (var job in jobs.Take(MaximumSearchResults))
            {
                _searchResults.Add(new JobRowViewModel
                {
                    Job = job,
                    WorkerName = _jobWorkers.TryGetValue(job.Id, out var worker)
                        ? worker.ToString("00")
                        : "—"
                });
            }

            SearchResultsText.Text = jobs.Count > MaximumSearchResults
                ? $"Showing the newest {MaximumSearchResults} results."
                : $"{_searchResults.Count} result{(_searchResults.Count == 1 ? string.Empty : "s")}";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SearchResultsText.Text = exception.Message;
            ShowError("Could not search saved resumes", exception);
        }
        finally
        {
            if (!_isClosing)
            {
                SearchJobsButton.IsEnabled = true;
            }
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchJobDescriptionTextBox.Clear();
        SearchCompanyTextBox.Clear();
        SearchTitleTextBox.Clear();
        _searchResults.Clear();
        SearchResultsText.Text = "Enter search terms above.";
        SearchJobDescriptionTextBox.Focus();
    }

    private async void CopySearchResult_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not JobRowViewModel row)
        {
            return;
        }

        try
        {
            var resume = row.Job.Resume is null
                ? "Not available"
                : JsonSerializer.Serialize(
                    row.Job.Resume,
                    new JsonSerializerOptions { WriteIndented = true });
            var text =
                $"""
                CompanyName: {row.Company}
                JobDescription:
                ```
                {row.Job.Input.JobDescription}
                ```
                Resume:
                ```
                {resume}
                ```
                """;
            await SetClipboardTextWithRetryAsync(
                new WindowInteropHelper(this).Handle,
                text,
                _lifetime.Token);
            SetStatus($"Copied {row.Company} job description and resume content.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowError("Could not copy search result", exception);
        }
    }

    private static async Task SetClipboardTextWithRetryAsync(
        nint ownerWindow,
        string text,
        CancellationToken cancellationToken)
    {
        const int maximumAttempts = 8;
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!NativeClipboard.OpenClipboard(ownerWindow))
            {
                if (attempt == maximumAttempts)
                {
                    throw new Win32Exception(
                        Marshal.GetLastWin32Error(),
                        "Windows could not open the clipboard.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken);
                continue;
            }

            nint memory = 0;
            try
            {
                if (!NativeClipboard.EmptyClipboard())
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                var bytes = Encoding.Unicode.GetBytes($"{text}\0");
                memory = NativeClipboard.GlobalAlloc(NativeClipboard.GmemMoveable, (nuint)bytes.Length);
                if (memory == 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                var target = NativeClipboard.GlobalLock(memory);
                if (target == 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                try
                {
                    Marshal.Copy(bytes, 0, target, bytes.Length);
                }
                finally
                {
                    NativeClipboard.GlobalUnlock(memory);
                }

                if (NativeClipboard.SetClipboardData(NativeClipboard.CfUnicodeText, memory) == 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                memory = 0; // Windows owns the memory after SetClipboardData succeeds.
                return;
            }
            finally
            {
                if (memory != 0)
                {
                    NativeClipboard.GlobalFree(memory);
                }

                NativeClipboard.CloseClipboard();
            }
        }
    }

    private static class NativeClipboard
    {
        internal const uint CfUnicodeText = 13;
        internal const uint GmemMoveable = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenClipboard(nint ownerWindow);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern nint SetClipboardData(uint format, nint memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern nint GlobalAlloc(uint flags, nuint bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern nint GlobalLock(nint memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalUnlock(nint memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern nint GlobalFree(nint memory);
    }

    private void OpenSearchResume_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not JobRowViewModel row)
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(row.Artifact) || !File.Exists(row.Artifact))
            {
                throw new FileNotFoundException(
                    "The generated resume PDF could not be found.",
                    row.Artifact);
            }

            Process.Start(new ProcessStartInfo(row.Artifact) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowError("Could not open resume", exception);
        }
    }

    private async void QueueManualJd_Click(object sender, RoutedEventArgs e)
    {
        QueueManualJdButton.IsEnabled = false;
        ManualJdResultText.Text = "Validating and queuing…";
        try
        {
            var runtime = RequireRunningRuntime();
            var request = new SubmitTailorJobRequest
            {
                LegalName = ManualJdLegalNameTextBox.Text,
                Company = ManualJdCompanyTextBox.Text,
                Title = ManualJdTitleTextBox.Text,
                JobUrl = ManualUrlOrDefault(ManualJdUrlTextBox.Text, "job-description"),
                JobDescription = ManualJobDescriptionTextBox.Text
            };
            var input = ValidateManualInput(request);
            var submission = await runtime.Jobs.SubmitLatestAsync(
                input,
                $"manual-jd-{Guid.NewGuid():N}",
                DateTimeOffset.UtcNow,
                _settings!.Runtime.MaxAttempts,
                _lifetime.Token);
            await DispatchManualSubmissionAsync(runtime, submission);
            await ResetAndRefreshJobsAsync(_lifetime.Token);
            SelectJob(submission.Job.Id);

            ManualJdResultText.Text =
                $"Queued {input.Company} · {input.Title} ({submission.RequestId:D}).";
            SetStatus("Manual job description queued for the next available browser tab.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ManualJdResultText.Text = exception.Message;
            ShowError("Could not queue job description", exception);
        }
        finally
        {
            if (!_isClosing)
            {
                QueueManualJdButton.IsEnabled = true;
            }
        }
    }

    private async void GenerateManualJson_Click(object sender, RoutedEventArgs e)
    {
        GenerateManualJsonButton.IsEnabled = false;
        ManualJsonResultText.Text = "Validating and queuing…";
        try
        {
            var runtime = RequireRunningRuntime();
            if (!_manualResumeParser.TryParse(
                    ManualResumeJsonTextBox.Text,
                    out var resume,
                    out var parserError) ||
                resume is null)
            {
                throw new FormatException(parserError ?? "The resume JSON is invalid.");
            }

            var company = FirstNotBlank(
                resume.ExtractionContext?.JdCompany ?? string.Empty,
                [ManualJsonCompanyTextBox.Text],
                resume.Experience.Select(value => value.Company),
                "Manual Resume");
            var title = FirstNotBlank(
                resume.ExtractionContext?.JdRole ?? string.Empty,
                [ManualJsonTitleTextBox.Text, resume.Title],
                resume.Experience.Select(value =>
                    string.IsNullOrWhiteSpace(value.DisplayRole) ? value.Role : value.DisplayRole),
                "Resume");
            var request = new SubmitTailorJobRequest
            {
                LegalName = resume.Name,
                Company = company,
                Title = title,
                JobUrl = ManualUrlOrDefault(string.Empty, "resume-json"),
                JobDescription =
                    "A complete resume JSON document was supplied manually for local DOCX and PDF generation. " +
                    new string('x', 200)
            };
            var input = ValidateManualInput(request);
            var submission = await runtime.Jobs.SubmitLatestResumeAsync(
                input,
                resume,
                $"manual-json-{Guid.NewGuid():N}",
                DateTimeOffset.UtcNow,
                _settings!.Runtime.MaxAttempts,
                _lifetime.Token);
            await DispatchManualSubmissionAsync(runtime, submission);
            await ResetAndRefreshJobsAsync(_lifetime.Token);
            SelectJob(submission.Job.Id);

            ManualJsonCompanyTextBox.Text = company;
            ManualJsonTitleTextBox.Text = title;
            ManualJsonResultText.Text =
                $"Validated and queued {company} · {title} ({submission.RequestId:D}).";
            SetStatus("Manual resume JSON queued for local DOCX/PDF generation; ChatGPT will be skipped.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ManualJsonResultText.Text = exception.Message;
            ShowError("Could not generate from resume JSON", exception);
        }
        finally
        {
            if (!_isClosing)
            {
                GenerateManualJsonButton.IsEnabled = true;
            }
        }
    }

    private InfrastructureRuntime RequireRunningRuntime() =>
        _runtime ?? throw new InvalidOperationException(
            "Start the service and confirm the output folder before submitting manual work.");

    private TailorJobInput ValidateManualInput(SubmitTailorJobRequest request)
    {
        var validation = _manualJobValidator.Validate(request);
        if (!validation.IsValid)
        {
            throw new ArgumentException(
                string.Join(" ", validation.Errors.Select(value => value.Message)));
        }

        return _manualJobValidator.ToInput(request);
    }

    private async Task DispatchManualSubmissionAsync(
        InfrastructureRuntime runtime,
        TailorSubmissionResult submission)
    {
        switch (submission.Disposition)
        {
            case TailorSubmissionDisposition.Created:
                await runtime.Dispatcher.EnqueueAsync(submission.Job.Id, _lifetime.Token);
                break;
            case TailorSubmissionDisposition.Replaced:
                await runtime.Dispatcher.RestartAsync(
                    submission.Job.Id,
                    submission.Revision,
                    _lifetime.Token);
                break;
            case TailorSubmissionDisposition.Replayed:
                break;
            case TailorSubmissionDisposition.Superseded:
                throw new InvalidOperationException("A newer matching manual submission already exists.");
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private static string ManualUrlOrDefault(string value, string kind)
    {
        var trimmed = value.Trim();
        return trimmed.Length > 0
            ? trimmed
            : $"https://manual.rorex.local/{kind}/{Guid.NewGuid():N}";
    }

    private static string FirstNotBlank(
        string preferred,
        IEnumerable<string> candidates,
        string fallback) =>
        new[] { preferred }
            .Concat(candidates)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?.Trim() ?? fallback;

    private static string FirstNotBlank(
        string preferred,
        IEnumerable<string> firstCandidates,
        IEnumerable<string> secondCandidates,
        string fallback) =>
        FirstNotBlank(
            preferred,
            firstCandidates.Concat(secondCandidates),
            fallback);

    private void SelectJob(Guid jobId)
    {
        var row = _jobs.FirstOrDefault(value => value.Id == jobId);
        if (row is null)
        {
            return;
        }

        JobsGrid.SelectedItem = row;
        JobsGrid.ScrollIntoView(row);
    }

    private async void JobFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized)
        {
            await RunUiActionAsync(() => ResetAndRefreshJobsAsync(_lifetime.Token), "Could not filter jobs");
        }
    }

    private async void JobsGrid_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isLoadingMoreJobs ||
            !_hasMoreJobs ||
            e.OriginalSource is not ScrollViewer scrollViewer ||
            scrollViewer.ScrollableHeight <= 0 ||
            scrollViewer.VerticalOffset < scrollViewer.ScrollableHeight - 2)
        {
            return;
        }

        _isLoadingMoreJobs = true;
        _loadedJobLimit = Math.Min(_loadedJobLimit + JobPageSize, MaximumLoadedJobs);
        try
        {
            await RunUiActionAsync(() => RefreshJobsAsync(_lifetime.Token), "Could not load more jobs");
        }
        finally
        {
            _isLoadingMoreJobs = false;
        }
    }

    private void JobSelection_Changed(object sender, RoutedEventArgs e)
    {
        if (!_updatingJobSelection)
        {
            Dispatcher.BeginInvoke(UpdateJobSelectionState);
        }
    }

    private void SelectAllJobs_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingJobSelection)
        {
            return;
        }

        _updatingJobSelection = true;
        try
        {
            var isSelected = SelectAllJobsCheckBox.IsChecked == true;
            foreach (var job in _jobs)
            {
                job.IsSelected = isSelected;
            }
        }
        finally
        {
            _updatingJobSelection = false;
        }

        UpdateJobSelectionState();
    }

    private void UpdateJobSelectionState()
    {
        var selectedCount = _jobs.Count(value => value.IsSelected);
        _updatingJobSelection = true;
        try
        {
            SelectAllJobsCheckBox.IsChecked = selectedCount switch
            {
                0 => false,
                _ when selectedCount == _jobs.Count => true,
                _ => null
            };
        }
        finally
        {
            _updatingJobSelection = false;
        }

        DeleteJobsButton.IsEnabled = selectedCount > 0;
        DeleteJobsButton.Content = selectedCount > 0 ? $"Delete selected ({selectedCount})" : "Delete selected";
    }

    private async void DeleteJobs_Click(object sender, RoutedEventArgs e)
    {
        var selected = _jobs.Where(value => value.IsSelected).ToArray();
        var terminal = selected.Where(value => value.Job.IsTerminal).ToArray();
        var activeCount = selected.Length - terminal.Length;
        if (terminal.Length == 0)
        {
            MessageBox.Show(
                this,
                "Only completed, failed, or cancelled jobs can be deleted. Cancel active jobs first.",
                "Paul Auto Resume",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var skippedText = activeCount > 0
            ? $"\n\n{activeCount} active selected job(s) will be skipped."
            : string.Empty;
        var confirmation = MessageBox.Show(
            this,
            $"Delete {terminal.Length} selected job record(s)? Generated resume files will not be deleted.{skippedText}",
            "Delete job records",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        await RunUiActionAsync(async () =>
        {
            var runtime = _runtime ?? throw new InvalidOperationException("The service is stopped.");
            var deleted = await runtime.JobMaintenance.DeleteTerminalAsync(
                terminal.Select(value => value.Id).ToArray(),
                _lifetime.Token);
            foreach (var row in selected)
            {
                row.IsSelected = false;
            }

            await RefreshJobsAsync(_lifetime.Token);
            SetStatus($"Deleted {deleted} job record(s). Generated files were kept.");
        }, "Could not delete jobs");
    }

    private void JobsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = JobsGrid.SelectedItem as JobRowViewModel;
        if (row is not null &&
            _jobWorkers.TryGetValue(row.Id, out var workerNumber) &&
            workerNumber >= 1 &&
            workerNumber <= _workerCards.Count)
        {
            var card = _workerCards[workerNumber - 1];
            if (Guid.TryParse(card.Job, out var activeJobId) &&
                activeJobId == row.Id)
            {
                ShowWorkerPreview(workerNumber - 1);
            }
        }

        HistoryList.ItemsSource = row?.Job.History.Select(value =>
        {
            var details = value.Details is { Count: > 0 }
                ? " • " + string.Join(", ", value.Details.Select(pair => $"{pair.Key}: {pair.Value}"))
                : string.Empty;
            return $"{value.OccurredAtUtc.ToLocalTime():g}  [{value.Status}]  {value.Message}{details}";
        }).ToArray();
        ArtifactText.Text = row?.Artifact ?? string.Empty;
    }

    private async void RetryJob_Click(object sender, RoutedEventArgs e)
    {
        var row = RequireSelectedJob();
        if (row is null)
        {
            return;
        }

        await RunUiActionAsync(async () =>
        {
            await (_runtime?.Dispatcher.RetryAsync(row.Id, _lifetime.Token)
                ?? throw new InvalidOperationException("The service is stopped."));
        }, "Could not retry job");
    }

    private async void CancelJob_Click(object sender, RoutedEventArgs e)
    {
        var row = RequireSelectedJob();
        if (row is null)
        {
            return;
        }

        await RunUiActionAsync(async () =>
        {
            await (_runtime?.Dispatcher.CancelAsync(row.Id, "desktop_user", _lifetime.Token)
                ?? throw new InvalidOperationException("The service is stopped."));
        }, "Could not cancel job");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var row = RequireSelectedJob();
            if (row is null)
            {
                return;
            }

            var folder = row.Job.Artifact?.FullPath is { } artifact
                ? Path.GetDirectoryName(artifact)
                : _settings?.Runtime.ArtifactDirectory;
            if (folder is null || !Directory.Exists(folder))
            {
                throw new DirectoryNotFoundException("The job artifact folder does not exist yet.");
            }

            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowError("Could not open folder", exception);
        }
    }

    private JobRowViewModel? RequireSelectedJob()
    {
        if (JobsGrid.SelectedItem is JobRowViewModel row)
        {
            return row;
        }

        MessageBox.Show(this, "Select a job first.", "Paul Auto Resume", MessageBoxButton.OK, MessageBoxImage.Information);
        return null;
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the generated resume output folder",
            InitialDirectory = Directory.Exists(OutputFolderTextBox.Text) ? OutputFolderTextBox.Text : null
        };
        if (dialog.ShowDialog(this) == true)
        {
            OutputFolderTextBox.Text = dialog.FolderName;
            OutputConfirmedCheckBox.IsChecked = false;
        }
    }

    private void BrowseScreenshotFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the submission screenshot folder",
            InitialDirectory = Directory.Exists(ScreenshotFolderTextBox.Text)
                ? ScreenshotFolderTextBox.Text
                : null
        };
        if (dialog.ShowDialog(this) == true)
        {
            ScreenshotFolderTextBox.Text = dialog.FolderName;
        }
    }

    private void BrowseLibreOffice_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose LibreOffice soffice.exe",
            Filter = "LibreOffice (soffice.exe)|soffice.exe|Executables (*.exe)|*.exe"
        };
        if (dialog.ShowDialog(this) == true)
        {
            LibreOfficeTextBox.Text = dialog.FileName;
        }
    }

    private async Task RunUiActionAsync(Func<Task> action, string title)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            ShowError(title, exception);
        }
    }

    private void ShowApiState(bool running, string message)
    {
        ApiStatusText.Text = running ? "API READY" : "API STOPPED";
        SetThemeBrush(ApiStatusText, TextBlock.ForegroundProperty, running ? "Theme.SuccessText" : "Theme.DangerText");
        SetThemeBrush(ApiBadge, Border.BackgroundProperty, running ? "Theme.SuccessBackground" : "Theme.DangerBackground");
        StartStopButton.Content = running ? "Stop service" : "Start service";
        SetStatus(message);
    }

    private void SetStatus(string value) => StatusMessageText.Text = value;

    private void ShowError(string title, Exception exception)
    {
        SetStatus($"{title}: {exception.Message}");
        MessageBox.Show(this, exception.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static void ValidateWritableOutput(string path)
    {
        Directory.CreateDirectory(path);
        var probe = Path.Combine(path, $".rorex-write-test-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "ok");
        }
        finally
        {
            if (File.Exists(probe))
            {
                File.Delete(probe);
            }
        }
    }

    private static int ParseInt(string text, string name, int minimum, int maximum)
    {
        if (!int.TryParse(text, out var value) || value < minimum || value > maximum)
        {
            throw new ArgumentException($"{name} must be between {minimum} and {maximum}.");
        }

        return value;
    }

    private static double ParseDouble(string text, string name, double minimum, double maximum)
    {
        if (!double.TryParse(text, out var value) || value < minimum || value > maximum)
        {
            throw new ArgumentException($"{name} must be between {minimum} and {maximum} seconds.");
        }

        return value;
    }

    private static string? NullIfWhiteSpace(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        _lifetime.Cancel();
        SetStatus("Stopping workers and API…");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await StopRuntimeAsync(timeout.Token);
        }
        catch
        {
            // Windows is closing; continue disposing browser controls.
        }

        DisposeCustomizePreview();
        DisposeWebViews();

        _ = Dispatcher.BeginInvoke(() =>
        {
            _allowClose = true;
            Close();
        });
    }
}
