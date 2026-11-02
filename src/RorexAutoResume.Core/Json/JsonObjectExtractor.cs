using System.Text.Json;
using System.Text.RegularExpressions;

namespace RorexAutoResume.Core.Json;

/// <summary>
/// Extracts balanced JSON objects from plain or Markdown-fenced model
/// responses. Braces inside JSON strings are ignored while balancing.
/// </summary>
public static partial class JsonObjectExtractor
{
    public static string Extract(string response)
    {
        if (!TryExtract(response, out var json))
        {
            throw new FormatException("The response does not contain a valid JSON object.");
        }

        return json;
    }

    public static bool TryExtract(string? response, out string json)
    {
        json = string.Empty;
        foreach (var candidate in EnumerateCandidates(response))
        {
            if (IsJsonObject(candidate.Json))
            {
                json = candidate.Json;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns every non-overlapping balanced object candidate in preference
    /// order: fenced candidates first, then unfenced candidates, newest first
    /// within each group. Candidates are balanced but are not necessarily
    /// syntactically valid JSON.
    /// </summary>
    public static IReadOnlyList<JsonObjectCandidate> EnumerateCandidates(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return [];
        }

        var fenceBodies = MarkdownFenceRegex()
            .Matches(response)
            .Cast<Match>()
            .Select(match => match.Groups["body"])
            .Select(group => (Start: group.Index, End: group.Index + group.Length))
            .ToArray();
        var candidates = new List<JsonObjectCandidate>();

        for (var start = 0; start < response.Length; start++)
        {
            if (response[start] != '{' ||
                !TryFindBalancedObjectEnd(response.AsSpan(), start, out var end))
            {
                continue;
            }

            var isFenced = fenceBodies.Any(fence =>
                start >= fence.Start && end <= fence.End);
            candidates.Add(new(
                response[start..end],
                isFenced,
                start,
                end - start));
            start = end - 1;
        }

        return candidates
            .OrderByDescending(candidate => candidate.IsFenced)
            .ThenByDescending(candidate => candidate.StartIndex)
            .ToArray();
    }

    public static bool TryDeserialize<T>(
        string? response,
        out T? value,
        out string? error,
        JsonSerializerOptions? options = null)
    {
        value = default;
        error = null;

        if (!TryExtract(response, out var json))
        {
            error = "The response does not contain a valid JSON object.";
            return false;
        }

        try
        {
            value = JsonSerializer.Deserialize<T>(json, options);
            if (value is null)
            {
                error = "The JSON object deserialized to null.";
                return false;
            }

            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
        catch (NotSupportedException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static bool TryFindBalancedObjectEnd(
        ReadOnlySpan<char> text,
        int start,
        out int end)
    {
        end = -1;
        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var index = start; index < text.Length; index++)
        {
            var current = text[index];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (current == '"')
            {
                inString = true;
                continue;
            }

            if (current == '{')
            {
                depth++;
                continue;
            }

            if (current != '}')
            {
                continue;
            }

            depth--;
            if (depth == 0)
            {
                end = index + 1;
                return true;
            }

            if (depth < 0)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsJsonObject(string candidate)
    {
        try
        {
            using var document = JsonDocument.Parse(candidate);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(
        @"```(?:json)?[ \t]*\r?\n?(?<body>[\s\S]*?)```",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownFenceRegex();
}

public sealed record JsonObjectCandidate(
    string Json,
    bool IsFenced,
    int StartIndex,
    int Length);
