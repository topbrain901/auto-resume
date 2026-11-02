namespace RorexAutoResume.Core.Configuration;

public sealed record AutoResumeSettings
{
    public string DataDirectory { get; init; } = string.Empty;
    public string ArtifactDirectory { get; init; } = string.Empty;
    public string WorkerExecutablePath { get; init; } = string.Empty;
    public int MaxConcurrentJobs { get; init; } = 1;
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan WorkerTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RetryMaximumDelay { get; init; } = TimeSpan.FromMinutes(5);
    public long MaximumArtifactBytes { get; init; } = 6L * 1024 * 1024;
}
