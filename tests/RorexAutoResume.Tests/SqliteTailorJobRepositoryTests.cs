using Microsoft.Data.Sqlite;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Infrastructure.Persistence;
using System.Text.Json;

namespace RorexAutoResume.Tests;

public sealed class SqliteTailorJobRepositoryTests
{
    [Fact]
    public async Task InitializeAddGetAndIdempotencyLookup_AreDurableAndIdempotent()
    {
        using var temporary = new TemporaryDirectory();
        var databasePath = Path.Combine(temporary.Path, "nested", "jobs.db");
        var job = InfrastructureTestData.Job(
            "stable-key",
            Guid.Parse("78c77c46-9377-437c-8a51-fe65466d229a"));
        job.Queue(InfrastructureTestData.Epoch.AddSeconds(1));

        await using (var repository = new SqliteTailorJobRepository(databasePath))
        {
            await repository.InitializeAsync();
            await repository.InitializeAsync();
            Assert.True(File.Exists(databasePath));

            await repository.AddAsync(job);

            var byId = await repository.GetAsync(job.Id);
            var byKey = await repository.FindByIdempotencyKeyAsync(" stable-key ");
            Assert.NotNull(byId);
            Assert.NotNull(byKey);
            Assert.Equal(job.Id, byId!.Id);
            Assert.Equal(job.Input, byId.Input);
            Assert.Equal(job.Status, byId.Status);
            Assert.Equal(job.Version, byId.Version);
            Assert.Equal(job.NextAttemptAtUtc, byId.NextAttemptAtUtc);
            Assert.Equal(job.History, byId.History);
            Assert.Equal(job.Id, byKey!.Id);

            var duplicate = InfrastructureTestData.Job("stable-key");
            var exception = await Assert.ThrowsAsync<DuplicateIdempotencyKeyException>(
                () => repository.AddAsync(duplicate));
            Assert.Equal("stable-key", exception.IdempotencyKey);
        }

        await using var reopened = new SqliteTailorJobRepository(databasePath);
        var persisted = await reopened.GetAsync(job.Id);
        Assert.NotNull(persisted);
        Assert.Equal(TailorJobStatus.Queued, persisted!.Status);
        Assert.Equal(job.Version, persisted.Version);
        Assert.Equal(job.History, persisted.History);
    }

    [Fact]
    public async Task ListAndPending_FilterOrderPageAndRespectDueTime()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var epoch = InfrastructureTestData.Epoch;

        var dueFirst = InfrastructureTestData.Job("due-first", now: epoch);
        dueFirst.Queue(epoch);
        var dueSecond = InfrastructureTestData.Job("due-second", now: epoch.AddSeconds(1));
        dueSecond.Queue(epoch.AddSeconds(2));
        var future = InfrastructureTestData.Job("future", now: epoch.AddSeconds(3));
        future.Queue(epoch.AddHours(1));
        var completed = InfrastructureTestData.Job("completed", now: epoch.AddSeconds(4));
        completed.Queue(epoch.AddSeconds(4));
        completed.Start(epoch.AddSeconds(5));
        var pdfPath = Path.Combine(temporary.Path, "complete.pdf");
        await File.WriteAllBytesAsync(pdfPath, InfrastructureTestData.PdfBytes);
        completed.Complete(
            InfrastructureTestData.Resume(),
            InfrastructureTestData.Artifact(pdfPath),
            epoch.AddSeconds(6));

        foreach (var job in new[] { dueFirst, dueSecond, future, completed })
        {
            await repository.AddAsync(job);
        }

        var pending = await repository.GetPendingAsync(epoch.AddMinutes(1), maximumCount: 10);
        Assert.Equal([dueFirst.Id, dueSecond.Id], pending.Select(job => job.Id));

        var queued = await repository.ListAsync(
            new TailorJobQuery([TailorJobStatus.Queued], Offset: 1, Limit: 1, NewestFirst: false));
        Assert.Single(queued);
        Assert.Equal(dueSecond.Id, queued[0].Id);

