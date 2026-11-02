using System.Net;
using RorexAutoResume.Infrastructure.Persistence;

namespace RorexAutoResume.Infrastructure.Proxy;

public static class ProxyConfiguration
{
    private static readonly char[] UnsafeHostCharacters =
        ['/', '\\', '@', '?', '#', '"', '\'', ' ', '\t', '\r', '\n'];

    public static GlobalProxySettings NormalizeAndValidate(GlobalProxySettings? settings)
    {
        settings ??= new GlobalProxySettings();
        var scheme = settings.Scheme.Trim().ToLowerInvariant();
        var host = settings.Host.Trim().TrimStart('[').TrimEnd(']');
        var bypass = NormalizeBypassList(settings.BypassList);

        if (scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Proxy scheme must be HTTP or HTTPS.", nameof(settings));
        }

        if (settings.Port is < 1 or > 65535)
        {
            throw new ArgumentException("Proxy port must be between 1 and 65535.", nameof(settings));
        }

        if (settings.Enabled)
        {
            if (host.Length == 0 ||
                host.IndexOfAny(UnsafeHostCharacters) >= 0 ||
                Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                throw new ArgumentException(
                    "Enter a valid proxy DNS name or IP address without a URL path or credentials.",
                    nameof(settings));
            }
        }

        return settings with
        {
            Scheme = scheme,
            Host = host,
            BypassList = bypass
        };
    }

    public static string BuildBrowserArguments(GlobalProxySettings settings)
    {
        var value = NormalizeAndValidate(settings);
        if (!value.Enabled)
        {
            return string.Empty;
        }

        var endpoint = BuildEndpoint(value);
        return value.BypassList.Length == 0
            ? $"--proxy-server={endpoint}"
            : $"--proxy-server={endpoint} --proxy-bypass-list=\"{value.BypassList}\"";
    }

    public static bool MatchesChallengeUri(GlobalProxySettings settings, string? challengeUri)
    {
        var value = NormalizeAndValidate(settings);
        if (!value.Enabled ||
            !Uri.TryCreate(challengeUri, UriKind.Absolute, out var challenge))
        {
            return false;
        }

        return challenge.Scheme.Equals(value.Scheme, StringComparison.OrdinalIgnoreCase) &&
               challenge.Host.Equals(value.Host, StringComparison.OrdinalIgnoreCase) &&
               challenge.Port == value.Port;
    }

    public static string Describe(GlobalProxySettings settings)
    {
        var value = NormalizeAndValidate(settings);
        return value.Enabled ? BuildEndpoint(value) : "disabled";
    }

    private static string BuildEndpoint(GlobalProxySettings settings)
    {
        var host = IPAddress.TryParse(settings.Host, out var address) &&
                   address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{settings.Host}]"
            : settings.Host;
        return $"{settings.Scheme}://{host}:{settings.Port}";
    }

    private static string NormalizeBypassList(string? bypassList)
    {
        if (string.IsNullOrWhiteSpace(bypassList))
        {
            return string.Empty;
        }

        var entries = bypassList
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            if (entry.Length > 255 ||
                entry.Any(character =>
                    char.IsControl(character) ||
                    char.IsWhiteSpace(character) ||
                    character is '"' or '\'' or '\\'))
            {
                throw new ArgumentException(
                    "Proxy bypass entries must not contain spaces, quotes, or backslashes.",
                    nameof(bypassList));
            }
        }

        var normalized = string.Join(';', entries);
        if (normalized.Length > 2_048)
        {
            throw new ArgumentException("The proxy bypass list is too long.", nameof(bypassList));
        }

        return normalized;
    }
}
