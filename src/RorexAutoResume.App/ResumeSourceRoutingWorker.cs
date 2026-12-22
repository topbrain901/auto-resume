using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Infrastructure.Codex;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.App;

/// <summary>
/// One dispatcher worker slot. Each job goes to the embedded ChatGPT browser or
/// to Codex CLI, depending on the resume source set for the job's candidate.
/// </summary>
public sealed class ResumeSourceRoutingWorker : ITailorWorker, IDisposable
{
    private readonly int _number;
    private readonly ChatGptWebViewWorker _chatGpt;
    private readonly CodexCliTailorWorker _codex;
    private readonly Func<TailorJobInput, ResumeJsonSource> _sourceResolver;

    public ResumeSourceRoutingWorker(
        int number,
        ChatGptWebViewWorker chatGpt,
        CodexCliTailorWorker codex,
        Func<TailorJobInput, ResumeJsonSource> sourceResolver)
    {
        _number = number;
        _chatGpt = chatGpt ?? throw new ArgumentNullException(nameof(chatGpt));
        _codex = codex ?? throw new ArgumentNullException(nameof(codex));
        _sourceResolver = sourceResolver ?? throw new ArgumentNullException(nameof(sourceResolver));
        _chatGpt.StatusChanged += ChatGpt_StatusChanged;
    }

    public event EventHandler<WorkerStatusChangedEventArgs>? StatusChanged;

    public async Task<TailorWorkerResult> ExecuteAsync(
        TailorWorkerRequest request,
        IProgress<WorkerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ResumeJsonSource source;
        try
        {
            source = _sourceResolver(request.Input);
        }
        catch (InvalidOperationException exception)
        {
            Raise(WorkerUiState.Error, "Worker failed", request.JobId, exception.Message);
            throw new TailorWorkerConfigurationException(exception.Message);
        }

        if (source != ResumeJsonSource.CodexCli)
        {
            return await _chatGpt.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }

        Raise(WorkerUiState.Running, "Codex CLI running", request.JobId);
        try
        {
            var result = await _codex.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
            Raise(WorkerUiState.Idle, "Ready", request.JobId);
            return result;
        }
        catch (TailorWorkerLoginRequiredException exception)
        {
            Raise(WorkerUiState.LoginRequired, "Sign in to Codex CLI", request.JobId, exception.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            Raise(WorkerUiState.Idle, "Cancelled", request.JobId);
            throw;
        }
        catch (Exception exception)
        {
            Raise(WorkerUiState.Error, "Codex CLI failed", request.JobId, exception.Message);
            throw;
        }
    }

    public void Dispose()
    {
        _chatGpt.StatusChanged -= ChatGpt_StatusChanged;
        _chatGpt.Dispose();
    }

    private void ChatGpt_StatusChanged(object? sender, WorkerStatusChangedEventArgs e) =>
        StatusChanged?.Invoke(this, e);

    private void Raise(WorkerUiState state, string stage, Guid jobId, string? detail = null) =>
        StatusChanged?.Invoke(
            this,
            new(_number, state, stage, jobId, CodexCliCommand.Sanitize(detail, 500)));
}
