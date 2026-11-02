using System.Runtime.Versioning;
using System.Text.Json;

namespace RorexAutoResume.Infrastructure.Security;

public sealed record ProxyCredentials(string UserName, string Password);

[SupportedOSPlatform("windows")]
public sealed class DpapiProxyCredentialStore
{
    private const string SecretName = "chatgpt-global-proxy";
    private readonly DpapiTokenStore _store;

    public DpapiProxyCredentialStore(string directory)
    {
        _store = new DpapiTokenStore(directory);
    }

    public async Task<ProxyCredentials?> GetAsync(
        CancellationToken cancellationToken = default)
    {
        var json = await _store.GetAsync(SecretName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ProxyCredentials>(json)
                ?? throw new InvalidDataException("The saved proxy credentials are empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The saved proxy credentials are invalid.", exception);
        }
    }

    public Task SaveAsync(
        ProxyCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.UserName))
        {
            throw new ArgumentException(
                "A proxy username is required when credentials are enabled.",
                nameof(credentials));
        }

        return _store.SetAsync(
            SecretName,
            JsonSerializer.Serialize(credentials),
            cancellationToken);
    }

    public Task DeleteAsync(CancellationToken cancellationToken = default) =>
        _store.DeleteAsync(SecretName, cancellationToken);
}
