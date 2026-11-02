using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using RorexAutoResume.Infrastructure.Persistence;
using RorexAutoResume.Infrastructure.Proxy;
using RorexAutoResume.Infrastructure.Security;

namespace RorexAutoResume.Tests;

public sealed class ProxyProbeServiceTests
{
    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public void CreateProxyHandler_AlwaysRoutesProbeThroughConfiguredProxy(string scheme)
    {
        var settings = CreateSettings(scheme) with
        {
            BypassList = "chatgpt.com;localhost"
        };
        var credentials = new ProxyCredentials("proxy-user", "in-memory-password");

        using var handler = ProxyProbeService.CreateProxyHandler(
            settings,
            credentials,
            TimeSpan.FromSeconds(2));

        Assert.True(handler.UseProxy);
        var proxy = Assert.IsType<WebProxy>(handler.Proxy);
        Assert.False(proxy.IsBypassed(ProxyProbeService.ProbeUri));
        Assert.Equal(
            new Uri($"{scheme}://proxy.example.test:8443/"),
            proxy.GetProxy(ProxyProbeService.ProbeUri));
        var actualCredentials = proxy.Credentials!.GetCredential(
            new Uri($"{scheme}://proxy.example.test:8443/"),
            "Basic");
        Assert.Equal(credentials.UserName, actualCredentials!.UserName);
        Assert.Equal(credentials.Password, actualCredentials.Password);
    }

    [Fact]
    public async Task ProbeAsync_UsesChatGptAndReportsElapsedHttpStatus()
    {
        HttpRequestMessage? capturedRequest = null;
        var service = new ProxyProbeService(
            TimeSpan.FromSeconds(2),
            (_, _) => new StubHandler((request, _) =>
            {
                capturedRequest = request;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }));

        var result = await service.ProbeAsync(CreateSettings());

        Assert.True(result.IsSuccess);
        Assert.Equal(ProxyProbeCategory.Success, result.Category);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(ProxyProbeService.ProbeUri, capturedRequest!.RequestUri);
        Assert.Contains("ms", result.ToDisplayText());
        Assert.Contains("HTTP 403", result.ToDisplayText());
    }

    [Fact]
    public async Task ProbeAsync_Classifies407WithoutExposingPassword()
    {
        const string password = "never-show-this";
        var service = RespondingWith(HttpStatusCode.ProxyAuthenticationRequired);

        var result = await service.ProbeAsync(
            CreateSettings(),
            new ProxyCredentials("proxy-user", password));

        Assert.False(result.IsSuccess);
        Assert.Equal(ProxyProbeCategory.AuthenticationRequired, result.Category);
        Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, result.StatusCode);
        Assert.Contains("username", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(password, result.ToDisplayText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_ClassifiesDnsWithoutReturningExceptionDetails()
    {
        const string sensitiveExceptionText = "failed using never-show-this";
        var service = Throwing(
            new HttpRequestException(
                sensitiveExceptionText,
                new SocketException((int)SocketError.HostNotFound)));

        var result = await service.ProbeAsync(CreateSettings());

        Assert.Equal(ProxyProbeCategory.Dns, result.Category);
        Assert.Contains("DNS", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sensitiveExceptionText, result.ToDisplayText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_ClassifiesTlsWithoutReturningExceptionDetails()
    {
        var service = Throwing(new AuthenticationException("certificate details"));

        var result = await service.ProbeAsync(CreateSettings("https"));

        Assert.Equal(ProxyProbeCategory.Tls, result.Category);
        Assert.Contains("certificate", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("certificate details", result.ToDisplayText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_StopsAtConfiguredTimeout()
    {
        var service = new ProxyProbeService(
            TimeSpan.FromMilliseconds(50),
            (_, _) => new StubHandler(async (_, cancellationToken) =>
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable.");
            }));

        var result = await service.ProbeAsync(CreateSettings());

        Assert.Equal(ProxyProbeCategory.Timeout, result.Category);
        Assert.False(result.IsSuccess);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Constructor_RejectsUnboundedTimeout()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProxyProbeService(TimeSpan.FromMinutes(1)));
    }

    private static ProxyProbeService RespondingWith(HttpStatusCode statusCode) =>
        new(
            TimeSpan.FromSeconds(2),
            (_, _) => new StubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(statusCode))));

    private static ProxyProbeService Throwing(Exception exception) =>
        new(
            TimeSpan.FromSeconds(2),
            (_, _) => new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(exception)));

    private static GlobalProxySettings CreateSettings(string scheme = "http") =>
        new()
        {
            Enabled = true,
            Scheme = scheme,
            Host = "proxy.example.test",
            Port = 8443
        };

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            response(request, cancellationToken);
    }
}
