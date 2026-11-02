using System.Text.Json;
using RorexAutoResume.Core.Json;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Tests;

public sealed class JsonObjectExtractorTests
{
    [Theory]
    [InlineData("prefix {\"value\":1} suffix", "{\"value\":1}")]
    [InlineData("```json\n{\"value\":1}\n```", "{\"value\":1}")]
    [InlineData("```\r\n{\"value\":1}\r\n```", "{\"value\":1}")]
    [InlineData("noise {not-json} between {\"valid\":true} end", "{\"valid\":true}")]
    public void Extract_ReturnsFirstValidBalancedObject(string response, string expected)
    {
        Assert.Equal(expected, JsonObjectExtractor.Extract(response));
    }

    [Fact]
    public void Extract_IgnoresBracesAndEscapedQuotesInsideStrings()
    {
        const string expected =
            """{"text":"literal { and } plus \"quoted { text }\" and \\ slash","nested":{"ok":true}}""";
        var response = $"Model preamble: {expected} trailing prose with }}.";

        var actual = JsonObjectExtractor.Extract(response);

        Assert.Equal(expected, actual);
        using var document = JsonDocument.Parse(actual);
        Assert.Equal(
            "literal { and } plus \"quoted { text }\" and \\ slash",
            document.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public void Extract_PrefersValidObjectInsideFenceOverPlainSurroundingContent()
    {
        const string response =
            """
            Earlier example: {"source":"plain"}
            ```json
            {"source":"fenced","payload":{"braces":"{}"}}
            ```
            """;

        Assert.Equal(
            """{"source":"fenced","payload":{"braces":"{}"}}""",
            JsonObjectExtractor.Extract(response));
    }

    [Fact]
    public void EnumerateCandidates_ReturnsFencedThenNewestAndIncludesMalformedObjects()
    {
        const string response =
            """
            {"source":"old-plain"}
            ```json
            {not-json}
            {"source":"old-fenced"}
            {"source":"new-fenced"}
            ```
            {"source":"new-plain"}
            """;

        var candidates = JsonObjectExtractor.EnumerateCandidates(response);

        Assert.Equal(
            [
                """{"source":"new-fenced"}""",
                """{"source":"old-fenced"}""",
                "{not-json}",
                """{"source":"new-plain"}""",
                """{"source":"old-plain"}"""
            ],
            candidates.Select(candidate => candidate.Json));
        Assert.All(candidates.Take(3), candidate => Assert.True(candidate.IsFenced));
        Assert.All(candidates.Skip(3), candidate => Assert.False(candidate.IsFenced));
    }

    [Fact]
    public void Extract_PrefersNewestSyntacticallyValidFencedObject()
    {
        const string response =
            """
            ```json
            {"source":"old"}
            {invalid}
            {"source":"new"}
            ```
            """;

        Assert.Equal("""{"source":"new"}""", JsonObjectExtractor.Extract(response));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no object")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{\"unfinished\":true")]
    public void TryExtract_ReturnsFalseWhenNoValidObjectExists(string? response)
    {
        Assert.False(JsonObjectExtractor.TryExtract(response, out var json));
        Assert.Equal(string.Empty, json);
    }

    [Fact]
    public void Extract_ThrowsForContentWithoutAValidObject()
    {
        Assert.Throws<FormatException>(() => JsonObjectExtractor.Extract("```json\n[1,2]\n```"));
    }

    [Fact]
    public void TryDeserialize_DeserializesExtractedObject()
    {
        const string response = """Answer: {"Name":"Ada","Count":3}.""";

        var success = JsonObjectExtractor.TryDeserialize<Payload>(response, out var value, out var error);

        Assert.True(success);
        Assert.NotNull(value);
        Assert.Equal("Ada", value.Name);
        Assert.Equal(3, value.Count);
        Assert.Null(error);
    }

    [Fact]
    public void TryDeserialize_ReturnsParserErrorForTypeMismatch()
    {
        var success = JsonObjectExtractor.TryDeserialize<Payload>(
            """{"Name":"Ada","Count":"not-a-number"}""",
            out var value,
            out var error);

        Assert.False(success);
        Assert.Null(value);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryDeserialize_AcceptsResumeSummaryAsSingleString()
    {
        const string response =
            """{"name":"Ada","summary":"Builds reliable distributed systems.","experience":[],"education":[],"core_skills":[]}""";

        var success = JsonObjectExtractor.TryDeserialize<ResumeDocument>(
            response,
            out var value,
            out var error);

        Assert.True(success, error);
        Assert.NotNull(value);
        Assert.Equal(["Builds reliable distributed systems."], value.Summary);
    }

    private sealed record Payload(string Name, int Count);
}
