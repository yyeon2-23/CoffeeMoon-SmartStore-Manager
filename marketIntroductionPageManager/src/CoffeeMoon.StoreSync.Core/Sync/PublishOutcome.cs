using CoffeeMoon.StoreSync.Core.Diffing;
using CoffeeMoon.StoreSync.Core.Errors;

namespace CoffeeMoon.StoreSync.Core.Sync;

/// <summary>What happened to one queued item.</summary>
public enum PublishOutcomeKind
{
    /// <summary>Published to Naver and confirmed by a follow-up read.</summary>
    Published,

    /// <summary>The copy was already live; nothing was sent.</summary>
    SkippedUnchanged,

    /// <summary>Everything ran except the PUT because dry-run is enabled.</summary>
    DryRun,

    /// <summary>Publishing failed.</summary>
    Failed,
}

/// <summary>Result of processing one queued item.</summary>
public sealed record PublishOutcome
{
    /// <summary>Item that was processed.</summary>
    public required PublishQueueItem Item { get; init; }

    /// <summary>Outcome classification.</summary>
    public required PublishOutcomeKind Kind { get; init; }

    /// <summary>Resolved origin product number, when resolution succeeded.</summary>
    public string? OriginProductNo { get; init; }

    /// <summary>Hash of the normalized copy considered for publishing.</summary>
    public string? CopyHash { get; init; }

    /// <summary>Path of the pre-update backup file, when one was written.</summary>
    public string? BackupPath { get; init; }

    /// <summary>Error classification when <see cref="Kind"/> is <see cref="PublishOutcomeKind.Failed"/>.</summary>
    public SyncErrorCode ErrorCode { get; init; }

    /// <summary>Message written to the Notion error property.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Structural differences between the current and proposed payloads.</summary>
    public IReadOnlyList<JsonDifference> Differences { get; init; } = [];

    /// <summary>Detail content that was, or would have been, published.</summary>
    public string? ProposedDetailContent { get; init; }

    /// <summary>Rendered copy fragment placed inside the managed region.</summary>
    public string? RenderedCopyHtml { get; init; }

    /// <summary>When processing finished.</summary>
    public DateTimeOffset CompletedAt { get; init; }

    /// <summary>True when Notion should be marked complete.</summary>
    public bool IsSuccess => Kind is PublishOutcomeKind.Published or PublishOutcomeKind.SkippedUnchanged;

    /// <summary>Korean one-line summary for the history list and tray notifications.</summary>
    public string ToKoreanSummary() => Kind switch
    {
        PublishOutcomeKind.Published => $"'{Item.DisplayName}' 상세페이지를 반영했습니다.",
        PublishOutcomeKind.SkippedUnchanged => $"'{Item.DisplayName}' 원고가 이미 반영된 내용과 같아 건너뛰었습니다.",
        PublishOutcomeKind.DryRun => $"'{Item.DisplayName}' 시험 실행을 완료했습니다. 실제 반영은 하지 않았습니다.",
        _ => $"'{Item.DisplayName}' 반영에 실패했습니다. {ErrorMessage}",
    };
}