        var newest = await repository.ListAsync(
            new TailorJobQuery(null, Offset: 0, Limit: 2, NewestFirst: true));
        Assert.Equal([future.Id, completed.Id], newest.Select(job => job.Id));
    }

    [Fact]
    public async Task Search_FiltersSavedInputsByAllSpaceSeparatedTerms()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));

        TailorJob Create(
            string key,
            string company,
            string title,
            string jobDescription,
            DateTimeOffset created) =>
            TailorJob.Create(
                new TailorJobInput(
                    new Uri($"https://jobs.example.test/{key}"),
                    company,
                    title,
                    jobDescription,
                    LegalName: "Search Candidate"),
                key,
                created,
                maxAttempts: 3);

        var expected = Create(
            "match",
            "Acme Holdings",
            "Senior Platform Engineer",
            "Build distributed cloud security systems for enterprise customers.",
            InfrastructureTestData.Epoch.AddMinutes(3));
        var wrongTitle = Create(
            "wrong-title",
            "Acme Holdings",
            "Product Manager",
            "Lead distributed cloud security product planning and delivery.",
            InfrastructureTestData.Epoch.AddMinutes(2));
        var wrongCompany = Create(
            "wrong-company",
            "Contoso",
            "Senior Platform Engineer",
            "Build distributed cloud security systems for enterprise customers.",
            InfrastructureTestData.Epoch.AddMinutes(1));
        foreach (var job in new[] { expected, wrongTitle, wrongCompany })
        {
            await repository.AddAsync(job);
        }

        var results = await repository.SearchAsync(
            new TailorJobSearchQuery(
                JobDescription: "SECURITY distributed",
                Company: "acme holdings",
                Title: "platform engineer"));

        Assert.Single(results);
        Assert.Equal(expected.Id, results[0].Id);
        Assert.Empty(await repository.SearchAsync(new TailorJobSearchQuery()));
    }

    [Fact]
    public async Task Save_UsesOptimisticConcurrencyAndReportsActualVersion()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var original = InfrastructureTestData.Job("concurrency-key");
        original.Queue(InfrastructureTestData.Epoch);
        await repository.AddAsync(original);

        var winner = (await repository.GetAsync(original.Id))!;
        var stale = (await repository.GetAsync(original.Id))!;
        var expectedVersion = winner.Version;
        winner.Start(InfrastructureTestData.Epoch.AddSeconds(1));
        stale.RequestCancellation("stale update", InfrastructureTestData.Epoch.AddSeconds(2));

        await repository.SaveAsync(winner, expectedVersion);
        var exception = await Assert.ThrowsAsync<TailorJobConcurrencyException>(
            () => repository.SaveAsync(stale, expectedVersion));

        Assert.Equal(original.Id, exception.JobId);
        Assert.Equal(expectedVersion, exception.ExpectedVersion);
        Assert.Equal(winner.Version, exception.ActualVersion);
        Assert.Equal(TailorJobStatus.Running, (await repository.GetAsync(original.Id))!.Status);
    }

    [Fact]
    public async Task CountsAndTerminalDeletion_AreEfficientAndProtectActiveJobs()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var queued = InfrastructureTestData.Job("keep-active");
        queued.Queue(InfrastructureTestData.Epoch);
        var failed = InfrastructureTestData.Job("delete-terminal");
        failed.Queue(InfrastructureTestData.Epoch);
        failed.Fail("finished with an error", InfrastructureTestData.Epoch.AddSeconds(1));
        await repository.AddAsync(queued);
        await repository.AddAsync(failed);

        var counts = await repository.CountByStatusAsync();
        Assert.Equal(1, counts[TailorJobStatus.Queued]);
        Assert.Equal(1, counts[TailorJobStatus.Failed]);

        var deleted = await repository.DeleteTerminalAsync([queued.Id, failed.Id]);

        Assert.Equal(1, deleted);
        Assert.NotNull(await repository.GetAsync(queued.Id));
        Assert.Null(await repository.GetAsync(failed.Id));
    }

    [Fact]
    public async Task DeleteTerminal_RemovesSubmissionKeysSoTheSameRequestCanBeSubmittedAgain()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var input = new TailorJobInput(
            new Uri("https://jobs.example.test/engineer"),
            "Acme",
            "Engineer",
            new string('a', 200));
        var first = await repository.SubmitLatestAsync(
            input,
            "extension.same-request",
            InfrastructureTestData.Epoch,
            3);
        var expectedVersion = first.Job.Version;
        first.Job.Fail("test cleanup", InfrastructureTestData.Epoch.AddSeconds(2));
        await repository.SaveAsync(first.Job, expectedVersion);

        var deleted = await repository.DeleteTerminalAsync([first.Job.Id]);
        var second = await repository.SubmitLatestAsync(
            input,
            "extension.same-request",
            InfrastructureTestData.Epoch.AddSeconds(3),
            3);

        Assert.Equal(1, deleted);
        Assert.Equal(TailorSubmissionDisposition.Created, second.Disposition);
        Assert.NotEqual(first.Job.Id, second.Job.Id);
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    [Fact]
    public async Task Initialize_RemovesOrphanedSubmissionKeysLeftByOlderDeletionBehavior()
    {
        using var temporary = new TemporaryDirectory();
        var databasePath = Path.Combine(temporary.Path, "jobs.db");
        await using (var repository = new SqliteTailorJobRepository(databasePath))
        {
            await repository.CountByStatusAsync();
        }

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO tailor_submissions (
                    request_id, idempotency_key, job_id, revision,
                    payload_hash, is_current, created_utc)
                VALUES (
                    $request, $key, $job, 1,
                    'old-payload', 1, '2026-01-01T00:00:00.0000000+00:00');
                """;
            command.Parameters.AddWithValue("$request", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$key", "extension.orphaned-request");
            command.Parameters.AddWithValue("$job", Guid.NewGuid().ToString("D"));
            await command.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteTailorJobRepository(databasePath);
        var submission = await reopened.SubmitLatestAsync(
            new TailorJobInput(
                new Uri("https://jobs.example.test/orphan-recovery"),
                "Acme",
                "Engineer",
                new string('a', 200)),
            "extension.orphaned-request",
            InfrastructureTestData.Epoch,
            3);

        Assert.Equal(TailorSubmissionDisposition.Created, submission.Disposition);
    }

    [Fact]
    public async Task SubmitLatest_ReplacesMatchingIdentityAndFencesSupersededRequest()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var firstInput = new TailorJobInput(
            new Uri("https://jobs.example.test/first"),
            "Acme  Corp",
            "Senior Engineer",
            new string('a', 200));
        var secondInput = firstInput with
        {
            JobUrl = new Uri("https://jobs.example.test/newest"),
            Company = " acme corp ",
            Title = "SENIOR   ENGINEER",
            JobDescription = new string('b', 250)
        };

        var first = await repository.SubmitLatestAsync(
            firstInput, "first-key", InfrastructureTestData.Epoch, 3);
        var replacement = await repository.SubmitLatestAsync(
            secondInput, "second-key", InfrastructureTestData.Epoch.AddSeconds(1), 4);
        var replay = await repository.SubmitLatestAsync(
            secondInput, "second-key", InfrastructureTestData.Epoch.AddSeconds(2), 4);

        Assert.Equal(TailorSubmissionDisposition.Created, first.Disposition);
        Assert.Equal(TailorSubmissionDisposition.Replaced, replacement.Disposition);
        Assert.Equal(TailorSubmissionDisposition.Replayed, replay.Disposition);
        Assert.Equal(first.Job.Id, replacement.Job.Id);
        Assert.NotEqual(first.RequestId, replacement.RequestId);
        Assert.Equal(secondInput, replacement.Job.Input);
        Assert.Single(await repository.ListAsync(new TailorJobQuery(Limit: 10)));

        var stale = await repository.ResolveRequestAsync(first.RequestId);
        var current = await repository.ResolveRequestAsync(replacement.RequestId);
        Assert.NotNull(stale);
        Assert.False(stale!.IsCurrent);
        Assert.NotNull(current);
        Assert.True(current!.IsCurrent);
    }

    [Fact]
    public async Task SubmitLatest_IsolatesMatchingCompanyAndRoleByClientInstance()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var firstClient = Guid.NewGuid().ToString("D");
        var secondClient = Guid.NewGuid().ToString("D");
        var input = new TailorJobInput(
            new Uri("https://jobs.example.test/shared-role"),
            "Acme Corp",
            "Senior Engineer",
            new string('a', 200),
            firstClient);

        var first = await repository.SubmitLatestAsync(
            input, "profile-one", InfrastructureTestData.Epoch, 3);
        var second = await repository.SubmitLatestAsync(
            input with { ClientInstanceId = secondClient },
            "profile-two",
            InfrastructureTestData.Epoch.AddSeconds(1),
            3);
        var replacement = await repository.SubmitLatestAsync(
            input with { JobDescription = new string('b', 200) },
            "profile-one-newer",
            InfrastructureTestData.Epoch.AddSeconds(2),
            3);

        Assert.Equal(TailorSubmissionDisposition.Created, first.Disposition);
        Assert.Equal(TailorSubmissionDisposition.Created, second.Disposition);
        Assert.Equal(TailorSubmissionDisposition.Replaced, replacement.Disposition);
        Assert.Equal(first.Job.Id, replacement.Job.Id);
        Assert.NotEqual(first.Job.Id, second.Job.Id);
        Assert.Equal(2, (await repository.ListAsync(new TailorJobQuery(Limit: 10))).Count);
    }

    [Fact]
    public async Task SubmitLatest_IsolatesMatchingCompanyAndRoleByLegalName()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var input = new TailorJobInput(
            new Uri("https://jobs.example.test/shared-role"),
            "Acme Corp",
            "Senior Engineer",
            new string('a', 200),
            Guid.NewGuid().ToString("D"),
            "Hunter Galarneau");

        var hunter = await repository.SubmitLatestAsync(
            input,
            "hunter-profile",
            InfrastructureTestData.Epoch,
            3);
        var brandon = await repository.SubmitLatestAsync(
            input with { LegalName = "Brandon Rossler" },
            "brandon-profile",
            InfrastructureTestData.Epoch.AddSeconds(1),
            3);

        Assert.Equal(TailorSubmissionDisposition.Created, hunter.Disposition);
        Assert.Equal(TailorSubmissionDisposition.Created, brandon.Disposition);
        Assert.NotEqual(hunter.Job.Id, brandon.Job.Id);
    }

    [Fact]
    public async Task SubmitLatestResume_AtomicallyPersistsProvidedResumeOnQueuedJob()
    {
        using var temporary = new TemporaryDirectory();
        await using var repository =
            new SqliteTailorJobRepository(Path.Combine(temporary.Path, "jobs.db"));
        var input = new TailorJobInput(
            new Uri("https://manual.rorex.local/resume-json/test"),
            "Example Corp",
            "Principal Engineer",
            new string('m', 200));
        var resume = InfrastructureTestData.Resume();

        var created = await repository.SubmitLatestResumeAsync(
            input,
            resume,
            "manual-json-key",
            InfrastructureTestData.Epoch,
            3);
        var replay = await repository.SubmitLatestResumeAsync(
            input,
            resume,
            "manual-json-key",
            InfrastructureTestData.Epoch.AddSeconds(1),
            3);
        var persisted = await repository.GetAsync(created.Job.Id);

        Assert.Equal(TailorSubmissionDisposition.Created, created.Disposition);
        Assert.Equal(TailorSubmissionDisposition.Replayed, replay.Disposition);
        Assert.Equal(TailorJobStatus.Queued, persisted!.Status);
        Assert.Equal(
            JsonSerializer.Serialize(resume),
            JsonSerializer.Serialize(persisted.Resume));
        Assert.Equal(TailorJobEventType.ResumeProvided, persisted.History[^1].Type);
    }
}
