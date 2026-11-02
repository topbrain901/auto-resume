namespace RorexAutoResume.Core.Json;

/// <summary>
/// Prepares the job description for insertion into the configured ChatGPT project.
/// </summary>
public static class ResumeTailoringPrompt
{
    public static string Build(string jobDescription)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobDescription);
        return jobDescription.Trim();
    }
}
