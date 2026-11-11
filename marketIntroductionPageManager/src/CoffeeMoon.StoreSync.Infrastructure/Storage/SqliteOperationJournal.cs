using System.Globalization;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>
/// SQLite-backed operation journal.
///
/// Every statement is parameterized; identifiers and values are never concatenated into SQL.
/// The journal is the durability boundary for idempotency, so writes commit before the
/// corresponding network call is made rather than after it.
/// </summary>
public sealed class SqliteOperationJournal : IOperationJournal, IDisposable
{
    private const string TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffzzz";

    private readonly string _connectionString;
    private readonly ILogger<SqliteOperationJournal> _logger;
    private readonly Lock _gate = new();
    private bool _initialized;

    /// <summary>Initializes the journal against a connection string.</summary>
    public SqliteOperationJournal(AppPaths paths, ILogger<SqliteOperationJournal> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);

        paths.EnsureDirectories();
        _connectionString = paths.DatabaseConnectionString;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public void Initialize()
    {
        lock (_gate)
        {
            if (_initialized)
            {
                return;
            }

            using SqliteConnection connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;

                CREATE TABLE IF NOT EXISTS operations (
                    id               INTEGER PRIMARY KEY AUTOINCREMENT,
                    page_id          TEXT    NOT NULL,
                    product_name     TEXT    NOT NULL DEFAULT '',
                    origin_product_no TEXT,
                    copy_hash        TEXT    NOT NULL,
                    state            TEXT    NOT NULL,
                    attempt          INTEGER NOT NULL DEFAULT 1,
                    was_dry_run      INTEGER NOT NULL DEFAULT 0,
                    outcome_kind     TEXT,
                    error_code       TEXT    NOT NULL DEFAULT 'None',
                    error_message    TEXT,
                    backup_path      TEXT,
                    expected_detail_hash TEXT,
                    created_at       TEXT    NOT NULL,
                    updated_at       TEXT    NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_operations_page ON operations (page_id, id DESC);
                CREATE INDEX IF NOT EXISTS ix_operations_state ON operations (state);
                CREATE INDEX IF NOT EXISTS ix_operations_created ON operations (created_at);
                """;

            command.ExecuteNonQuery();
            _initialized = true;

            _logger.LogInformation("작업 기록 데이터베이스를 준비했습니다.");
        }
    }

    /// <inheritdoc />
    public OperationRecord BeginOperation(
        string pageId,
        string productName,
        string? originProductNo,
        string copyHash,
        bool dryRun,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(copyHash);

        Initialize();

        lock (_gate)
        {
            using SqliteConnection connection = OpenConnection();
            using SqliteTransaction transaction = connection.BeginTransaction();

            // Reuse an unfinished operation for the same page and copy so a restart mid-flight
            // continues the existing operation instead of creating a duplicate.
            OperationRecord? existing = FindUnfinished(connection, transaction, pageId, copyHash);
            if (existing is not null)
            {
                transaction.Commit();
                return existing;
            }

            int attempt = CountAttempts(connection, transaction, pageId, copyHash) + 1;

            using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO operations
                    (page_id, product_name, origin_product_no, copy_hash, state, attempt,
                     was_dry_run, error_code, created_at, updated_at)
                VALUES
                    ($pageId, $productName, $originProductNo, $copyHash, $state, $attempt,
                     $wasDryRun, 'None', $createdAt, $updatedAt)
                RETURNING id;
                """;

            insert.Parameters.AddWithValue("$pageId", pageId);
            insert.Parameters.AddWithValue("$productName", productName ?? string.Empty);
            insert.Parameters.AddWithValue("$originProductNo", (object?)originProductNo ?? DBNull.Value);
            insert.Parameters.AddWithValue("$copyHash", copyHash);
            insert.Parameters.AddWithValue("$state", OperationState.Claimed.ToString());
            insert.Parameters.AddWithValue("$attempt", attempt);
            insert.Parameters.AddWithValue("$wasDryRun", dryRun ? 1 : 0);
            insert.Parameters.AddWithValue("$createdAt", FormatTimestamp(now));
            insert.Parameters.AddWithValue("$updatedAt", FormatTimestamp(now));

            long id = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
            transaction.Commit();

            return new OperationRecord
            {
                Id = id,
                PageId = pageId,
                ProductName = productName ?? string.Empty,
                OriginProductNo = originProductNo,
                CopyHash = copyHash,
                State = OperationState.Claimed,
                Attempt = attempt,
                WasDryRun = dryRun,
                ErrorCode = SyncErrorCode.None,
                CreatedAt = now,
                UpdatedAt = now,
            };
        }
    }

    /// <inheritdoc />
    public void MarkPutSent(long operationId, string originProductNo, string expectedDetailHash, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originProductNo);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDetailHash);

