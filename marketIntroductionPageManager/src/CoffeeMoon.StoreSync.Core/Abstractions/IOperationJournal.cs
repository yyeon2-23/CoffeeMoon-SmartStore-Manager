using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Sync;

namespace CoffeeMoon.StoreSync.Core.Abstractions;

/// <summary>Lifecycle state of a journalled publish operation.</summary>
public enum OperationState
{
    /// <summary>The Notion row has been claimed but nothing has been sent to Naver.</summary>
    Claimed,

    /// <summary>
    /// The update request has been handed to Naver but no response has been recorded.
    /// A process that restarts in this state must verify by reading the product back, never by
    /// sending the update again: the first request may well have succeeded.
    /// </summary>
    PutSent,

    /// <summary>The post-update read confirmed the change.</summary>
    Verified,

    /// <summary>The operation finished and Notion has been updated.</summary>
    Completed,

    /// <summary>The operation failed and Notion has been updated.</summary>
    Failed,
}

/// <summary>One row of the local operation journal.</summary>
public sealed record OperationRecord
{
    /// <summary>Journal row id.</summary>
    public long Id { get; init; }

    /// <summary>Notion page id.</summary>
    public required string PageId { get; init; }

    /// <summary>Product name captured for the history view.</summary>
    public string ProductName { get; init; } = string.Empty;

    /// <summary>Resolved origin product number, when known.</summary>
    public string? OriginProductNo { get; init; }

    /// <summary>Hash of the normalized copy this operation is publishing.</summary>
    public required string CopyHash { get; init; }

    /// <summary>Current state.</summary>
    public OperationState State { get; init; }

    /// <summary>1-based attempt counter for this page and hash.</summary>
    public int Attempt { get; init; }

    /// <summary>True when the operation ran without sending anything to Naver.</summary>
    public bool WasDryRun { get; init; }

    /// <summary>Outcome once the operation finished.</summary>
    public PublishOutcomeKind? OutcomeKind { get; init; }

    /// <summary>Error classification when the operation failed.</summary>
    public SyncErrorCode ErrorCode { get; init; }

    /// <summary>Error text as written to Notion.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Path of the pre-update backup, when one was written.</summary>
    public string? BackupPath { get; init; }

    /// <summary>
    /// SHA-256 of the exact detail content that was sent to Naver.
    /// Recorded before the request goes out so a process that dies mid-flight can confirm the
    /// outcome by reading the product back, instead of sending the update a second time.
    /// </summary>
    public string? ExpectedDetailHash { get; init; }

    /// <summary>When the operation was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the operation last changed state.</summary>
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Durable record of what has been attempted and published.
/// The journal is what makes the pipeline safe across restarts: it holds the last published hash
/// for idempotency and remembers operations that were interrupted mid-flight.
/// </summary>
public interface IOperationJournal
{
    /// <summary>Creates the database and schema when missing.</summary>
    void Initialize();

    /// <summary>Starts a new operation, or returns the existing unfinished one for the same page.</summary>
    OperationRecord BeginOperation(
        string pageId,
        string productName,
        string? originProductNo,
        string copyHash,
        bool dryRun,
        DateTimeOffset now);

    /// <summary>
    /// Records that the update request is about to be sent, along with the hash of the exact
    /// detail content being sent. Must be durable before the request leaves the process.
    /// </summary>
    void MarkPutSent(long operationId, string originProductNo, string expectedDetailHash, DateTimeOffset now);

    /// <summary>Records that the post-update read confirmed the change.</summary>
    void MarkVerified(long operationId, DateTimeOffset now);

    /// <summary>Records the pre-update backup path.</summary>
    void RecordBackup(long operationId, string backupPath, DateTimeOffset now);

    /// <summary>Completes an operation.</summary>
    void Complete(long operationId, PublishOutcomeKind outcome, DateTimeOffset now);

    /// <summary>Fails an operation.</summary>
    void Fail(long operationId, SyncErrorCode errorCode, string errorMessage, DateTimeOffset now);

    /// <summary>
    /// Hash of the copy most recently published successfully for a page. Used to skip republishing
    /// identical copy even when the Notion hash property is not mapped.
    /// </summary>
    string? GetLastPublishedHash(string pageId);

    /// <summary>Operations that were interrupted before reaching a terminal state.</summary>
    IReadOnlyList<OperationRecord> GetUnfinishedOperations();

    /// <summary>Most recent operations, newest first.</summary>
    IReadOnlyList<OperationRecord> GetHistory(int limit);

    /// <summary>Deletes journal rows older than the given cut-off, returning how many went.</summary>
    int PruneHistory(DateTimeOffset olderThan);
}
