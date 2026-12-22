using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RorexAutoResume.Core.Abstractions;

namespace RorexAutoResume.Infrastructure.Codex;

/// <summary>
/// Builds the <c>codex exec</c> command line and interprets its JSONL output.
/// Kept free of process state so it can be tested without running Codex.
/// </summary>
public static partial class CodexCliCommand
{
    public const string DefaultExecutable = "codex";

    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat"];

    /// <summary>
    /// Finds the configured Codex executable. A bare name is looked up on PATH and
    /// in the default Windows install folder; a path must exist.
    /// </summary>
    public static string ResolveExecutable(string? configured)
    {
        var value = string.IsNullOrWhiteSpace(configured)
            ? DefaultExecutable
            : configured.Trim().Trim('"');
        var hasDirectory =
            value.Contains(Path.DirectorySeparatorChar) ||
            value.Contains(Path.AltDirectorySeparatorChar);
        if (hasDirectory)
        {
            var full = Path.GetFullPath(value);
            foreach (var candidate in WithExtensions(full))
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new TailorWorkerConfigurationException(
                $"The Codex CLI executable '{value}' does not exist. Check the Codex CLI path in Settings.");
        }

        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => directory.Trim('"'))
            .ToList();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (localAppData.Length > 0)
        {
            directories.Add(Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin"));
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
        {
            directories.Add(Path.Combine(appData, "npm"));
        }

        foreach (var directory in directories)
        {
            foreach (var candidate in WithExtensions(Path.Combine(directory, value)))
            {
                try
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // Malformed PATH entries are skipped.
                }
            }
        }

        throw new TailorWorkerConfigurationException(
            $"Codex CLI ('{value}') was not found on PATH. Install it or enter the full path to codex.exe in Settings.");
    }

    /// <summary>
    /// The arguments after the executable. The prompt is sent on stdin ("-").
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string workingDirectory,
        string lastMessagePath,
        string? model,
        string? reasoningEffort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(lastMessagePath);
        var arguments = new List<string>
        {
            "exec",
            "--skip-git-repo-check",
            "--ephemeral",
            "--sandbox", "read-only",
            "--color", "never",
            "--json",
            "--cd", workingDirectory,
            "--output-last-message", lastMessagePath
        };

        var trimmedModel = model?.Trim() ?? string.Empty;
        if (trimmedModel.Length > 0)
        {
            ValidateModel(trimmedModel);
            arguments.Add("--model");
            arguments.Add(trimmedModel);
        }

        var trimmedEffort = reasoningEffort?.Trim().ToLowerInvariant() ?? string.Empty;
        if (trimmedEffort.Length > 0)
        {
            ValidateReasoningEffort(trimmedEffort);
            // An unquoted word is not valid TOML, so Codex uses it as a literal
            // string. Leaving out quotes keeps the argument safe for cmd.exe shims.
            arguments.Add("--config");
            arguments.Add($"model_reasoning_effort={trimmedEffort}");
        }

