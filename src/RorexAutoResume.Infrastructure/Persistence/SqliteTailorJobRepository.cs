using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using RorexAutoResume.Core.Abstractions;
using RorexAutoResume.Core.Domain;
using RorexAutoResume.Core.Models;

namespace RorexAutoResume.Infrastructure.Persistence;

public sealed class SqliteTailorJobRepository :
    ITailorJobRepository,
    ITailorJobQueryRepository,
    ITailorJobMaintenanceRepository,
    IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private volatile bool _initialized;

    public SqliteTailorJobRepository(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            ForeignKeys = true
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initializationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS tailor_jobs (
                    id TEXT NOT NULL PRIMARY KEY,
                    idempotency_key TEXT NOT NULL UNIQUE,
                    status INTEGER NOT NULL,
                    version INTEGER NOT NULL,
                    next_attempt_utc TEXT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    state_json TEXT NOT NULL,
                    identity_key TEXT NULL,
                    current_request_id TEXT NULL,
                    submission_revision INTEGER NOT NULL DEFAULT 1
                );

                CREATE INDEX IF NOT EXISTS ix_tailor_jobs_pending
                    ON tailor_jobs(status, next_attempt_utc, created_utc);
                CREATE INDEX IF NOT EXISTS ix_tailor_jobs_updated
                    ON tailor_jobs(updated_utc DESC);

                CREATE TABLE IF NOT EXISTS tailor_submissions (
                    request_id TEXT NOT NULL PRIMARY KEY,
                    idempotency_key TEXT NOT NULL UNIQUE,
                    job_id TEXT NOT NULL,
                    revision INTEGER NOT NULL,
                    payload_hash TEXT NOT NULL,
                    is_current INTEGER NOT NULL,
                    created_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_tailor_submissions_job
                    ON tailor_submissions(job_id, revision DESC);

                DELETE FROM tailor_submissions
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM tailor_jobs
                    WHERE tailor_jobs.id = tailor_submissions.job_id
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await MigrateIdentitySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private async Task MigrateIdentitySchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(
            await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        await versionCommand.DisposeAsync().ConfigureAwait(false);
        if (version >= 2)
        {
            return;
        }

        await BackupBeforeMigrationAsync(connection, cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var columnCommand = connection.CreateCommand())
            {
                columnCommand.Transaction = transaction;
                columnCommand.CommandText = "PRAGMA table_info(tailor_jobs);";
                await using var reader = await columnCommand.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    columns.Add(reader.GetString(1));
                }
            }

            foreach (var definition in new[]
                     {
                         ("identity_key", "TEXT NULL"),
                         ("current_request_id", "TEXT NULL"),
                         ("submission_revision", "INTEGER NOT NULL DEFAULT 1")
                     })
            {
                if (columns.Contains(definition.Item1))
                {
                    continue;
                }

                await using var alter = connection.CreateCommand();
                alter.Transaction = transaction;
                alter.CommandText =
                    $"ALTER TABLE tailor_jobs ADD COLUMN {definition.Item1} {definition.Item2};";
                await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var existing = new List<TailorJob>();
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT state_json FROM tailor_jobs;";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existing.Add(Deserialize(reader.GetString(0)));
                }
            }

            foreach (var group in existing.GroupBy(job => job.IdentityKey, StringComparer.Ordinal))
            {
                var ordered = group
                    .OrderByDescending(job => job.SubmittedAtUtc)
                    .ThenByDescending(job => job.UpdatedAtUtc)
                    .ThenByDescending(job => job.Id)
                    .ToArray();
                var winner = ordered[0];
                await UpdateMigratedJobAsync(connection, transaction, winner, cancellationToken)
                    .ConfigureAwait(false);
                await InsertSubmissionAsync(
                        connection,
                        transaction,
                        winner.CurrentRequestId,
                        winner.IdempotencyKey,
                        winner.Id,
                        winner.SubmissionRevision,
                        PayloadHash(winner.Input),
                        isCurrent: true,
                        winner.SubmittedAtUtc,
                        cancellationToken)
                    .ConfigureAwait(false);

                foreach (var loser in ordered.Skip(1))
                {
                    await InsertSubmissionAsync(
                            connection,
                            transaction,
                            loser.CurrentRequestId,
                            loser.IdempotencyKey,
                            winner.Id,
                            loser.SubmissionRevision,
                            PayloadHash(loser.Input),
                            isCurrent: false,
                            loser.SubmittedAtUtc,
                            cancellationToken)
                        .ConfigureAwait(false);
                    await using var delete = connection.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM tailor_jobs WHERE id = $id;";
                    delete.Parameters.AddWithValue("$id", loser.Id.ToString("D"));
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await using (var index = connection.CreateCommand())
            {
                index.Transaction = transaction;
                index.CommandText =
                    """
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_tailor_jobs_identity
                        ON tailor_jobs(identity_key)
                        WHERE identity_key IS NOT NULL;
                    PRAGMA user_version = 2;
                    """;
                await index.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private async Task BackupBeforeMigrationAsync(
        SqliteConnection source,
        CancellationToken cancellationToken)
    {
        await using var count = source.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM tailor_jobs;";
        if (Convert.ToInt64(
                await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture) == 0)
        {
            return;
        }

        var backupPath = DatabasePath + ".pre-identity-v2.bak";
        if (File.Exists(backupPath))
        {
            return;
        }

        var backupConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        await using var target = new SqliteConnection(backupConnectionString);
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);
        source.BackupDatabase(target);
    }

    public async Task<TailorJob?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT state_json FROM tailor_jobs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is string json ? Deserialize(json) : null;
    }

    public async Task<TailorJob?> FindByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT j.state_json
            FROM tailor_submissions s
            JOIN tailor_jobs j ON j.id = s.job_id
            WHERE s.idempotency_key = $key
            UNION ALL
            SELECT state_json
            FROM tailor_jobs
            WHERE idempotency_key = $key
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$key", idempotencyKey.Trim());
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is string json ? Deserialize(json) : null;
    }

    public async Task<IReadOnlyList<TailorJob>> GetPendingAsync(
        DateTimeOffset dueAtOrBeforeUtc,
        int maximumCount,
        CancellationToken cancellationToken = default)
    {
        if (maximumCount is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumCount));
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT state_json
            FROM tailor_jobs
            WHERE status IN ($accepted, $queued, $running, $retrying, $cancelling)
              AND (next_attempt_utc IS NULL OR next_attempt_utc <= $due)
            ORDER BY COALESCE(next_attempt_utc, created_utc), created_utc
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$accepted", (int)TailorJobStatus.Accepted);
        command.Parameters.AddWithValue("$queued", (int)TailorJobStatus.Queued);
        command.Parameters.AddWithValue("$running", (int)TailorJobStatus.Running);
        command.Parameters.AddWithValue("$retrying", (int)TailorJobStatus.Retrying);
        command.Parameters.AddWithValue("$cancelling", (int)TailorJobStatus.CancellationRequested);
        command.Parameters.AddWithValue("$due", FormatDate(dueAtOrBeforeUtc));
        command.Parameters.AddWithValue("$limit", maximumCount);
        return await ReadJobsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddAsync(TailorJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO tailor_jobs (
                id, idempotency_key, status, version, next_attempt_utc,
                created_utc, updated_utc, state_json, identity_key,
                current_request_id, submission_revision)
            VALUES (
                $id, $key, $status, $version, $next,
                $created, $updated, $state, $identity,
                $request, $revision);
            """;
        AddJobParameters(command, job);
        AddIdentityParameters(command, job);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new DuplicateIdempotencyKeyException(job.IdempotencyKey, exception);
        }
    }

    public Task<TailorSubmissionResult> SubmitLatestAsync(
        TailorJobInput input,
        string idempotencyKey,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken = default) =>
        SubmitLatestCoreAsync(
            input,
            providedResume: null,
            idempotencyKey,
            now,
            maxAttempts,
            cancellationToken);

    public Task<TailorSubmissionResult> SubmitLatestResumeAsync(
        TailorJobInput input,
        ResumeDocument resume,
        string idempotencyKey,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resume);
        return SubmitLatestCoreAsync(
            input,
            resume,
            idempotencyKey,
            now,
            maxAttempts,
            cancellationToken);
    }

    private async Task<TailorSubmissionResult> SubmitLatestCoreAsync(
        TailorJobInput input,
        ResumeDocument? providedResume,
        string idempotencyKey,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }

        var key = idempotencyKey.Trim();
        var payloadHash = PayloadHash(input, providedResume);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            await using (var writeLock = connection.CreateCommand())
            {
                writeLock.Transaction = transaction;
                writeLock.CommandText = "UPDATE tailor_jobs SET id = id WHERE 0;";
                await writeLock.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var replay = connection.CreateCommand())
            {
                replay.Transaction = transaction;
                replay.CommandText =
                    """
                    SELECT s.request_id, s.revision, s.payload_hash, s.is_current, j.state_json
                    FROM tailor_submissions s
                    JOIN tailor_jobs j ON j.id = s.job_id
                    WHERE s.idempotency_key = $key;
                    """;
                replay.Parameters.AddWithValue("$key", key);
                await using var reader = await replay.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!reader.GetString(2).Equals(payloadHash, StringComparison.Ordinal))
                    {
                        throw new DuplicateIdempotencyKeyException(key);
                    }

                    var result = new TailorSubmissionResult(
                        Deserialize(reader.GetString(4)),
                        Guid.Parse(reader.GetString(0)),
                        reader.GetInt64(1),
                        reader.GetInt64(3) == 1
                            ? TailorSubmissionDisposition.Replayed
                            : TailorSubmissionDisposition.Superseded);
                    transaction.Commit();
                    return result;
                }
            }

            var identityKey = TailorJobIdentity.CreateKey(
                input.ClientInstanceId,
                input.LegalName,
                input.Company,
                input.Title);
            TailorJob? job;
            await using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT state_json FROM tailor_jobs WHERE identity_key = $identity;";
                find.Parameters.AddWithValue("$identity", identityKey);
                var state = await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                job = state is string json ? Deserialize(json) : null;
            }

            var requestId = Guid.NewGuid();
            TailorSubmissionDisposition disposition;
            if (job is null)
            {
                job = TailorJob.Create(
                    input,
                    key,
                    now,
                    maxAttempts,
                    requestId: requestId);
                job.Queue(now);
                if (providedResume is not null)
                {
                    job.ProvideResume(providedResume, now);
                }

                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText =
                    """
                    INSERT INTO tailor_jobs (
                        id, idempotency_key, status, version, next_attempt_utc,
                        created_utc, updated_utc, state_json, identity_key,
                        current_request_id, submission_revision)
                    VALUES (
                        $id, $key, $status, $version, $next,
                        $created, $updated, $state, $identity,
                        $request, $revision);
                    """;
                AddJobParameters(insert, job);
                AddIdentityParameters(insert, job);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                disposition = TailorSubmissionDisposition.Created;
            }
            else
            {
                job.ReplaceSubmission(input, key, requestId, maxAttempts, now);
                if (providedResume is not null)
                {
                    job.ProvideResume(providedResume, now);
                }

                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    """
                    UPDATE tailor_jobs
                    SET idempotency_key = $key,
                        status = $status,
                        version = $version,
                        next_attempt_utc = $next,
                        updated_utc = $updated,
                        state_json = $state,
                        identity_key = $identity,
                        current_request_id = $request,
                        submission_revision = $revision
                    WHERE id = $id;
                    """;
                AddJobParameters(update, job);
                AddIdentityParameters(update, job);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var supersede = connection.CreateCommand();
                supersede.Transaction = transaction;
                supersede.CommandText =
                    "UPDATE tailor_submissions SET is_current = 0 WHERE job_id = $job;";
                supersede.Parameters.AddWithValue("$job", job.Id.ToString("D"));
                await supersede.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                disposition = TailorSubmissionDisposition.Replaced;
            }

            await InsertSubmissionAsync(
                    connection,
                    transaction,
                    requestId,
                    key,
                    job.Id,
                    job.SubmissionRevision,
                    payloadHash,
                    isCurrent: true,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
            transaction.Commit();
            return new TailorSubmissionResult(job, requestId, job.SubmissionRevision, disposition);
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public async Task<TailorSubmissionResolution?> ResolveRequestAsync(
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        if (requestId == Guid.Empty)
        {
            return null;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT s.revision, s.is_current, j.state_json
            FROM tailor_submissions s
            JOIN tailor_jobs j ON j.id = s.job_id
            WHERE s.request_id = $request;
            """;
        command.Parameters.AddWithValue("$request", requestId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new TailorSubmissionResolution(
                Deserialize(reader.GetString(2)),
                requestId,
                reader.GetInt64(0),
                reader.GetInt64(1) == 1);
        }

        var legacy = await GetAsync(requestId, cancellationToken).ConfigureAwait(false);
        return legacy is null
            ? null
            : new TailorSubmissionResolution(
                legacy,
                requestId,
                legacy.SubmissionRevision,
                legacy.CurrentRequestId == requestId);
    }

    public async Task SaveAsync(
        TailorJob job,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (expectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedVersion));
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE tailor_jobs
            SET status = $status,
                version = $version,
                next_attempt_utc = $next,
                updated_utc = $updated,
                state_json = $state
            WHERE id = $id AND version = $expected;
            """;
        AddJobParameters(command, job);
        command.Parameters.AddWithValue("$expected", expectedVersion);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 1)
        {
            return;
        }

        await using var actualCommand = connection.CreateCommand();
        actualCommand.CommandText = "SELECT version FROM tailor_jobs WHERE id = $id;";
        actualCommand.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        var actual = await actualCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        throw new TailorJobConcurrencyException(
            job.Id,
            expectedVersion,
            actual is long version ? version : null);
    }

    public async Task<TailorJob?> FindLatestCompletedAsync(
        Uri? jobUrl,
        string? identityKey,
        string? clientInstanceId,
        string? legalName,
        CancellationToken cancellationToken = default)
    {
        if (jobUrl is not null && (!jobUrl.IsAbsoluteUri ||
            (jobUrl.Scheme != Uri.UriSchemeHttp && jobUrl.Scheme != Uri.UriSchemeHttps)))
        {
            throw new ArgumentException("The recovery job URL must be an absolute HTTP(S) URL.", nameof(jobUrl));
        }

        var normalizedIdentity = string.IsNullOrWhiteSpace(identityKey) ? null : identityKey.Trim();
        var normalizedClientInstanceId = clientInstanceId?.Trim() ?? string.Empty;
        var normalizedLegalName = string.IsNullOrWhiteSpace(legalName)
            ? string.Empty
            : TailorJobIdentity.NormalizeComponent(legalName);
        if (jobUrl is null && normalizedIdentity is null)
        {
            throw new ArgumentException("A job URL or identity key is required.");
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (jobUrl is not null)
        {
            var expectedUrl = NormalizeRecoveryUrl(jobUrl);
            await using var urlCommand = connection.CreateCommand();
            urlCommand.CommandText =
                """
                SELECT state_json
                FROM tailor_jobs
                WHERE status = $completed
                ORDER BY updated_utc DESC, created_utc DESC, id DESC;
                """;
            urlCommand.Parameters.AddWithValue("$completed", (int)TailorJobStatus.Completed);
            await using var reader = await urlCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var job = Deserialize(reader.GetString(0));
                if (job.Input.ClientInstanceId.Equals(
                        normalizedClientInstanceId,
                        StringComparison.OrdinalIgnoreCase) &&
                    (normalizedLegalName.Length == 0 ||
                     (!string.IsNullOrWhiteSpace(job.Input.LegalName) &&
                      TailorJobIdentity.NormalizeComponent(job.Input.LegalName)
                          .Equals(normalizedLegalName, StringComparison.Ordinal))) &&
                    NormalizeRecoveryUrl(job.Input.JobUrl)
                    .Equals(expectedUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return job;
                }
            }
        }

        if (normalizedIdentity is null)
        {
            return null;
        }

        await using var identityCommand = connection.CreateCommand();
        identityCommand.CommandText =
            """
            SELECT state_json
            FROM tailor_jobs
            WHERE status = $completed AND identity_key = $identity
            ORDER BY updated_utc DESC, created_utc DESC, id DESC
            LIMIT 1;
            """;
        identityCommand.Parameters.AddWithValue("$completed", (int)TailorJobStatus.Completed);
        identityCommand.Parameters.AddWithValue("$identity", normalizedIdentity);
        var state = await identityCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return state is string json ? Deserialize(json) : null;
    }

    public async Task<IReadOnlyList<TailorJob>> ListAsync(
        TailorJobQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Offset < 0 || query.Limit is < 1 or > 100_000)
        {
            throw new ArgumentOutOfRangeException(nameof(query));
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var statuses = query.Statuses?.Distinct().ToArray() ?? [];
        var where = string.Empty;
        if (statuses.Length > 0)
        {
            var names = new List<string>(statuses.Length);
            for (var index = 0; index < statuses.Length; index++)
            {
                var name = $"$status{index}";
                names.Add(name);
                command.Parameters.AddWithValue(name, (int)statuses[index]);
            }

            where = $"WHERE status IN ({string.Join(", ", names)})";
        }

        command.CommandText =
            $"SELECT state_json FROM tailor_jobs {where} " +
            $"ORDER BY updated_utc {(query.NewestFirst ? "DESC" : "ASC")}, " +
            $"created_utc {(query.NewestFirst ? "DESC" : "ASC")}, " +
            $"id {(query.NewestFirst ? "DESC" : "ASC")} " +
            "LIMIT $limit OFFSET $offset;";
        command.Parameters.AddWithValue("$limit", query.Limit);
        command.Parameters.AddWithValue("$offset", query.Offset);
        return await ReadJobsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TailorJob>> SearchAsync(
        TailorJobSearchQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(query));
        }

        var fields = new[]
        {
            (Value: query.JobDescription, JsonPath: "$.input.jobDescription", Prefix: "jd"),
            (Value: query.Company, JsonPath: "$.input.company", Prefix: "company"),
            (Value: query.Title, JsonPath: "$.input.title", Prefix: "title")
        };
        if (fields.All(field => string.IsNullOrWhiteSpace(field.Value)))
        {
            return [];
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var predicates = new List<string>();
        foreach (var field in fields)
        {
            var terms = field.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < terms.Length; index++)
            {
                var parameterName = $"${field.Prefix}{index}";
                predicates.Add(
                    $"instr(lower(COALESCE(json_extract(state_json, '{field.JsonPath}'), '')), {parameterName}) > 0");
                command.Parameters.AddWithValue(parameterName, terms[index].ToLowerInvariant());
            }
        }

        command.CommandText =
            $"""
            SELECT state_json
            FROM tailor_jobs
            WHERE {string.Join(" AND ", predicates)}
            ORDER BY updated_utc DESC, created_utc DESC, id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", query.Limit);
        return await ReadJobsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeRecoveryUrl(Uri value)
    {
        var builder = new UriBuilder(value) { Fragment = string.Empty };
        if (builder.Path.Length > 1)
        {
            builder.Path = builder.Path.TrimEnd('/');
        }

        return builder.Uri.AbsoluteUri;
    }

    public async Task<IReadOnlyDictionary<TailorJobStatus, int>> CountByStatusAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT status, COUNT(*)
            FROM tailor_jobs
            GROUP BY status;
            """;

        var counts = new Dictionary<TailorJobStatus, int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[(TailorJobStatus)reader.GetInt32(0)] = checked((int)reader.GetInt64(1));
        }

        return counts;
    }

    public async Task<int> DeleteTerminalAsync(
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        var ids = jobIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return 0;
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var names = new string[ids.Length];
            for (var index = 0; index < ids.Length; index++)
            {
                names[index] = $"$id{index}";
                command.Parameters.AddWithValue(names[index], ids[index].ToString("D"));
            }

            command.CommandText =
                $"""
                DELETE FROM tailor_submissions
                WHERE job_id IN (
                    SELECT id
                    FROM tailor_jobs
                    WHERE id IN ({string.Join(", ", names)})
                      AND status IN ($completed, $failed, $cancelled)
                );
                """;
            command.Parameters.AddWithValue("$completed", (int)TailorJobStatus.Completed);
            command.Parameters.AddWithValue("$failed", (int)TailorJobStatus.Failed);
            command.Parameters.AddWithValue("$cancelled", (int)TailorJobStatus.Cancelled);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            command.CommandText =
                $"""
                DELETE FROM tailor_jobs
                WHERE id IN ({string.Join(", ", names)})
                  AND status IN ($completed, $failed, $cancelled);
                """;
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            transaction.Commit();
            return deleted;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _initializationLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static void AddJobParameters(SqliteCommand command, TailorJob job)
    {
        command.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        command.Parameters.AddWithValue("$key", job.IdempotencyKey);
        command.Parameters.AddWithValue("$status", (int)job.Status);
        command.Parameters.AddWithValue("$version", job.Version);
        command.Parameters.AddWithValue(
            "$next",
            job.NextAttemptAtUtc is { } next ? FormatDate(next) : DBNull.Value);
        command.Parameters.AddWithValue("$created", FormatDate(job.CreatedAtUtc));
        command.Parameters.AddWithValue("$updated", FormatDate(job.UpdatedAtUtc));
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(job.CaptureState(), JsonOptions));
    }

    private static void AddIdentityParameters(SqliteCommand command, TailorJob job)
    {
        command.Parameters.AddWithValue("$identity", job.IdentityKey);
        command.Parameters.AddWithValue("$request", job.CurrentRequestId.ToString("D"));
        command.Parameters.AddWithValue("$revision", job.SubmissionRevision);
    }

    private static async Task UpdateMigratedJobAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TailorJob job,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE tailor_jobs
            SET idempotency_key = $key,
                state_json = $state,
                identity_key = $identity,
                current_request_id = $request,
                submission_revision = $revision
            WHERE id = $id;
            """;
        AddJobParameters(update, job);
        AddIdentityParameters(update, job);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertSubmissionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid requestId,
        string idempotencyKey,
        Guid jobId,
        long revision,
        string payloadHash,
        bool isCurrent,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO tailor_submissions (
                request_id, idempotency_key, job_id, revision,
                payload_hash, is_current, created_utc)
            VALUES (
                $request, $key, $job, $revision,
                $hash, $current, $created);
            """;
        insert.Parameters.AddWithValue("$request", requestId.ToString("D"));
        insert.Parameters.AddWithValue("$key", idempotencyKey.Trim());
        insert.Parameters.AddWithValue("$job", jobId.ToString("D"));
        insert.Parameters.AddWithValue("$revision", revision);
        insert.Parameters.AddWithValue("$hash", payloadHash);
        insert.Parameters.AddWithValue("$current", isCurrent ? 1 : 0);
        insert.Parameters.AddWithValue("$created", FormatDate(createdAtUtc));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string PayloadHash(
        TailorJobInput input,
        ResumeDocument? providedResume = null)
    {
        var values = new List<string>
        {
            input.JobUrl.AbsoluteUri,
            input.Company,
            input.Title,
            input.JobDescription
        };
        if (!string.IsNullOrWhiteSpace(input.ClientInstanceId))
        {
            values.Add(input.ClientInstanceId);
        }
        if (providedResume is not null)
        {
            values.Add(JsonSerializer.Serialize(providedResume, JsonOptions));
        }

        var payload = string.Join("\u001F", values);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }

    private static async Task<IReadOnlyList<TailorJob>> ReadJobsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var jobs = new List<TailorJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(Deserialize(reader.GetString(0)));
        }

        return jobs;
    }

    private static TailorJob Deserialize(string json)
    {
        var state = JsonSerializer.Deserialize<TailorJobState>(json, JsonOptions)
            ?? throw new InvalidDataException("A persisted tailor job has no state.");
        return TailorJob.Restore(state);
    }

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
