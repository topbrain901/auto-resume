using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Json;
using RorexAutoResume.Core.Validation;

namespace RorexAutoResume.App;

public sealed class ChatGptWebViewWorker : ITailorWorker, IDisposable
{
    private static readonly TimeSpan ThrottleCooldown = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ThrottleResponseGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResponseIdleLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ResponseMaximumDuration = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan ResponseStabilityWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StopGenerationTimeout = TimeSpan.FromSeconds(2);

    private readonly int _number;
    private readonly WebView2CompositionControl _webView;
    private readonly CoreWebView2? _core;
    private readonly Dispatcher _dispatcher;
    private readonly Func<TailorJobInput, string> _projectUrl;
    private readonly Func<TimeSpan> _pollInterval;
    private readonly string _diagnosticsDirectory;
    private readonly SemaphoreSlim _execution = new(1, 1);
    private readonly ResumeResponseParser _resumeParser = new();
    private readonly object _statusSync = new();
    private PageStatus _lastPageStatus = PageStatus.Empty;
    private TaskCompletionSource<bool> _statusChanged = NewStatusSignal();

    public ChatGptWebViewWorker(
        int number,
        WebView2CompositionControl webView,
        Func<TailorJobInput, string> projectUrl,
        Func<TimeSpan> pollInterval,
        string diagnosticsDirectory)
    {
        if (number is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(number));
        }