        arguments.Add("-");
        return arguments;
    }

    /// <summary>The reasoning efforts offered in Settings, lowest first.</summary>
    public static IReadOnlyList<string> ReasoningEfforts { get; } = ["low", "medium", "high", "xhigh", "max"];

    public static void ValidateModel(string model)
    {
        if (!ModelPattern().IsMatch(model))
        {
            throw new TailorWorkerConfigurationException(
                $"The Codex model '{model}' contains unsupported characters. Use a model name such as gpt-6-luna.");
        }
    }

    public static void ValidateReasoningEffort(string reasoningEffort)
    {
        if (!ReasoningEffortPattern().IsMatch(reasoningEffort))
        {
            throw new TailorWorkerConfigurationException(
                $"The Codex reasoning effort '{reasoningEffort}' is not valid. Use one of: {string.Join(", ", ReasoningEfforts)}.");
        }
    }

    public static ProcessStartInfo CreateStartInfo(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory)
    {
        var extension = Path.GetExtension(executable);
        ProcessStartInfo startInfo;
        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // Batch shims (for example an npm install) must run through cmd.exe.
            // With /s, cmd strips only the outer quotes and runs the rest verbatim.
            var command = string.Join(' ', new[] { executable }.Concat(arguments).Select(QuoteForCmd));
            startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = $"/d /s /c \"{command}\""
            };
        }
        else
        {
            startInfo = new ProcessStartInfo { FileName = executable };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        startInfo.WorkingDirectory = workingDirectory;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardInputEncoding = new UTF8Encoding(false);
        startInfo.StandardOutputEncoding = new UTF8Encoding(false);
        startInfo.StandardErrorEncoding = new UTF8Encoding(false);
        startInfo.Environment["NO_COLOR"] = "1";
        return startInfo;
    }

    /// <summary>
    /// Reads one <c>codex exec --json</c> line. Lines that are not JSON events
    /// are reported as <see cref="CodexEventKind.Other"/>.
    /// </summary>
    public static CodexEvent ParseEvent(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return CodexEvent.None;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return CodexEvent.None;
            }

            var type = GetString(root, "type");
            switch (type)
            {
                case "turn.completed":
                    return new CodexEvent(CodexEventKind.TurnCompleted, type);
                case "turn.failed":
                    var failure = root.TryGetProperty("error", out var error)
                        ? GetString(error, "message")
                        : string.Empty;
                    return new CodexEvent(CodexEventKind.TurnFailed, type, failure);
                case "error":
                    return new CodexEvent(CodexEventKind.Error, type, GetString(root, "message"));
            }

            if (root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
            {
                var itemType = GetString(item, "type");
                return itemType switch
                {
                    "agent_message" when type == "item.completed" =>
                        new CodexEvent(CodexEventKind.AgentMessage, type, GetString(item, "text"), itemType),
                    // Item-level errors are warnings (for example missing model
                    // metadata); Codex continues after them.
                    "error" => new CodexEvent(CodexEventKind.Warning, type, GetString(item, "message"), itemType),
                    _ => new CodexEvent(CodexEventKind.Activity, type, ItemType: itemType)
                };
            }

            return new CodexEvent(CodexEventKind.Activity, type);
        }
        catch (JsonException)
        {
            return new CodexEvent(CodexEventKind.Other, string.Empty, line.Trim());
        }
    }

    /// <summary>
    /// Turns a Codex failure message into the exception the dispatcher expects:
    /// sign-in problems stop the job, usage limits pause every worker, and
    /// configuration problems stop the job without retrying.
    /// </summary>
    public static Exception ClassifyFailure(string? message, int? exitCode)
    {
        var detail = Sanitize(message, 600);
        var text = detail ?? string.Empty;
        if (LoginPattern().IsMatch(text))
        {
            return new TailorWorkerLoginRequiredException(
                $"Codex CLI is not signed in. Run 'codex login' in a terminal, then retry. Codex said: {text}");
        }

        if (ThrottlePattern().IsMatch(text))
        {
            return new TailorWorkerThrottleException(
                "Codex CLI reported a usage or rate limit. All workers are paused before retrying.",
                TimeSpan.FromMinutes(5),
                detail);
        }

        if (ModelUnavailablePattern().IsMatch(text))
        {
            return new TailorWorkerConfigurationException(
                $"Codex CLI rejected the model. Set a supported model in Settings → Codex CLI. Codex said: {text}");
        }

        var suffix = text.Length == 0 ? "No error message was printed." : text;
        return new InvalidOperationException(
            exitCode is { } code
                ? $"Codex CLI exited with code {code}. {suffix}"
                : $"Codex CLI failed. {suffix}");
    }

    public static string? Sanitize(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var clean = WhitespacePattern().Replace(value, " ").Trim();
        return clean.Length <= maximum ? clean : clean[..maximum];
    }

    private static IEnumerable<string> WithExtensions(string path)
    {
        if (Path.HasExtension(path))
        {
            yield return path;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var extension in WindowsExtensions)
            {
                yield return path + extension;
            }
        }
        else if (!Path.HasExtension(path))
        {
            yield return path;
        }
    }

    private static string QuoteForCmd(string value) =>
        "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/\-]{0,127}$")]
    private static partial Regex ModelPattern();

    [GeneratedRegex(@"^[a-z]{1,20}$")]
    private static partial Regex ReasoningEffortPattern();

    [GeneratedRegex(
        @"not\s+logged\s+in|not\s+signed\s+in|codex\s+login|unauthori[sz]ed|\b401\b|authentication|re-?authenticate|expired\s+(?:token|session)",
        RegexOptions.IgnoreCase)]
    private static partial Regex LoginPattern();

    [GeneratedRegex(
        @"rate[\s_-]*limit|usage[\s_-]*limit|\b429\b|too\s+many\s+requests|quota|try\s+again\s+(?:in|later)",
        RegexOptions.IgnoreCase)]
    private static partial Regex ThrottlePattern();

    [GeneratedRegex(
        @"model\b.*\b(?:not\s+supported|not\s+found|does\s+not\s+exist|unknown|unsupported|not\s+available)",
        RegexOptions.IgnoreCase)]
    private static partial Regex ModelUnavailablePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();
}

public enum CodexEventKind
{
    None,
    Activity,
    AgentMessage,
    Warning,
    Error,
    TurnFailed,
    TurnCompleted,
    Other
}

public sealed record CodexEvent(
    CodexEventKind Kind,
    string Type,
    string Message = "",
    string ItemType = "")
{
    public static CodexEvent None { get; } = new(CodexEventKind.None, string.Empty);
}
