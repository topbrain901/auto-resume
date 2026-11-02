using System.Security.Cryptography;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Tests;

internal static class InfrastructureTestData
{
    internal static readonly DateTimeOffset Epoch =
        new(2026, 4, 5, 6, 7, 8, TimeSpan.Zero);

    internal static readonly byte[] PdfBytes = "%PDF-1.7\n%%EOF\n"u8.ToArray();

    internal static ResumeDocument Resume() => new()
    {
        Name = "Ada Lovelace",
        Contact = "ada@example.test",
        Title = "Principal Engineer",
        HeadlineStack = "C# | SQLite",
        Summary = ["Builds **reliable** systems."],
        CoreSkills = [new ResumeSkillGroup { Category = "Languages", Items = "C#, SQL" }],
        Experience =
        [
            new ResumeExperience
            {
                Role = "Engineer",
                Company = "Example Corp",
                Bullets = ["Delivered deterministic automation."]
            }
        ],
        Education = [new ResumeEducation { Degree = "BSc", School = "Example University" }]
    };

    internal static TailorJob Job(
        string idempotencyKey,
        Guid? id = null,
        DateTimeOffset? now = null,
        string legalName = "")
    {
        var timestamp = now ?? Epoch;
        return TailorJob.Create(
            new TailorJobInput(
                new Uri("https://jobs.example.test/role"),
                "Example Corp",
                "Principal Engineer",
                new string('x', 200),
                LegalName: string.IsNullOrWhiteSpace(legalName)
                    ? $"Test Candidate {idempotencyKey}"
                    : legalName),
            idempotencyKey,
            timestamp,
            maxAttempts: 3,
            id: id ?? Guid.NewGuid());
    }

    internal static TailorArtifact Artifact(string path, DateTimeOffset? now = null)
    {
        var bytes = File.ReadAllBytes(path);
        return new TailorArtifact(
            Path.GetFileName(path),
            Path.GetFullPath(path),
            "application/pdf",
            bytes.LongLength,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            now ?? Epoch);
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    internal TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "RorexAutoResume.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    internal string Path { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
