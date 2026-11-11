using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.Versioning;
using RorexAutoResume.Infrastructure.Security;

namespace RorexAutoResume.Tests;

[SupportedOSPlatform("windows")]
public sealed class DpapiTokenStoreTests
{
    [Fact]
    public async Task TokenStore_RoundTripsCreatesRegeneratesAndDeletes_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temporary = new TemporaryDirectory();
        var store = new DpapiTokenStore(temporary.Path);
        const string name = "extension-api";
        const string token = "deterministic-test-token-with-enough-content";

        Assert.Null(await store.GetAsync(name));
        await store.SetAsync(name, token);
        Assert.Equal(token, await store.GetAsync(name));

        var protectedBytes = await File.ReadAllBytesAsync(
            Assert.Single(Directory.GetFiles(temporary.Path, "*.dpapi")));
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(protectedBytes));

        Assert.Equal(token, await store.GetOrCreateAsync(name));
        var regenerated = await store.RegenerateAsync(name);
        Assert.NotEqual(token, regenerated);
        Assert.Equal(regenerated, await store.GetAsync(name));

        await store.DeleteAsync(name);
        Assert.Null(await store.GetAsync(name));
    }

    [Fact]
    public async Task ProxyCredentialStore_DiscardsUndecryptableCredentials_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temporary = new TemporaryDirectory();
        var store = new DpapiProxyCredentialStore(temporary.Path);
        await store.SaveAsync(new ProxyCredentials("proxy-user", "proxy-password"));

        var secretFile = Assert.Single(Directory.GetFiles(temporary.Path, "*.dpapi"));
        await File.WriteAllBytesAsync(secretFile, RandomNumberGenerator.GetBytes(64));

        Assert.Null(await store.GetAsync());
        Assert.False(File.Exists(secretFile));

        var replacement = new ProxyCredentials("new-user", "new-password");
        await store.SaveAsync(replacement);
        Assert.Equal(replacement, await store.GetAsync());
    }

    [Theory]
    [InlineData(16, 22)]
    [InlineData(32, 43)]
    [InlineData(128, 171)]
    public void GenerateToken_ProducesUrlSafeTokensWithExpectedLength(
        int byteLength,
        int expectedLength)
    {
        var first = DpapiTokenStore.GenerateToken(byteLength);
        var second = DpapiTokenStore.GenerateToken(byteLength);

        Assert.Equal(expectedLength, first.Length);
        Assert.Matches(UrlSafeTokenRegex(), first);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(129)]
    public void GenerateToken_RejectsUnsupportedByteLengths(int byteLength)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DpapiTokenStore.GenerateToken(byteLength));
    }

    private static Regex UrlSafeTokenRegex() => new("^[A-Za-z0-9_-]+$");
}
