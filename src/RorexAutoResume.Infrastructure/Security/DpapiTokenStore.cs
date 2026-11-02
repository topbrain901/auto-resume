using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.IO;

namespace RorexAutoResume.Infrastructure.Security;

[SupportedOSPlatform("windows")]
public sealed class DpapiTokenStore : ITokenStore
{
    private static readonly byte[] EntropyPrefix = Encoding.UTF8.GetBytes("RorexAutoResume.Token.v1:");
    private readonly string _directory;

    public DpapiTokenStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI token storage requires Windows.");
        }

        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public async Task<string?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        var path = GetPath(name);
        if (!File.Exists(path))
        {
            return null;
        }

        var protectedBytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            var plaintext = ProtectedData.Unprotect(
                protectedBytes,
                GetEntropy(name),
                DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (CryptographicException exception)
        {
            throw new InvalidDataException("The saved token cannot be decrypted for the current Windows user.", exception);
        }
    }

    public async Task SetAsync(string name, string token, CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var plaintext = Encoding.UTF8.GetBytes(token);
        try
        {
            var protectedBytes = ProtectedData.Protect(
                plaintext,
                GetEntropy(name),
                DataProtectionScope.CurrentUser);
            await AtomicWriteAsync(GetPath(name), protectedBytes, cancellationToken).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetPath(name);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public async Task<string> GetOrCreateAsync(
        string name,
        int byteLength = 32,
        CancellationToken cancellationToken = default)
    {
        if (byteLength is < 16 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        var existing = await GetAsync(name, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        var token = GenerateToken(byteLength);
        await SetAsync(name, token, cancellationToken).ConfigureAwait(false);
        return token;
    }

    public async Task<string> RegenerateAsync(
        string name,
        int byteLength = 32,
        CancellationToken cancellationToken = default)
    {
        var token = GenerateToken(byteLength);
        await SetAsync(name, token, cancellationToken).ConfigureAwait(false);
        return token;
    }

    public static string GenerateToken(int byteLength = 32)
    {
        if (byteLength is < 16 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        }

        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteLength))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private string GetPath(string name)
    {
        ValidateName(name);
        var fileName = PathSanitizer.SanitizeFileName(name, "token", 80) + ".dpapi";
        return PathSanitizer.BuildContainedPath(_directory, fileName);
    }

    private static byte[] GetEntropy(string name) =>
        [.. EntropyPrefix, .. Encoding.UTF8.GetBytes(name.Trim())];

    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 80 ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '.'))
        {
            throw new ArgumentException("Token names may contain only ASCII letters, digits, dot, dash, and underscore.", nameof(name));
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI token storage requires Windows.");
        }
    }

    private static async Task AtomicWriteAsync(
        string destination,
        byte[] content,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, destination, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