        ExecuteUpdate(
            """
            UPDATE operations
               SET state = $state,
                   origin_product_no = $originProductNo,
                   expected_detail_hash = $expectedDetailHash,
                   updated_at = $updatedAt
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$state", OperationState.PutSent.ToString());
                command.Parameters.AddWithValue("$originProductNo", originProductNo);
                command.Parameters.AddWithValue("$expectedDetailHash", expectedDetailHash);
                command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(now));
                command.Parameters.AddWithValue("$id", operationId);
            });
    }

    /// <inheritdoc />
    public void MarkVerified(long operationId, DateTimeOffset now) =>
        ExecuteUpdate(
            "UPDATE operations SET state = $state, updated_at = $updatedAt WHERE id = $id;",
            command =>
            {
                command.Parameters.AddWithValue("$state", OperationState.Verified.ToString());
                command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(now));
                command.Parameters.AddWithValue("$id", operationId);
            });

    /// <inheritdoc />
    public void RecordBackup(long operationId, string backupPath, DateTimeOffset now) =>
        ExecuteUpdate(
            "UPDATE operations SET backup_path = $backupPath, updated_at = $updatedAt WHERE id = $id;",
            command =>
            {
                command.Parameters.AddWithValue("$backupPath", backupPath ?? string.Empty);
                command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(now));
                command.Parameters.AddWithValue("$id", operationId);
            });

    /// <inheritdoc />
    public void Complete(long operationId, PublishOutcomeKind outcome, DateTimeOffset now) =>
        ExecuteUpdate(
            """
            UPDATE operations
               SET state = $state,
                   outcome_kind = $outcome,
                   error_code = 'None',
                   error_message = NULL,
                   updated_at = $updatedAt
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$state", OperationState.Completed.ToString());
                command.Parameters.AddWithValue("$outcome", outcome.ToString());
                command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(now));
                command.Parameters.AddWithValue("$id", operationId);
            });

    /// <inheritdoc />
    public void Fail(long operationId, SyncErrorCode errorCode, string errorMessage, DateTimeOffset now) =>
        ExecuteUpdate(
            """
            UPDATE operations
               SET state = $state,
                   outcome_kind = $outcome,
                   error_code = $errorCode,
                   error_message = $errorMessage,
                   updated_at = $updatedAt
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$state", OperationState.Failed.ToString());
                command.Parameters.AddWithValue("$outcome", PublishOutcomeKind.Failed.ToString());
                command.Parameters.AddWithValue("$errorCode", errorCode.ToString());
                command.Parameters.AddWithValue("$errorMessage", (object?)errorMessage ?? DBNull.Value);
                command.Parameters.AddWithValue("$updatedAt", FormatTimestamp(now));
                command.Parameters.AddWithValue("$id", operationId);
            });

    /// <inheritdoc />
    public string? GetLastPublishedHash(string pageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pageId);
        Initialize();

        lock (_gate)
        {
            using SqliteConnection connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();

            // Only a completed, non-dry-run publish counts as "live in the store".
            command.CommandText = """
                SELECT copy_hash
                  FROM operations
                 WHERE page_id = $pageId
                   AND state = $state
                   AND was_dry_run = 0
                   AND outcome_kind IN ($published, $skipped)
                 ORDER BY id DESC
                 LIMIT 1;
                """;

            command.Parameters.AddWithValue("$pageId", pageId);
            command.Parameters.AddWithValue("$state", OperationState.Completed.ToString());
            command.Parameters.AddWithValue("$published", PublishOutcomeKind.Published.ToString());
            command.Parameters.AddWithValue("$skipped", PublishOutcomeKind.SkippedUnchanged.ToString());

            return command.ExecuteScalar() as string;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<OperationRecord> GetUnfinishedOperations()
    {
        Initialize();

        lock (_gate)
        {
            using SqliteConnection connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, page_id, product_name, origin_product_no, copy_hash, state, attempt,
                       was_dry_run, outcome_kind, error_code, error_message, backup_path,
                       expected_detail_hash, created_at, updated_at
                  FROM operations
                 WHERE state IN ($claimed, $putSent, $verified)
                 ORDER BY id ASC;
                """;

            command.Parameters.AddWithValue("$claimed", OperationState.Claimed.ToString());
            command.Parameters.AddWithValue("$putSent", OperationState.PutSent.ToString());
            command.Parameters.AddWithValue("$verified", OperationState.Verified.ToString());

            return ReadRecords(command);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<OperationRecord> GetHistory(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        Initialize();

        lock (_gate)
        {
            using SqliteConnection connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, page_id, product_name, origin_product_no, copy_hash, state, attempt,
                       was_dry_run, outcome_kind, error_code, error_message, backup_path,
                       expected_detail_hash, created_at, updated_at
                  FROM operations
                 ORDER BY id DESC
                 LIMIT $limit;
                """;

            command.Parameters.AddWithValue("$limit", limit);
            return ReadRecords(command);
        }
    }

    /// <inheritdoc />
    public int PruneHistory(DateTimeOffset olderThan)
    {
        Initialize();

        lock (_gate)
        {
            using SqliteConnection connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();

            // Unfinished operations are never pruned: they still need recovery.
            command.CommandText = """
                DELETE FROM operations
                 WHERE created_at < $cutoff
                   AND state IN ($completed, $failed);
                """;

            command.Parameters.AddWithValue("$cutoff", FormatTimestamp(olderThan));
            command.Parameters.AddWithValue("$completed", OperationState.Completed.ToString());
            command.Parameters.AddWithValue("$failed", OperationState.Failed.ToString());

            return command.ExecuteNonQuery();
        }
    }

    /// <inheritdoc />
    public void Dispose() => SqliteConnection.ClearPool(new SqliteConnection(_connectionString));

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private void ExecuteUpdate(string sql, Action<SqliteCommand> bind)
    {
        Initialize();

        lock (_gate)
        {
            using SqliteConnection connection = OpenConnection();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            bind(command);
            command.ExecuteNonQuery();
        }
    }

    private static OperationRecord? FindUnfinished(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string pageId,
        string copyHash)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, page_id, product_name, origin_product_no, copy_hash, state, attempt,
                   was_dry_run, outcome_kind, error_code, error_message, backup_path,
                   expected_detail_hash, created_at, updated_at
              FROM operations
             WHERE page_id = $pageId
               AND copy_hash = $copyHash
               AND state IN ($claimed, $putSent, $verified)
             ORDER BY id DESC
             LIMIT 1;
            """;

        command.Parameters.AddWithValue("$pageId", pageId);
        command.Parameters.AddWithValue("$copyHash", copyHash);
        command.Parameters.AddWithValue("$claimed", OperationState.Claimed.ToString());
        command.Parameters.AddWithValue("$putSent", OperationState.PutSent.ToString());
        command.Parameters.AddWithValue("$verified", OperationState.Verified.ToString());

        List<OperationRecord> records = ReadRecords(command);
        return records.Count > 0 ? records[0] : null;
    }

    private static int CountAttempts(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string pageId,
        string copyHash)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM operations WHERE page_id = $pageId AND copy_hash = $copyHash;
            """;

        command.Parameters.AddWithValue("$pageId", pageId);
        command.Parameters.AddWithValue("$copyHash", copyHash);

        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static List<OperationRecord> ReadRecords(SqliteCommand command)
    {
        var records = new List<OperationRecord>();
        using SqliteDataReader reader = command.ExecuteReader();

        while (reader.Read())
        {
            records.Add(new OperationRecord
            {
                Id = reader.GetInt64(0),
                PageId = reader.GetString(1),
                ProductName = reader.GetString(2),
                OriginProductNo = reader.IsDBNull(3) ? null : reader.GetString(3),
                CopyHash = reader.GetString(4),
                State = ParseEnum(reader.GetString(5), OperationState.Claimed),
                Attempt = reader.GetInt32(6),
                WasDryRun = reader.GetInt32(7) != 0,
                OutcomeKind = reader.IsDBNull(8)
                    ? null
                    : ParseEnum(reader.GetString(8), PublishOutcomeKind.Failed),
                ErrorCode = ParseEnum(reader.GetString(9), SyncErrorCode.None),
                ErrorMessage = reader.IsDBNull(10) ? null : reader.GetString(10),
                BackupPath = reader.IsDBNull(11) ? null : reader.GetString(11),
                ExpectedDetailHash = reader.IsDBNull(12) ? null : reader.GetString(12),
                CreatedAt = ParseTimestamp(reader.GetString(13)),
                UpdatedAt = ParseTimestamp(reader.GetString(14)),
            });
        }

        return records;
    }

    private static TEnum ParseEnum<TEnum>(string value, TEnum fallback) where TEnum : struct, Enum =>
        Enum.TryParse(value, ignoreCase: true, out TEnum parsed) ? parsed : fallback;

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}