        _number = number;
        _webView = webView ?? throw new ArgumentNullException(nameof(webView));
        _dispatcher = webView.Dispatcher;
        _projectUrl = projectUrl ?? throw new ArgumentNullException(nameof(projectUrl));
        _pollInterval = pollInterval ?? throw new ArgumentNullException(nameof(pollInterval));
        _diagnosticsDirectory = Path.GetFullPath(diagnosticsDirectory);
        Directory.CreateDirectory(_diagnosticsDirectory);
        _core = _webView.CoreWebView2;
        if (_core is { } core)
        {
            core.WebMessageReceived += Core_WebMessageReceived;
        }
    }

    public event EventHandler<WorkerStatusChangedEventArgs>? StatusChanged;

    public void Dispose()
    {
        if (_core is { } core)
        {
            core.WebMessageReceived -= Core_WebMessageReceived;
        }

        _execution.Dispose();
    }

    public async Task<TailorWorkerResult> ExecuteAsync(
        TailorWorkerRequest request,
        IProgress<WorkerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _execution.WaitAsync(cancellationToken).ConfigureAwait(false);
        Raise(WorkerUiState.Running, "Opening project", request.JobId);
        try
        {
            var operation = _dispatcher.InvokeAsync(
                () => ExecuteOnUiAsync(request, progress, cancellationToken),
                DispatcherPriority.Normal,
                cancellationToken);
            return await operation.Task.Unwrap().ConfigureAwait(false);
        }
        catch (TailorWorkerLoginRequiredException exception)
        {
            Raise(WorkerUiState.LoginRequired, "Sign in to ChatGPT", request.JobId, exception.Message);
            throw;
        }
        catch (TailorWorkerThrottleException exception)
        {
            Raise(
                WorkerUiState.Error,
                "Shared session cooling down",
                request.JobId,
                $"Retrying no sooner than {exception.SuggestedCooldown.TotalMinutes:0.#} minutes.");
            throw;
        }
        catch (OperationCanceledException)
        {
            Raise(WorkerUiState.Idle, "Cancelled", request.JobId);
            throw;
        }
        catch (Exception exception)
        {
            Raise(WorkerUiState.Error, "Worker failed", request.JobId, exception.Message);
            throw;
        }
        finally
        {
            _execution.Release();
        }
    }

    private async Task<TailorWorkerResult> ExecuteOnUiAsync(
        TailorWorkerRequest request,
        IProgress<WorkerProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var core = _webView.CoreWebView2
                ?? throw new InvalidOperationException($"Worker {_number} browser is not initialized.");

            var navigationUrl = _projectUrl(request.Input);
            progress?.Report(new(
                5,
                "browser_navigation",
                $"Worker {_number} is opening the ChatGPT project configured for " +
                $"{request.Input.LegalName}."));
            await NavigateAsync(core, navigationUrl, cancellationToken);
            await WaitForComposerAsync(core, cancellationToken);

            var baseline = await ReadResponseStateAsync(core);
            var prompt = ResumeTailoringPrompt.Build(request.Input.JobDescription);
            var actionBefore = await ReadComposerActionStateAsync(core);
            await FillAndVerifyPromptAsync(core, prompt, cancellationToken);
            await WaitForSendReadyAsync(core, actionBefore, cancellationToken);

            progress?.Report(new(
                20,
                "job_description_verified",
                "The complete resume request and job description were reread and exactly verified in the composer."));
            UpdatePageStatus(PageStatus.FromResponse(baseline));
            await SendPromptAsync(core, baseline, prompt, cancellationToken);
            progress?.Report(new(30, "waiting_for_chatgpt", "Waiting for ChatGPT to finish the resume JSON."));

            var response = await WaitForFinalResponseAsync(core, baseline, progress, cancellationToken);
            progress?.Report(new(82, "extracting_json", "Extracting and validating the resume JSON."));

            if (!_resumeParser.TryParse(
                    response,
                    out var document,
                    out var parserError) ||
                document is null)
            {
                throw CreateParseFailureException(parserError);
            }

            progress?.Report(new(95, "resume_validated", "Resume JSON passed schema validation."));
            Raise(WorkerUiState.Idle, "Ready", request.JobId);
            return new TailorWorkerResult(
                document,
                response,
                new Dictionary<string, string>
                {
                    ["worker"] = _number.ToString(),
                    ["adapter"] = ChatGptDomAdapter.Version
                });
        }
        catch (OperationCanceledException)
        {
            if (_webView.CoreWebView2 is { } core)
            {
                await TryStopGeneratingAsync(core);
            }

            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await SaveDiagnosticsAsync(request.RequestId, exception);
            throw;
        }
    }

    private async Task WaitForComposerAsync(CoreWebView2 core, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        string? throttleReason = null;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(45))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await ExecuteObjectAsync(core, ChatGptDomAdapter.PageStateScript);
            if (GetBoolean(state, "blocked"))
            {
                throttleReason = GetString(state, "blockReason");
                await TryDismissThrottleNoticeAsync(core);
            }

            if (GetBoolean(state, "login"))
            {
                throw new TailorWorkerLoginRequiredException(
                    "ChatGPT authentication is required. Sign in using the selected worker preview.");
            }

            if (GetBoolean(state, "composer"))
            {
                return;
            }

            await Task.Delay(ClampPollInterval(), cancellationToken);
        }

        if (throttleReason is not null)
        {
            throw CreateThrottleException(throttleReason);
        }

        throw new TimeoutException("The ChatGPT prompt composer did not become available.");
    }

    private static async Task FillAndVerifyPromptAsync(
        CoreWebView2 core,
        string prompt,
        CancellationToken cancellationToken)
    {
        var promptJson = JsonSerializer.Serialize(prompt);
        JsonElement verification = default;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prepareResult = await ExecuteObjectAsync(
                core,
                ChatGptDomAdapter.PreparePromptInsertionScript);
            EnsureSucceeded(prepareResult, "ChatGPT composer could not be prepared.");

            // ChatGPT's composer is a controlled rich-text editor. Direct DOM
            // mutation is discarded by its editor state, so insert text through
            // Chromium's editing pipeline after selecting the current contents.
            await core.CallDevToolsProtocolMethodAsync(
                    "Input.insertText",
                    JsonSerializer.Serialize(new { text = prompt }))
                .WaitAsync(cancellationToken);

            for (var verificationAttempt = 0; verificationAttempt < 5; verificationAttempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
                verification = await ExecuteObjectAsync(
                    core,
                    ChatGptDomAdapter.VerifyPromptScript(promptJson));
                if (GetBoolean(verification, "ok"))
                {
                    return;
                }
            }
        }

        throw new InvalidOperationException(
            "ChatGPT did not retain the complete prompt after insertion. " +
            $"Expected {GetInt32(verification, "expectedChars")} normalized characters, " +
            $"but reread {GetInt32(verification, "actualChars")} " +
            $"(innerText {GetInt32(verification, "innerTextChars")}, " +
            $"textContent {GetInt32(verification, "textContentChars")}). " +
            $"First mismatch at code-point index {GetInt32(verification, "mismatchIndex")}; " +
            $"expected span {GetInt32(verification, "expectedDifferenceLength")}, " +
            $"actual span {GetInt32(verification, "actualDifferenceLength")}; " +
            $"expected code point '{GetString(verification, "expectedCodePoint")}', " +
            $"actual code point '{GetString(verification, "actualCodePoint")}'. " +
            "Nothing was submitted.");
    }

    private static async Task<ComposerActionState> ReadComposerActionStateAsync(CoreWebView2 core)
    {
        var value = await ExecuteObjectAsync(core, ChatGptDomAdapter.ComposerActionStateScript);
        EnsureSucceeded(value, "ChatGPT composer action state could not be read.");
        return new ComposerActionState(
            GetBoolean(value, "enabled"),
            GetBoolean(value, "isSend"),
            GetBoolean(value, "isVoice"),
            GetInt32(value, "composerChars"),
            GetString(value, "signature"));
    }

    private static async Task WaitForSendReadyAsync(
        CoreWebView2 core,
        ComposerActionState before,
        CancellationToken cancellationToken)
    {
        ComposerActionState current = before;
        for (var attempt = 0; attempt < 32; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            current = await ReadComposerActionStateAsync(core);
            if (current.Enabled &&
                current.IsSend &&
                !current.IsVoice &&
                current.ComposerChars > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        throw new InvalidOperationException(
            "The prompt was verified, but ChatGPT never exposed an enabled semantic Send control. " +
            $"Before='{Sanitize(before.Signature, 120)}', after='{Sanitize(current.Signature, 120)}'. Nothing was submitted.");
    }

    private async Task SendPromptAsync(
        CoreWebView2 core,
        ResponseState baseline,
        string prompt,
        CancellationToken cancellationToken)
    {
        var verification = await ExecuteObjectAsync(
            core,
            ChatGptDomAdapter.VerifyPromptScript(JsonSerializer.Serialize(prompt)));
        if (!GetBoolean(verification, "ok"))
        {
            throw new InvalidOperationException(
                "The composer changed after verification. Submission was cancelled to avoid sending stale or truncated text.");
        }

        var sendResult = await ExecuteObjectAsync(core, ChatGptDomAdapter.SendPromptScript);
        EnsureSucceeded(sendResult, "ChatGPT send control was not available.");

        var started = DateTime.UtcNow;
        string? throttleReason = null;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(15))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await ReadPageStatusAsync(core);
            if (state.Blocked)
            {
                throttleReason = state.BlockReason;
                await TryDismissThrottleNoticeAsync(core);
            }

            if (state.Login)
            {
                throw new TailorWorkerLoginRequiredException(
                    "The ChatGPT session expired while the prompt was being submitted.");
            }

            var composerCleared = state.ComposerChars == 0;
            var userMessageAdded = state.UserCount > baseline.UserCount;
            var conversationStarted =
                !baseline.Path.Contains("/c/", StringComparison.OrdinalIgnoreCase) &&
                state.Path.Contains("/c/", StringComparison.OrdinalIgnoreCase);
            // A changing virtualized conversation can temporarily alter the
            // assistant count even when no prompt was submitted. Only accept
            // submission after the filled composer has actually cleared.
            if (composerCleared &&
                (userMessageAdded || state.Streaming || conversationStarted))
            {
                return;
            }

            await WaitForStatusChangeAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        if (throttleReason is not null)
        {
            throw CreateThrottleException(throttleReason);
        }

        throw new InvalidOperationException(
            "ChatGPT did not confirm that the prompt was submitted. It was not clicked again to avoid a duplicate request.");
    }

    private async Task<string> WaitForFinalResponseAsync(
        CoreWebView2 core,
        ResponseState baseline,
        IProgress<WorkerProgress>? progress,
        CancellationToken cancellationToken)
    {
        string? previous = null;
        var stableReads = 0;
        var stableSince = DateTime.UtcNow;
        var activityTicks = 0;
        var responseStartedAt = DateTime.UtcNow;
        var lastActivityAt = DateTime.UtcNow;
        var status = await ReadPageStatusAsync(core);
        var lastLength = status.TextLength;
        var lastSignature = status.Signature;
        var lastStreaming = false;
        DateTime? throttleSeenAt = null;
        var throttleReason = string.Empty;
        var responseObserved = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status = GetLastPageStatus();
            if (status.Login)
            {
                throw new TailorWorkerLoginRequiredException(
                    "The ChatGPT session expired while the job was running.");
            }

            if (status.Blocked)
            {
                throttleReason = status.BlockReason;
                if (throttleSeenAt is null)
                {
                    throttleSeenAt = DateTime.UtcNow;
                    await TryDismissThrottleNoticeAsync(core);
                }
            }

            var activity =
                status.TextLength != lastLength ||
                !string.Equals(status.Signature, lastSignature, StringComparison.Ordinal) ||
                status.Streaming != lastStreaming;
            if (activity)
            {
                lastActivityAt = DateTime.UtcNow;
                lastLength = status.TextLength;
                lastSignature = status.Signature;
                lastStreaming = status.Streaming;
                activityTicks++;
                progress?.Report(new(
                    Math.Min(78, 35 + activityTicks / 2),
                    status.Streaming ? "chatgpt_streaming" : "waiting_for_chatgpt",
                    status.Streaming
                        ? $"ChatGPT is generating the resume ({status.TextLength:N0} characters)."
                        : "ChatGPT response activity detected; confirming completion."));
            }

            var hasNewResponse =
                status.TextLength > 0 &&
                !string.IsNullOrWhiteSpace(status.Signature) &&
                !string.Equals(status.Signature, baseline.Signature, StringComparison.Ordinal);
            responseObserved |= hasNewResponse;
            if (hasNewResponse && !status.Streaming)
            {
                var state = await ReadResponseStateAsync(core);
                if (!string.IsNullOrWhiteSpace(state.Text) &&
                    !string.IsNullOrWhiteSpace(state.Signature) &&
                    !string.Equals(state.Signature, baseline.Signature, StringComparison.Ordinal) &&
                    !state.Streaming &&
                    state.Complete)
                {
                    if (string.Equals(previous, state.Text, StringComparison.Ordinal))
                    {
                        stableReads++;
                    }
                    else
                    {
                        stableReads = 1;
                        stableSince = DateTime.UtcNow;
                    }

                    previous = state.Text;
                    if (stableReads >= 2 &&
                        DateTime.UtcNow - stableSince >= ResponseStabilityWindow)
                    {
                        if (_resumeParser.TryParse(state.Text, out _, out var parserError))
                        {
                            return state.Text;
                        }

                        throw CreateParseFailureException(parserError);
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
                    await ReadPageStatusAsync(core);
                    continue;
                }

                stableReads = 0;
                previous = null;
            }
            else
            {
                stableReads = 0;
                previous = null;
            }

            if (!responseObserved &&
                throttleSeenAt is { } throttleStarted &&
                DateTime.UtcNow - throttleStarted >= ThrottleResponseGrace)
            {
                throw CreateThrottleException(throttleReason);
            }

            if (DateTime.UtcNow - responseStartedAt >= ResponseMaximumDuration)
            {
                throw new TimeoutException(
                    $"ChatGPT did not finish the response within {ResponseMaximumDuration.TotalMinutes:0} minutes.");
            }

            if (!status.Streaming && DateTime.UtcNow - lastActivityAt >= ResponseIdleLimit)
            {
                var final = await ReadResponseStateAsync(core);
                if (!string.IsNullOrWhiteSpace(final.Signature) &&
                    !string.Equals(final.Signature, baseline.Signature, StringComparison.Ordinal) &&
                    !final.Streaming &&
                    final.Complete &&
                    _resumeParser.TryParse(final.Text, out _, out _))
                {
                    return final.Text;
                }

                if (!string.IsNullOrWhiteSpace(final.Signature) &&
                    !string.Equals(final.Signature, baseline.Signature, StringComparison.Ordinal) &&
                    !final.Streaming &&
                    final.Complete &&
                    !string.IsNullOrWhiteSpace(final.Text))
                {
                    _resumeParser.TryParse(final.Text, out _, out var parserError);
                    throw CreateParseFailureException(parserError);
                }

                throw new TimeoutException(
                    $"ChatGPT response was idle for {ResponseIdleLimit.TotalMinutes:0} minutes without complete resume JSON.");
            }

            await WaitForStatusChangeAsync(TimeSpan.FromSeconds(4), cancellationToken);
            await ReadPageStatusAsync(core);
        }
    }

    private static async Task TryStopGeneratingAsync(CoreWebView2 core)
    {
        try
        {
            await ExecuteObjectAsync(core, ChatGptDomAdapter.StopGeneratingScript)
                .WaitAsync(StopGenerationTimeout);
        }
        catch
        {
            // Cancellation cleanup is bounded and best effort.
        }
    }

    private static async Task TryDismissThrottleNoticeAsync(CoreWebView2 core)
    {
        try
        {
            await ExecuteObjectAsync(core, ChatGptDomAdapter.DismissThrottleNoticeScript);
        }
        catch
        {
            // The notice is advisory while a response is progressing. Failure
            // to dismiss it must not abort response collection.
        }
    }

    private static async Task NavigateAsync(
        CoreWebView2 core,
        string address,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("The configured ChatGPT project URL is invalid.");
        }

        var completion = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args) =>
            completion.TrySetResult(args);

        core.NavigationCompleted += OnCompleted;
        try
        {
            core.Navigate(uri.AbsoluteUri);
            var result = await completion.Task.WaitAsync(cancellationToken);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException($"ChatGPT navigation failed ({result.WebErrorStatus}).");
            }
        }
        finally
        {
            core.NavigationCompleted -= OnCompleted;
        }
    }

    private async Task SaveDiagnosticsAsync(Guid jobId, Exception exception)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            var stem = Path.Combine(_diagnosticsDirectory, $"{stamp}-worker-{_number:00}-{jobId:N}");
            var summaryLines = new List<string>
            {
                $"UTC: {DateTimeOffset.UtcNow:O}",
                $"Worker: {_number}",
                $"Adapter: {ChatGptDomAdapter.Version}",
                $"Error: {Sanitize(exception.Message, 2000)}"
            };
            var parserError = exception switch
            {
                TailorWorkerInvalidResponseException invalid => invalid.ParserError,
                TailorWorkerBracketedCompanyException bracketed => bracketed.ParserError,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(parserError))
            {
                summaryLines.Add($"Parser error: {Sanitize(parserError, 8000)}");
            }

            var summary = string.Join(Environment.NewLine, summaryLines);
            await File.WriteAllTextAsync(stem + ".txt", summary, Encoding.UTF8);

            if (_webView.CoreWebView2 is { } core)
            {
                var html = DecodeScriptString(
                    await core.ExecuteScriptAsync(ChatGptDomAdapter.SanitizedSnapshotScript));
                await File.WriteAllTextAsync(stem + ".html", html, Encoding.UTF8);
            }
        }
        catch
        {
            // A diagnostic failure must not hide the original worker exception.
        }
    }

    private TimeSpan ClampPollInterval()
    {
        var interval = _pollInterval();
        return interval < TimeSpan.FromMilliseconds(250)
            ? TimeSpan.FromMilliseconds(250)
            : interval > TimeSpan.FromSeconds(10)
                ? TimeSpan.FromSeconds(10)
                : interval;
    }

    private async Task<ResponseState> ReadResponseStateAsync(CoreWebView2 core)
    {
        var value = await ExecuteObjectAsync(core, ChatGptDomAdapter.ResponseStateScript);
        return new(
            GetBoolean(value, "streaming"),
            GetBoolean(value, "complete"),
            GetString(value, "text"),
            GetBoolean(value, "blocked"),
            GetString(value, "blockReason"),
            GetBoolean(value, "login"),
            GetInt32(value, "count"),
            GetInt32(value, "userCount"),
            GetInt32(value, "composerChars"),
            GetInt32(value, "codeBlocks"),
            GetString(value, "signature"),
            GetString(value, "path"));
    }

    private async Task<PageStatus> ReadPageStatusAsync(CoreWebView2 core)
    {
        var value = await ExecuteObjectAsync(core, ChatGptDomAdapter.StatusSnapshotScript);
        var status = ParsePageStatus(value);
        UpdatePageStatus(status);
        return status;
    }

    private void Core_WebMessageReceived(
        object? sender,
        CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (sender != _core ||
                !Uri.TryCreate(args.Source, UriKind.Absolute, out var sourceUri) ||
                !sourceUri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var message = args.TryGetWebMessageAsString();
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (!root.TryGetProperty("source", out var source) ||
                source.GetString() != "rorex-chatgpt-status-v1")
            {
                return;
            }

            UpdatePageStatus(ParsePageStatus(root));
        }
        catch (JsonException)
        {
            // Ignore unrelated or malformed messages from the page.
        }
        catch (InvalidOperationException)
        {
            // The message was not a string payload produced by our observer.
        }
    }

    private static PageStatus ParsePageStatus(JsonElement value) =>
        new(
            GetInt32(value, "count"),
            GetInt32(value, "userCount"),
            GetInt32(value, "len"),
            GetBoolean(value, "streaming"),
            GetBoolean(value, "complete"),
            GetInt32(value, "codeBlocks"),
            GetString(value, "sig"),
            GetString(value, "path"),
            GetInt32(value, "composerChars"),
            GetBoolean(value, "blocked"),
            GetString(value, "blockReason"),
            GetBoolean(value, "login"));

    private void UpdatePageStatus(PageStatus status)
    {
        TaskCompletionSource<bool> signal;
        lock (_statusSync)
        {
            _lastPageStatus = status;
            signal = _statusChanged;
            _statusChanged = NewStatusSignal();
        }

        signal.TrySetResult(true);
    }

    private PageStatus GetLastPageStatus()
    {
        lock (_statusSync)
        {
            return _lastPageStatus;
        }
    }

    private async Task WaitForStatusChangeAsync(
        TimeSpan maximumWait,
        CancellationToken cancellationToken)
    {
        Task signal;
        lock (_statusSync)
        {
            signal = _statusChanged.Task;
        }

        try
        {
            await signal.WaitAsync(maximumWait, cancellationToken);
        }
        catch (TimeoutException)
        {
        }
    }

    private static async Task<JsonElement> ExecuteObjectAsync(CoreWebView2 core, string script)
    {
        var encoded = await core.ExecuteScriptAsync(script);
        var json = DecodeScriptString(encoded);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string DecodeScriptString(string encoded) =>
        JsonSerializer.Deserialize<string>(encoded) ?? string.Empty;

    private static bool GetBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;

    private static int GetInt32(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result)
            ? result
            : 0;

    private static void EnsureSucceeded(JsonElement result, string message)
    {
        if (!GetBoolean(result, "ok"))
        {
            throw new InvalidOperationException(
                $"{message} DOM adapter reason: {GetString(result, "reason")}");
        }
    }

    private void Raise(WorkerUiState state, string stage, Guid? jobId, string? detail = null) =>
        StatusChanged?.Invoke(this, new(_number, state, stage, jobId, Sanitize(detail, 500)));

    private static TailorWorkerThrottleException CreateThrottleException(string reason) =>
        new(
            "ChatGPT temporarily limited the shared signed-in session. All workers are paused before retrying.",
            ThrottleCooldown,
            Sanitize(reason, 300));

    private static Exception CreateParseFailureException(string? parserError)
    {
        if (ResumeDocumentValidator.IndicatesBracketedCompany(parserError))
        {
            return new TailorWorkerBracketedCompanyException(
                "ChatGPT enclosed a company name in brackets. The resume will be requested again.",
                Sanitize(parserError, 2000));
        }

        return new TailorWorkerInvalidResponseException(
            "ChatGPT completed a stable response, but it did not contain schema-valid resume JSON.",
            Sanitize(parserError, 2000));
    }

    private static string? Sanitize(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var clean = Regex.Replace(value, @"\s+", " ").Trim();
        return clean.Length <= maximum ? clean : clean[..maximum];
    }

    private sealed record ResponseState(
        bool Streaming,
        bool Complete,
        string Text,
        bool Blocked,
        string BlockReason,
        bool Login,
        int Count,
        int UserCount,
        int ComposerChars,
        int CodeBlocks,
        string Signature,
        string Path);

    private sealed record ComposerActionState(
        bool Enabled,
        bool IsSend,
        bool IsVoice,
        int ComposerChars,
        string Signature);

    private sealed record PageStatus(
        int AssistantCount,
        int UserCount,
        int TextLength,
        bool Streaming,
        bool Complete,
        int CodeBlocks,
        string Signature,
        string Path,
        int ComposerChars,
        bool Blocked,
        string BlockReason,
        bool Login)
    {
        public static PageStatus Empty { get; } =
            new(0, 0, 0, false, false, 0, string.Empty, string.Empty, 0, false, string.Empty, false);

        public static PageStatus FromResponse(ResponseState response) =>
            new(
                response.Count,
                response.UserCount,
                response.Text.Length,
                response.Streaming,
                response.Complete,
                response.CodeBlocks,
                response.Signature,
                response.Path,
                response.ComposerChars,
                response.Blocked,
                response.BlockReason,
                response.Login);
    }

    private static TaskCompletionSource<bool> NewStatusSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
