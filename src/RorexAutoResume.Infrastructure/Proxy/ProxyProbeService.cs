using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using RorexAutoResume.Infrastructure.Persistence;
using RorexAutoResume.Infrastructure.Security;

namespace RorexAutoResume.Infrastructure.Proxy;

public enum ProxyProbeCategory
{
    Success,
    Dns,
    Timeout,
    Tls,
    AuthenticationRequired,
    HttpError,
    Connection
}

public sealed record ProxyProbeResult(
    bool IsSuccess,
    ProxyProbeCategory Category,
    TimeSpan Elapsed,
    HttpStatusCode? StatusCode,
    string Message)
{
    public string ToDisplayText()
    {
        var status = StatusCode is { } code ? $" • HTTP {(int)code}" : string.Empty;
        return $"{Message} • {Elapsed.TotalMilliseconds:0} ms{status}";
    }
}

public sealed class ProxyProbeService
{
    public static readonly Uri ProbeUri = new("https://chatgpt.com/");
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _timeout;
    private readonly Func<GlobalProxySettings, ProxyCredentials?, HttpMessageHandler> _handlerFactory;

    public ProxyProbeService(
        TimeSpan? timeout = null,
        Func<GlobalProxySettings, ProxyCredentials?, HttpMessageHandler>? handlerFactory = null)
    {
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero || _timeout > MaximumTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                $"Proxy test timeout must be greater than zero and no more than {MaximumTimeout.TotalSeconds:0} seconds.");
        }

        _handlerFactory = handlerFactory ?? ((settings, credentials) =>
            CreateProxyHandler(settings, credentials, _timeout));
    }

    public async Task<ProxyProbeResult> ProbeAsync(
        GlobalProxySettings settings,
        ProxyCredentials? credentials = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = ProxyConfiguration.NormalizeAndValidate(settings with
        {
            Enabled = true,
            HasCredentials = credentials is not null
        });

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            using var handler = _handlerFactory(normalized, credentials);
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, ProbeUri);
            request.Headers.UserAgent.ParseAdd("RorexAutoResume/1.0 ProxyProbe");
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);

            stopwatch.Stop();
            if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                return new ProxyProbeResult(
                    false,
                    ProxyProbeCategory.AuthenticationRequired,
                    stopwatch.Elapsed,
                    response.StatusCode,
                    "Proxy authentication failed (407). Verify the username, password, and proxy authentication method.");
            }

            if ((int)response.StatusCode >= 500)
            {
                return new ProxyProbeResult(
                    false,
                    ProxyProbeCategory.HttpError,
                    stopwatch.Elapsed,
                    response.StatusCode,
                    "The proxy returned a server error while contacting chatgpt.com.");
            }

            return new ProxyProbeResult(
                true,
                ProxyProbeCategory.Success,
                stopwatch.Elapsed,
                response.StatusCode,
                "Proxy reached chatgpt.com.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new ProxyProbeResult(
                false,
                ProxyProbeCategory.Timeout,
                stopwatch.Elapsed,
                null,
                $"Proxy test timed out after {_timeout.TotalSeconds:0.##} seconds. Check the host, port, and proxy availability.");
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            var (category, message) = Classify(exception);
            return new ProxyProbeResult(false, category, stopwatch.Elapsed, null, message);
        }
    }

    public static SocketsHttpHandler CreateProxyHandler(
        GlobalProxySettings settings,
        ProxyCredentials? credentials,
        TimeSpan timeout)
    {
        var value = ProxyConfiguration.NormalizeAndValidate(settings with
        {
            Enabled = true,
            HasCredentials = credentials is not null
        });
        if (timeout <= TimeSpan.Zero || timeout > MaximumTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var endpoint = new Uri(ProxyConfiguration.Describe(value), UriKind.Absolute);
        // Never copy the configured bypass list here: a proxy test must not
        // silently succeed via a direct connection to chatgpt.com.
        var proxy = new WebProxy(endpoint)
        {
            BypassProxyOnLocal = false,
            Credentials = credentials is null
                ? null
                : new NetworkCredential(credentials.UserName, credentials.Password)
        };

        return new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = proxy,
            AllowAutoRedirect = false,
            ConnectTimeout = timeout
        };
    }

    private static (ProxyProbeCategory Category, string Message) Classify(Exception exception)
    {
        if (Contains<HttpRequestException>(
                exception,
                value => value.HttpRequestError == HttpRequestError.NameResolutionError) ||
            Contains<SocketException>(
                exception,
                value => value.SocketErrorCode is
                    SocketError.HostNotFound or
                    SocketError.NoData or
                    SocketError.TryAgain))
        {
            return (
                ProxyProbeCategory.Dns,
                "The proxy host could not be resolved. Check the proxy DNS name and network DNS settings.");
        }

        if (Contains<AuthenticationException>(exception) ||
            Contains<HttpRequestException>(
                exception,
                value => value.HttpRequestError == HttpRequestError.SecureConnectionError))
        {
            return (
                ProxyProbeCategory.Tls,
                "TLS negotiation with the proxy or chatgpt.com failed. Check the proxy scheme, certificate trust, and TLS inspection settings.");
        }

        return (
            ProxyProbeCategory.Connection,
            "Could not connect through the proxy. Check the scheme, host, port, firewall, and proxy availability.");
    }

    private static bool Contains<TException>(
        Exception exception,
        Func<TException, bool>? predicate = null)
        where TException : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException typed && (predicate is null || predicate(typed)))
            {
                return true;
            }
        }

        return false;
    }
}
