using System.Security.Cryptography;
using System.Text;

namespace RorexAutoResume.Core.Domain;

public static class TailorJobIdentity
{
    private const char Separator = '\u001F';

    public static string CreateKey(string company, string title)
        => CreateKey(string.Empty, company, title);

    public static string CreateKey(string? clientInstanceId, string company, string title)
        => CreateKey(clientInstanceId, string.Empty, company, title);

    public static string CreateKey(
        string? clientInstanceId,
        string? legalName,
        string company,
        string title)
    {
        var candidate = string.IsNullOrWhiteSpace(legalName)
            ? string.Empty
            : $"candidate:{NormalizeComponent(legalName)}{Separator}";
        var normalized = string.IsNullOrWhiteSpace(clientInstanceId)
            ? $"{candidate}{NormalizeComponent(company)}{Separator}{NormalizeComponent(title)}"
            : $"client:{clientInstanceId.Trim().ToLowerInvariant()}{Separator}" +
              $"{candidate}{NormalizeComponent(company)}{Separator}{NormalizeComponent(title)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant();
    }

    public static string NormalizeComponent(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var source = value.Normalize(NormalizationForm.FormKC).Trim();
        var builder = new StringBuilder(source.Length);
        var pendingSpace = false;
        foreach (var character in source)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(char.ToUpperInvariant(character));
        }

        return builder.ToString();
    }
}
