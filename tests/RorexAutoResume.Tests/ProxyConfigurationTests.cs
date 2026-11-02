using System.Text;
using RorexAutoResume.Core.Configuration;
using RorexAutoResume.Infrastructure.Persistence;
using RorexAutoResume.Infrastructure.Proxy;
using RorexAutoResume.Infrastructure.Security;

namespace RorexAutoResume.Tests;

public sealed class ProxyConfigurationTests
{
    [Fact]
    public void BuildBrowserArguments_UsesStructuredEndpointWithoutCredentials()
    {
        var settings = new GlobalProxySettings
        {
            Enabled = true,
            Scheme = "HTTPS",
            Host = "proxy.example.test",
            Port = 8443,
            BypassList = "localhost,127.0.0.1",
            HasCredentials = true
        };

        var arguments = ProxyConfiguration.BuildBrowserArguments(settings);

        Assert.Contains("--proxy-server=https://proxy.example.test:8443", arguments);
        Assert.Contains("--proxy-bypass-list=\"localhost;127.0.0.1\"", arguments);
        Assert.DoesNotContain("username", arguments, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", arguments, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ftp", "proxy.example.test", 8080)]
    [InlineData("http", "https://proxy.example.test", 8080)]
    [InlineData("http", "user@proxy.example.test", 8080)]
    [InlineData("http", "proxy.example.test", 0)]
    [InlineData("http", "proxy.example.test", 65536)]
    public void NormalizeAndValidate_RejectsUnsafeEndpoints(
        string scheme,
        string host,
        int port)
    {
        Assert.Throws<ArgumentException>(() =>
            ProxyConfiguration.NormalizeAndValidate(new GlobalProxySettings
            {
                Enabled = true,
                Scheme = scheme,
                Host = host,
                Port = port
            }));
    }

    [Fact]
    public void MatchesChallengeUri_RequiresExactConfiguredProxy()
    {
        var settings = new GlobalProxySettings
        {
            Enabled = true,
            Scheme = "http",
            Host = "proxy.example.test",
            Port = 3128
        };

        Assert.True(ProxyConfiguration.MatchesChallengeUri(
            settings,
            "http://proxy.example.test:3128/"));
        Assert.False(ProxyConfiguration.MatchesChallengeUri(
            settings,
            "http://proxy.example.test:8080/"));
        Assert.False(ProxyConfiguration.MatchesChallengeUri(
            settings,
            "https://chatgpt.com/"));
    }

    [Fact]
    public async Task DpapiProxyCredentialStore_EncryptsRoundTripsAndDeletes_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temporary = new TemporaryDirectory();
        var store = new DpapiProxyCredentialStore(temporary.Path);
        var credentials = new ProxyCredentials("proxy-user", "proxy-password");

        Assert.Null(await store.GetAsync());
        await store.SaveAsync(credentials);
        Assert.Equal(credentials, await store.GetAsync());

        var protectedBytes = await File.ReadAllBytesAsync(
            Assert.Single(Directory.GetFiles(temporary.Path, "*.dpapi")));
        var protectedText = Encoding.UTF8.GetString(protectedBytes);
        Assert.DoesNotContain(credentials.UserName, protectedText);
        Assert.DoesNotContain(credentials.Password, protectedText);

        await store.DeleteAsync();
        Assert.Null(await store.GetAsync());
    }

    [Fact]
    public async Task InfrastructureSettingsJson_ContainsProxyMetadataButNoCredentials()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "infrastructure-settings.json");
        var store = new JsonInfrastructureAppSettingsStore(path);
        await store.SaveAsync(new InfrastructureAppSettings
        {
            Runtime = new AutoResumeSettings
            {
                DataDirectory = temporary.Path,
                ArtifactDirectory = temporary.Path,
                WorkerExecutablePath = "RorexAutoResume.App.exe",
                MaxConcurrentJobs = 1
            },
            ChatGptProjectUrl = "https://chatgpt.com/g/test/project",
            CandidateProjects =
            [
                new CandidateProjectSettings
                {
                    LegalName = "Hunter Galarneau",
                    ChatGptProjectUrl = "https://chatgpt.com/g/hunter/project",
                    ArtifactDirectory = Path.Combine(temporary.Path, "Hunter")
                }
            ],
            SharedWebViewUserDataDirectory = Path.Combine(temporary.Path, "WebView2"),
            Proxy = new GlobalProxySettings
            {
                Enabled = true,
                Scheme = "http",
                Host = "proxy.example.test",
                Port = 8080,
                HasCredentials = true
            }
        });

        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("proxy.example.test", json);
        Assert.DoesNotContain("proxy-user", json);
        Assert.DoesNotContain("proxy-password", json);
        Assert.DoesNotContain("userName", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
    }
}
