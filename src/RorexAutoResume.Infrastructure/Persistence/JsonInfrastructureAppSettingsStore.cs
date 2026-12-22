using System.Text.Json;
using RorexAutoResume.Core.Validation;
using RorexAutoResume.Infrastructure.Proxy;

namespace RorexAutoResume.Infrastructure.Persistence;

public sealed class JsonInfrastructureAppSettingsStore : IInfrastructureAppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AutoResumeSettingsValidator _runtimeValidator = new();

    public JsonInfrastructureAppSettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public async Task<InfrastructureAppSettings?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            await using var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<InfrastructureAppSettings>(
                    stream,
                    JsonOptions,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException("The infrastructure settings file is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The infrastructure settings file is not valid JSON.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        InfrastructureAppSettings settings,
        CancellationToken cancellationToken = default)
    {
        Validate(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, _path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }

            _gate.Release();
        }
    }

    private void Validate(InfrastructureAppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(settings.Runtime);
        var runtime = _runtimeValidator.Validate(settings.Runtime);
        if (!runtime.IsValid)
        {
            throw new ArgumentException(
                string.Join(" ", runtime.Errors.Select(error => error.Message)),
                nameof(settings));
        }

        if (settings.Runtime.MaxConcurrentJobs is < 1 or > 10)
        {
            throw new ArgumentException("MaxConcurrentJobs must be between 1 and 10.", nameof(settings));
        }

        if (!Uri.TryCreate(settings.ChatGptProjectUrl, UriKind.Absolute, out var projectUri) ||
            projectUri.Scheme != Uri.UriSchemeHttps ||
            !projectUri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A valid HTTPS ChatGPT project URL is required.", nameof(settings));
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in settings.CandidateProjects)
        {
            var normalizedName = CandidateProjectRouting.NormalizeLegalName(candidate.LegalName);
            if (normalizedName.Length == 0)
            {
                throw new ArgumentException(
                    "Every candidate ChatGPT project must have a Legal Name.",
                    nameof(settings));
            }

            if (!names.Add(normalizedName))
            {
                throw new ArgumentException(
                    $"Legal Name '{candidate.LegalName.Trim()}' is configured more than once.",
                    nameof(settings));
            }

            if (candidate.ResumeSource == ResumeJsonSource.CodexCli)
            {
                if (string.IsNullOrWhiteSpace(candidate.CodexPrompt))
                {
                    throw new ArgumentException(
                        $"Enter the Codex CLI prompt for '{candidate.LegalName.Trim()}'.",
                        nameof(settings));
                }

                continue;
            }

            if (!Uri.TryCreate(candidate.ChatGptProjectUrl, UriKind.Absolute, out var candidateUri) ||
                candidateUri.Scheme != Uri.UriSchemeHttps ||
                !candidateUri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Enter a valid https://chatgpt.com project URL for '{candidate.LegalName.Trim()}'.",
                    nameof(settings));
            }
        }

        if (settings.Codex is null || string.IsNullOrWhiteSpace(settings.Codex.ExecutablePath))
        {
            throw new ArgumentException("A Codex CLI executable path is required.", nameof(settings));
        }

        if (string.IsNullOrWhiteSpace(settings.SharedWebViewUserDataDirectory))
        {
            throw new ArgumentException("A shared WebView user-data directory is required.", nameof(settings));
        }

        ProxyConfiguration.NormalizeAndValidate(settings.Proxy);
    }
}
