namespace RorexAutoResume.Core.Json;

/// <summary>
/// Prepares the job description for insertion into the configured ChatGPT project,
/// or combines it with user-supplied instructions for a Codex CLI run.
/// </summary>
public static class ResumeTailoringPrompt
{
    /// <summary>
    /// Where the job description goes in a Codex prompt. When the prompt has no
    /// placeholder, the job description is appended after the instructions.
    /// </summary>
    public const string JobDescriptionPlaceholder = "{{JOB_DESCRIPTION}}";

    public static string Build(string jobDescription)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobDescription);
        return jobDescription.Trim();
    }

    /// <summary>
    /// A Codex CLI run has no ChatGPT project holding standing instructions, so
    /// the user's prompt and the job description are sent together.
    /// </summary>
    public static string BuildWithInstructions(string instructions, string jobDescription)
    {
        if (string.IsNullOrWhiteSpace(instructions))
        {
            throw new ArgumentException(
                "A Codex CLI prompt is required. Enter the resume instructions for this candidate in Settings.",
                nameof(instructions));
        }

        var description = Build(jobDescription);
        var prompt = instructions.Trim();
        if (prompt.Contains(JobDescriptionPlaceholder, StringComparison.Ordinal))
        {
            return prompt.Replace(JobDescriptionPlaceholder, description, StringComparison.Ordinal);
        }

        return
            $"""
            {prompt}

            ================================================================================
            JOB DESCRIPTION
            ================================================================================

            {description}
            """;
    }
}
