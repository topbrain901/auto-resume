using System.ComponentModel;
using System.Runtime.CompilerServices;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Json;
using RorexAutoResume.Infrastructure.Artifacts;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.App;

public enum WorkerUiState
{
    Idle,
    Running,
    Error,
    LoginRequired
}

public sealed class WorkerStatusChangedEventArgs(
    int workerNumber,
    WorkerUiState state,
    string stage,
    Guid? jobId = null,
    string? detail = null) : EventArgs
{
    public int WorkerNumber { get; } = workerNumber;
    public WorkerUiState State { get; } = state;
    public string Stage { get; } = stage;
    public Guid? JobId { get; } = jobId;
    public string? Detail { get; } = detail;
}

public sealed class WorkerCardViewModel : NotifyObject
{
    private WorkerUiState _state;
    private string _stage = "Ready";
    private string _job = "No job assigned";
    private string _url = string.Empty;

    public required int Number { get; init; }
    public string Name => $"Worker {Number:00}";

    public WorkerUiState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                OnPropertyChanged(nameof(StateText));
                OnPropertyChanged(nameof(StatusColor));
            }
        }
    }

    public string StateText => State switch
    {
        WorkerUiState.Idle => "IDLE",
        WorkerUiState.Running => "RUNNING",
        WorkerUiState.Error => "ERROR",
        WorkerUiState.LoginRequired => "LOGIN REQUIRED",
        _ => State.ToString().ToUpperInvariant()
    };

    public string StatusColor => State switch
    {
        WorkerUiState.Idle => "#64748B",
        WorkerUiState.Running => "#22C55E",
        WorkerUiState.Error => "#EF4444",
        WorkerUiState.LoginRequired => "#F59E0B",
        _ => "#64748B"
    };

    public string Stage
    {
        get => _stage;
        set => Set(ref _stage, value);
    }

    public string Job
    {
        get => _job;
        set => Set(ref _job, value);
    }

    public string Url
    {
        get => _url;
        set => Set(ref _url, value);
    }
}

public sealed class CandidateProjectRowViewModel : NotifyObject
{
    private string _legalName = string.Empty;
    private string _chatGptProjectUrl = string.Empty;
    private string _codexPrompt = string.Empty;
    private string _artifactDirectory = string.Empty;
    private ResumeJsonSource _resumeSource = ResumeJsonSource.ChatGpt;

    public string LegalName
    {
        get => _legalName;
        set
        {
            if (Set(ref _legalName, value))
            {
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    public string DisplayName =>
        string.IsNullOrWhiteSpace(_legalName) ? "Unnamed candidate" : _legalName.Trim();

    public ResumeAppearance Appearance { get; set; } = ResumeAppearance.Default;

    public ResumeJsonSource ResumeSource
    {
        get => _resumeSource;
        set
        {
            if (Set(ref _resumeSource, value))
            {
                OnPropertyChanged(nameof(ResumeSourceIndex));
                OnPropertyChanged(nameof(UsesChatGpt));
                OnPropertyChanged(nameof(UsesCodexCli));
            }
        }
    }

    /// <summary>Index into the source ComboBox: 0 = ChatGPT, 1 = Codex CLI.</summary>
    public int ResumeSourceIndex
    {
        get => ResumeSource == ResumeJsonSource.CodexCli ? 1 : 0;
        set => ResumeSource = value == 1 ? ResumeJsonSource.CodexCli : ResumeJsonSource.ChatGpt;
    }

    public bool UsesChatGpt => ResumeSource == ResumeJsonSource.ChatGpt;
    public bool UsesCodexCli => ResumeSource == ResumeJsonSource.CodexCli;

    public string ChatGptProjectUrl
    {
        get => _chatGptProjectUrl;
        set => Set(ref _chatGptProjectUrl, value);
    }

    public string CodexPrompt
    {
        get => _codexPrompt;
        set
        {
            if (Set(ref _codexPrompt, value))
            {
                OnPropertyChanged(nameof(CodexPromptStatus));
            }
        }
    }

    public string CodexPromptStatus
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_codexPrompt))
            {
                return "Required: paste the instructions Codex should follow for this candidate.";
            }

            var placement = _codexPrompt.Contains(ResumeTailoringPrompt.JobDescriptionPlaceholder, StringComparison.Ordinal)
                ? $"The job description replaces {ResumeTailoringPrompt.JobDescriptionPlaceholder}."
                : "The job description is added after this prompt.";
            return $"{_codexPrompt.Trim().Length:N0} characters. {placement}";
        }
    }

    public string ArtifactDirectory
    {
        get => _artifactDirectory;
        set => Set(ref _artifactDirectory, value);
    }
}

public sealed class JobRowViewModel : NotifyObject
{
    private bool _isSelected;

    public required TailorJob Job { get; init; }
    public string WorkerName { get; init; } = "—";
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public Guid Id => Job.Id;
    public string Company => Job.Input.Company;
    public string LegalName => Job.Input.LegalName;
    public string CandidateFirstName => Job.Input.LegalName
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .FirstOrDefault() ?? "—";
    public string Title => Job.Input.Title;
    public TailorJobStatus Status => Job.Status;
    public int Progress => Job.Progress;
    public string Stage => Job.Stage;
    public string Attempt => $"{Job.Attempt}/{Job.MaxAttempts}";
    public string Worker => WorkerName;
    public string Error => Job.LastError ?? string.Empty;
    public string HoverText => string.IsNullOrWhiteSpace(Error)
        ? $"{Status}: {Stage}"
        : $"{Status}: {Error}";
    public string DateAdded => Job.SubmittedAtUtc.ToLocalTime().ToString("g");
    public string Artifact => Job.Artifact?.FullPath ?? string.Empty;
    public bool HasArtifact => !string.IsNullOrWhiteSpace(Artifact);
}

public abstract class NotifyObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
