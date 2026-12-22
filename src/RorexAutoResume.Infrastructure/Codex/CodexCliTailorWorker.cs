using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Json;
using RorexAutoResume.Core.Validation;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Infrastructure.Codex;

/// <summary>
/// Gets resume JSON from the local Codex CLI: runs <c>codex exec</c> in an empty
/// read-only workspace, sends the candidate's prompt and the job description on
/// stdin, and parses Codex's final message.
/// </summary>
public sealed class CodexCliTailorWorker : ITailorWorker
{
    public const string AdapterName = "codex-cli";

    private static readonly TimeSpan DefaultMaximumDuration = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProgressThrottle = TimeSpan.FromSeconds(2);
    private const int MaximumTailLines = 40;

    private readonly int _number;
    private readonly Func<CodexCliSettings> _settings;
    private readonly Func<TailorJobInput, string> _promptResolver;
    private readonly string _workRoot;
    private readonly string _diagnosticsDirectory;
    private readonly TimeSpan _maximumDuration;
    private readonly ResumeResponseParser _resumeParser = new();

    public CodexCliTailorWorker(
        int number,
        Func<CodexCliSettings> settings,
        Func<TailorJobInput, string> promptResolver,
        string workRoot,
        string diagnosticsDirectory,
        TimeSpan? maximumDuration = null)
    {
        if (number is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(number));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(workRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnosticsDirectory);
        _number = number;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _promptResolver = promptResolver ?? throw new ArgumentNullException(nameof(promptResolver));
        _workRoot = Path.GetFullPath(workRoot);
        _diagnosticsDirectory = Path.GetFullPath(diagnosticsDirectory);
        _maximumDuration = maximumDuration ?? DefaultMaximumDuration;
        if (_maximumDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDuration));
        }
    }

    public async Task<TailorWorkerResult> ExecuteAsync(
        TailorWorkerRequest request,
        IProgress<WorkerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var settings = _settings() ?? new CodexCliSettings();
        string prompt;
        try
        {
            prompt = ResumeTailoringPrompt.BuildWithInstructions(
                _promptResolver(request.Input),
                request.Input.JobDescription);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException &&
            exception is not TailorWorkerConfigurationException)
        {
            throw new TailorWorkerConfigurationException(exception.Message);
        }

        var executable = CodexCliCommand.ResolveExecutable(settings.ExecutablePath);
        var runDirectory = Path.Combine(
            _workRoot,
            "runs",
            $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-w{_number:00}-{request.RequestId:N}-{request.Attempt}");
        var workspace = Path.Combine(runDirectory, "workspace");
        var lastMessagePath = Path.Combine(runDirectory, "last-message.txt");
        Directory.CreateDirectory(workspace);

        var run = new RunState();
        try
        {
            var arguments = CodexCliCommand.BuildArguments(
                workspace,
                lastMessagePath,
                settings.Model,
                settings.ReasoningEffort);
            progress?.Report(new(
                5,
                "codex_starting",
                $"Worker {_number} is starting Codex CLI for {request.Input.LegalName}."));
            await RunProcessAsync(executable, arguments, workspace, prompt, run, progress, cancellationToken)
                .ConfigureAwait(false);

            progress?.Report(new(82, "extracting_json", "Extracting and validating the resume JSON."));
            var response = File.Exists(lastMessagePath)
                ? await File.ReadAllTextAsync(lastMessagePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false)
                : string.Empty;
            if (string.IsNullOrWhiteSpace(response))
            {
                response = run.LastAgentMessage ?? string.Empty;
            }

            run.Response = response;
            if (string.IsNullOrWhiteSpace(response))
            {
                throw new InvalidOperationException("Codex CLI finished without writing a final message.");
            }

            if (!_resumeParser.TryParse(response, out var document, out var parserError) || document is null)
            {
                throw CreateParseFailureException(parserError);
            }

            progress?.Report(new(95, "resume_validated", "Resume JSON passed schema validation."));
            var metadata = new Dictionary<string, string>
            {
                ["worker"] = _number.ToString(),
                ["adapter"] = AdapterName
            };
            if (!string.IsNullOrWhiteSpace(settings.Model))
            {
                metadata["model"] = settings.Model.Trim();
            }

            if (!string.IsNullOrWhiteSpace(settings.ReasoningEffort))
            {
                metadata["reasoning_effort"] = settings.ReasoningEffort.Trim();
            }

            return new TailorWorkerResult(document, response, metadata);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await SaveDiagnosticsAsync(request, exception, run, settings).ConfigureAwait(false);
            throw;
        }
        finally
        {
            TryDeleteDirectory(runDirectory);
        }
    }

    private async Task RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workspace,
        string prompt,
        RunState run,
        IProgress<WorkerProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = CodexCliCommand.CreateStartInfo(executable, arguments, workspace)
        };
        try
        {
            if (!process.Start())
            {
                throw new TailorWorkerConfigurationException($"Codex CLI could not be started from '{executable}'.");
            }
        }
        catch (Win32Exception exception)
        {
            throw new TailorWorkerConfigurationException(
                $"Codex CLI could not be started from '{executable}': {exception.Message}");
        }

        using var maximum = new CancellationTokenSource(_maximumDuration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, maximum.Token);
        var token = linked.Token;
        using var killRegistration = token.Register(() => TryKill(process));
        try
        {
            var started = DateTime.UtcNow;
            var lastReport = DateTime.MinValue;
            var activity = 0;
            var reportLock = new object();

            void Report(string stage, string message, bool force = false)
            {
                var now = DateTime.UtcNow;
                lock (reportLock)
                {
                    if (!force && now - lastReport < ProgressThrottle)
                    {
                        return;
                    }

                    lastReport = now;
                }

                // Progress doubles as the dispatcher's activity heartbeat.
                progress?.Report(new(Math.Min(78, 30 + activity / 2), stage, message));
            }

            var stdout = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                {
                    var codexEvent = CodexCliCommand.ParseEvent(line);
                    run.Record(line, codexEvent);
                    Interlocked.Increment(ref activity);
                    switch (codexEvent.Kind)
                    {
                        case CodexEventKind.AgentMessage:
                            Report("codex_message", "Codex CLI returned its answer; waiting for it to exit.", force: true);
                            break;
                        case CodexEventKind.Activity when codexEvent.ItemType.Length > 0:
                            Report("codex_working", $"Codex CLI is working ({codexEvent.ItemType.Replace('_', ' ')}).");
                            break;
                        case CodexEventKind.Activity or CodexEventKind.Warning:
                            Report("codex_working", "Codex CLI is preparing the resume JSON.");
                            break;
                    }
                }
            }, CancellationToken.None);
            var stderr = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                {
                    run.RecordError(line);
                }
            }, CancellationToken.None);

            try
            {
                await process.StandardInput.WriteAsync(prompt.AsMemory(), token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Codex exited before reading the whole prompt; its exit code and
                // output explain why.
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                }
            }

            Report("waiting_for_codex", "Prompt sent. Waiting for Codex CLI to write the resume JSON.", force: true);
            var exited = process.WaitForExitAsync(token);
            while (true)
            {
                var finished = await Task.WhenAny(exited, Task.Delay(HeartbeatInterval, token)).ConfigureAwait(false);
                if (finished == exited)
                {
                    break;
                }

                // Codex can reason for minutes without printing anything. Keep the
                // job alive while the process runs; _maximumDuration still bounds it.
                var elapsed = DateTime.UtcNow - started;
                Report("waiting_for_codex", $"Codex CLI is still working ({elapsed.TotalMinutes:0.0} min).", force: true);
            }

            await exited.ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (maximum.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Codex CLI did not finish within {_maximumDuration.TotalMinutes:0} minutes.");
        }

        if (run.TurnFailed || process.ExitCode != 0)
        {
            throw CodexCliCommand.ClassifyFailure(run.FailureMessage(), process.ExitCode);
        }
    }

    private async Task SaveDiagnosticsAsync(
        TailorWorkerRequest request,
        Exception exception,
        RunState run,
        CodexCliSettings settings)
    {
        try
        {
            Directory.CreateDirectory(_diagnosticsDirectory);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            var stem = Path.Combine(_diagnosticsDirectory, $"{stamp}-codex-worker-{_number:00}-{request.RequestId:N}");
            var lines = new List<string>
            {
                $"UTC: {DateTimeOffset.UtcNow:O}",
                $"Worker: {_number}",
                $"Adapter: {AdapterName}",
                $"Executable: {settings.ExecutablePath}",
                $"Model: {(string.IsNullOrWhiteSpace(settings.Model) ? "(Codex default)" : settings.Model)}",
                $"Reasoning effort: {(string.IsNullOrWhiteSpace(settings.ReasoningEffort) ? "(Codex default)" : settings.ReasoningEffort)}",
                $"Error: {CodexCliCommand.Sanitize(exception.Message, 2000)}"
            };
            var parserError = exception switch
            {
                TailorWorkerInvalidResponseException invalid => invalid.ParserError,
                TailorWorkerBracketedCompanyException bracketed => bracketed.ParserError,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(parserError))
            {
                lines.Add($"Parser error: {CodexCliCommand.Sanitize(parserError, 8000)}");
            }

            lines.Add(string.Empty);
            lines.Add("--- Codex events (last lines) ---");
            lines.AddRange(run.OutputTail());
            lines.Add(string.Empty);
            lines.Add("--- Codex stderr (last lines) ---");
            lines.AddRange(run.ErrorTail());
            await File.WriteAllTextAsync(stem + ".txt", string.Join(Environment.NewLine, lines), Encoding.UTF8)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(run.Response))
            {
                await File.WriteAllTextAsync(stem + ".response.txt", run.Response, Encoding.UTF8)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // A diagnostic failure must not hide the original worker exception.
        }
    }

    private static Exception CreateParseFailureException(string? parserError)
    {
        if (ResumeDocumentValidator.IndicatesBracketedCompany(parserError))
        {
            return new TailorWorkerBracketedCompanyException(
                "Codex CLI enclosed a company name in brackets. The resume will be requested again.",
                CodexCliCommand.Sanitize(parserError, 2000));
        }

        return new TailorWorkerInvalidResponseException(
            "Codex CLI finished, but its answer did not contain schema-valid resume JSON. Check the prompt in Settings.",
            CodexCliCommand.Sanitize(parserError, 2000));
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The process exited between the check and the kill.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // A locked temporary folder is cleaned up on a later run.
        }
    }

    private sealed class RunState
    {
        private readonly Queue<string> _output = new();
        private readonly Queue<string> _errors = new();
        private string? _lastError;

        public string? LastAgentMessage { get; private set; }
        public bool TurnFailed { get; private set; }
        public string? Response { get; set; }

        public void Record(string line, CodexEvent codexEvent)
        {
            lock (this)
            {
                Enqueue(_output, line);
                switch (codexEvent.Kind)
                {
                    case CodexEventKind.AgentMessage:
                        LastAgentMessage = codexEvent.Message;
                        break;
                    case CodexEventKind.Error when codexEvent.Message.Length > 0:
                        _lastError = codexEvent.Message;
                        break;
                    case CodexEventKind.TurnFailed:
                        TurnFailed = true;
                        if (codexEvent.Message.Length > 0)
                        {
                            _lastError = codexEvent.Message;
                        }

                        break;
                }
            }
        }

        public void RecordError(string line)
        {
            lock (this)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    Enqueue(_errors, line);
                }
            }
        }

        public string FailureMessage()
        {
            lock (this)
            {
                if (!string.IsNullOrWhiteSpace(_lastError))
                {
                    return _lastError;
                }

                return string.Join(" ", _errors.TakeLast(6));
            }
        }

        public IReadOnlyList<string> OutputTail()
        {
            lock (this)
            {
                // Agent messages can hold the whole resume; keep the log readable.
                return _output.Select(line => CodexCliCommand.Sanitize(line, 1000) ?? string.Empty).ToArray();
            }
        }

        public IReadOnlyList<string> ErrorTail()
        {
            lock (this)
            {
                return _errors.Select(line => CodexCliCommand.Sanitize(line, 1000) ?? string.Empty).ToArray();
            }
        }

        private static void Enqueue(Queue<string> queue, string line)
        {
            queue.Enqueue(line);
            while (queue.Count > MaximumTailLines)
            {
                queue.Dequeue();
            }
        }
    }
}
