using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Diffing;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Hashing;
using CoffeeMoon.StoreSync.Core.Html;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Naver;
using CoffeeMoon.StoreSync.Core.Notion;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Core.Sync;

/// <summary>Result of one polling cycle.</summary>
/// <param name="QueueLength">Rows Notion reported as eligible.</param>
/// <param name="Outcomes">Outcome for each item actually processed.</param>
/// <param name="HaltedByIpError">True when an unregistered IP stopped the cycle.</param>
/// <param name="SchemaReport">Schema validation result for the cycle.</param>
public readonly record struct SyncCycleResult(
    int QueueLength,
    IReadOnlyList<PublishOutcome> Outcomes,
    bool HaltedByIpError,
    SchemaValidationReport? SchemaReport);

/// <summary>
/// Drives the publish pipeline for one item at a time.
///
/// The ordering of steps here is the safety design, not an implementation detail:
/// read the live product, back it up, build the proposed payload from that same read, prove by
/// deep diff that nothing but the approved field changed, record the intent durably, send, then
/// read back and confirm before telling Notion it succeeded.
/// </summary>
public sealed class SyncOrchestrator
{
    private readonly INotionClient _notion;
    private readonly INaverCommerceClient _naver;
    private readonly IOperationJournal _journal;
    private readonly IBackupStore _backups;
    private readonly ITemplateStore _templates;
    private readonly ISettingsStore _settingsStore;
    private readonly IClock _clock;
    private readonly ILogger<SyncOrchestrator> _logger;
    private readonly IDetailImageStore? _images;

    /// <summary>Initializes the orchestrator.</summary>
    public SyncOrchestrator(
        INotionClient notion,
        INaverCommerceClient naver,
        IOperationJournal journal,
        IBackupStore backups,
        ITemplateStore templates,
        ISettingsStore settingsStore,
        IClock clock,
        ILogger<SyncOrchestrator> logger,
        IDetailImageStore? images = null)
    {
        _notion = notion ?? throw new ArgumentNullException(nameof(notion));
        _naver = naver ?? throw new ArgumentNullException(nameof(naver));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _backups = backups ?? throw new ArgumentNullException(nameof(backups));
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _images = images;
    }

    /// <summary>Raised whenever an item finishes, so the UI can refresh without polling.</summary>
    public event EventHandler<PublishOutcome>? ItemProcessed;

    /// <summary>Raised when publishing is halted because the caller IP is not registered.</summary>
    public event EventHandler<string>? PublishingHalted;

    /// <summary>
    /// Runs one polling cycle: validate the schema, recover interrupted work, then process the
    /// queue one item at a time.
    /// </summary>
    public async Task<SyncCycleResult> RunCycleAsync(CancellationToken cancellationToken)
    {
        AppSettings settings = _settingsStore.Load();

        if (string.IsNullOrWhiteSpace(settings.NotionDataSourceId))
        {
            throw new StoreSyncException(SyncErrorCode.ConfigurationMissing,
                detail: "Notion 데이터 소스가 설정되지 않았습니다.");
        }

        if (settings.PublishingHaltedByIpError)
        {
            _logger.LogWarning("허용 IP 오류로 반영이 중단된 상태입니다. 연결 테스트를 먼저 실행해 주세요.");
            return new SyncCycleResult(0, [], true, null);
        }

        NotionSchema schema = await _notion.GetSchemaAsync(settings.NotionDataSourceId, cancellationToken)
            .ConfigureAwait(false);

        SchemaValidationReport report = NotionSchemaValidator.Validate(schema, settings.PropertyMapping);
        if (!report.CanPublish)
        {
            _logger.LogError("Notion 속성 구성 문제로 반영을 진행할 수 없습니다. {Summary}", report.ToKoreanSummary());
            throw new StoreSyncException(SyncErrorCode.NotionSchemaInvalid,
                detail: report.ToKoreanSummary());
        }

        await RecoverInterruptedOperationsAsync(schema, settings, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<PublishQueueItem> queue = await _notion
            .GetQueueAsync(schema, settings.PropertyMapping, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation("반영 대기 항목 {Count}개를 확인했습니다.", queue.Count);

        var outcomes = new List<PublishOutcome>();
        bool halted = false;

        foreach (PublishQueueItem item in queue)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Settings are re-read per item so a pause or dry-run toggle takes effect promptly.
            settings = _settingsStore.Load();
            if (settings.PublishingHaltedByIpError)
            {
                halted = true;
                break;
            }

            PublishOutcome outcome = await ProcessItemAsync(item, schema, settings, cancellationToken)
                .ConfigureAwait(false);

            outcomes.Add(outcome);
            ItemProcessed?.Invoke(this, outcome);

            if (outcome.ErrorCode == SyncErrorCode.IpNotAllowed)
            {
                // Stop immediately and leave the remaining rows untouched: every one of them
                // would fail the same way, and marking the whole queue failed is worse than
                // leaving it queued until the IP is registered.
                halted = true;
                HaltForIpError(settings);
                break;
            }
        }

        return new SyncCycleResult(queue.Count, outcomes, halted, report);
    }

    /// <summary>
    /// Processes one item end to end. Notion is always left in a terminal state for this row so a
    /// row can never be stuck showing "처리 중" after the method returns.
    /// </summary>
    public async Task<PublishOutcome> ProcessItemAsync(
        PublishQueueItem item,
        NotionSchema schema,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(settings);

        NotionPropertyMapping mapping = settings.PropertyMapping;

        // Reject empty copy before claiming the row: there is nothing to publish and the
        // operator needs to see why.
        string normalizedCopy = ContentHasher.Normalize(item.CopyText);
        if (normalizedCopy.Length == 0)
        {
            return await FailAsync(item, schema, mapping, null,
                new StoreSyncException(SyncErrorCode.EmptyCopy), null, cancellationToken)
                .ConfigureAwait(false);
        }

        // Image lines are checked before the row is claimed: a missing or unsafe file fails the
        // row without reading or touching the product.
        CopyImagePlan imagePlan;
        try
        {
            imagePlan = CopyImageResolver.Prepare(item.CopyText, _images);
        }
        catch (StoreSyncException exception)
        {
            return await FailAsync(item, schema, mapping, null, exception, null, cancellationToken)
                .ConfigureAwait(false);
        }

        string copyHash = ContentHasher.ComputeSha256(imagePlan.ToHashInput(normalizedCopy));

        // Idempotency: the Notion hash property is authoritative when present, and the local
        // journal covers the case where the operator has not mapped that property.
        string? lastHash = string.IsNullOrWhiteSpace(item.PublishedHash)
            ? _journal.GetLastPublishedHash(item.PageId)
            : item.PublishedHash;

        if (ContentHasher.HashesEqual(lastHash, copyHash))
        {
            _logger.LogInformation(
                "'{Product}' 원고가 이미 반영된 내용과 같아 건너뜁니다.", item.DisplayName);

            await WriteSuccessAsync(item, schema, mapping, copyHash, cancellationToken).ConfigureAwait(false);

            return new PublishOutcome
            {
                Item = item,
                Kind = PublishOutcomeKind.SkippedUnchanged,
                CopyHash = copyHash,
                CompletedAt = _clock.UtcNow,
            };
        }

        // A dry run that already ran for this exact copy is skipped silently, otherwise every
        // poll would re-notify the operator about the same unchanged row.
        if (settings.DryRunEnabled && HasCompletedDryRun(item.PageId, copyHash))
        {
            _logger.LogDebug("'{Product}' 시험 실행을 이미 완료했습니다.", item.DisplayName);
            return new PublishOutcome
            {
                Item = item,
                Kind = PublishOutcomeKind.DryRun,
                CopyHash = copyHash,
                CompletedAt = _clock.UtcNow,
            };
        }

        OperationRecord? operation = null;
        try
        {
            await ClaimAsync(item, schema, mapping, cancellationToken).ConfigureAwait(false);

            ProductNumber originProductNo = await ResolveOriginProductNoAsync(item, cancellationToken)
                .ConfigureAwait(false);

            operation = _journal.BeginOperation(
                item.PageId, item.ProductName, originProductNo.Value, copyHash,
                settings.DryRunEnabled, _clock.UtcNow);

            // Read the live product immediately before building the update, so the baseline the
            // diff is computed against is the state the store actually has right now.
            JsonObject readResponse = await _naver
                .GetOriginProductAsync(originProductNo, cancellationToken)
                .ConfigureAwait(false);

            string backupPath = _backups.Save(
                originProductNo.Value, readResponse.ToJsonString(), _clock.UtcNow);
            _journal.RecordBackup(operation.Id, backupPath, _clock.UtcNow);

            JsonObject baseline = OriginProductPayload.BuildUpdateRequest(readResponse);
            string? currentDetail = OriginProductPayload.ReadDetailContent(baseline);

            // Build the proposal with images that are already uploaded, and placeholders for the
            // rest. Every safety check runs on this version first, so nothing is uploaded for a
            // product whose template or guard would stop the publish anyway.
            Proposal proposal = BuildProposal(
                item, originProductNo.Value, settings, baseline, currentDetail,
                CopyImageResolver.MapWithoutUpload(imagePlan, _images));

            if (!settings.DryRunEnabled && CopyImageResolver.NeedsUpload(imagePlan, _images))
            {
                _logger.LogInformation(
                    "'{Product}' 상세페이지 이미지 {Count}장을 네이버에 올립니다.",
                    item.DisplayName, imagePlan.LocalFiles.Count);

                IReadOnlyDictionary<string, string> uploaded = await CopyImageResolver
                    .UploadAsync(imagePlan, _images!, _naver, cancellationToken)
                    .ConfigureAwait(false);

                proposal = BuildProposal(
                    item, originProductNo.Value, settings, baseline, currentDetail, uploaded);
            }

            string renderedCopy = proposal.RenderedCopy;
            string proposedDetail = proposal.ProposedDetail;
            JsonObject proposed = proposal.Proposed;
            DetailContentGuardResult guard = proposal.Guard;

            if (guard.IsNoOp)
            {
                _logger.LogInformation(
                    "'{Product}' 상세페이지가 이미 동일합니다. 반영하지 않고 완료로 표시합니다.", item.DisplayName);

                _journal.Complete(operation.Id, PublishOutcomeKind.SkippedUnchanged, _clock.UtcNow);
                await WriteSuccessAsync(item, schema, mapping, copyHash, cancellationToken).ConfigureAwait(false);

                return new PublishOutcome
                {
                    Item = item,
                    Kind = PublishOutcomeKind.SkippedUnchanged,
                    OriginProductNo = originProductNo.Value,
                    CopyHash = copyHash,
                    BackupPath = backupPath,
                    Differences = guard.Differences,
                    ProposedDetailContent = proposedDetail,
                    RenderedCopyHtml = renderedCopy,
                    CompletedAt = _clock.UtcNow,
                };
            }

            if (settings.DryRunEnabled)
            {
                _logger.LogInformation(
                    "시험 실행 모드입니다. '{Product}' 상품에 실제 반영은 하지 않았습니다.", item.DisplayName);

                _journal.Complete(operation.Id, PublishOutcomeKind.DryRun, _clock.UtcNow);
                await WriteDryRunNoticeAsync(item, schema, mapping, cancellationToken).ConfigureAwait(false);

                return new PublishOutcome
                {
                    Item = item,
                    Kind = PublishOutcomeKind.DryRun,
                    OriginProductNo = originProductNo.Value,
                    CopyHash = copyHash,
                    BackupPath = backupPath,
                    Differences = guard.Differences,
                    ProposedDetailContent = proposedDetail,
                    RenderedCopyHtml = renderedCopy,
                    CompletedAt = _clock.UtcNow,
                };
            }

            if (CopyImageResolver.IsPlaceholderUrl(proposedDetail))
            {
                // Unreachable unless the upload step regresses: a placeholder must never reach
                // the live page.
                throw new StoreSyncException(SyncErrorCode.DetailImageInvalid,
                    detail: "업로드되지 않은 이미지가 남아 있어 반영을 중단했습니다.");
            }

            // Record the intent durably *before* the request goes out. If the process dies
            // between here and the response, recovery reads the product back rather than
            // sending a second update.
            string expectedDetailHash = ContentHasher.ComputeSha256(proposedDetail);
            _journal.MarkPutSent(operation.Id, originProductNo.Value, expectedDetailHash, _clock.UtcNow);

            await _naver.UpdateOriginProductAsync(originProductNo, proposed, cancellationToken)
                .ConfigureAwait(false);

            JsonObject afterUpdate = await _naver
                .GetOriginProductAsync(originProductNo, cancellationToken)
                .ConfigureAwait(false);

            string? liveDetail = OriginProductPayload.ReadDetailContent(
                OriginProductPayload.BuildUpdateRequest(afterUpdate));

            DetailContentVerificationResult verification =
                DetailContentVerifier.Verify(liveDetail, proposedDetail, renderedCopy);

            if (!verification.IsVerified)
            {
                throw new StoreSyncException(SyncErrorCode.VerificationFailed,
                    detail: verification.KoreanMessage);
            }

            if (verification.MarkupWasRewritten)
            {
                _logger.LogInformation(
                    "'{Product}' 본문은 반영되었지만 네이버가 HTML 형식을 일부 변환했습니다.", item.DisplayName);
            }

            _journal.MarkVerified(operation.Id, _clock.UtcNow);
            _journal.Complete(operation.Id, PublishOutcomeKind.Published, _clock.UtcNow);

            await WriteSuccessAsync(item, schema, mapping, copyHash, cancellationToken).ConfigureAwait(false);

            _backups.Prune(originProductNo.Value, settings.MaxBackupsPerProduct);

            _logger.LogInformation("'{Product}' 상세페이지를 반영하고 확인했습니다.", item.DisplayName);

            return new PublishOutcome
            {
                Item = item,
                Kind = PublishOutcomeKind.Published,
                OriginProductNo = originProductNo.Value,
                CopyHash = copyHash,
                BackupPath = backupPath,
                Differences = guard.Differences,
                ProposedDetailContent = proposedDetail,
                RenderedCopyHtml = renderedCopy,
                CompletedAt = _clock.UtcNow,
            };
        }
        catch (StoreSyncException exception)
        {
            return await FailAsync(item, schema, mapping, operation, exception, null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var wrapped = new StoreSyncException(SyncErrorCode.UnknownError,
                detail: "예상하지 못한 오류가 발생했습니다.", innerException: exception);

            return await FailAsync(item, schema, mapping, operation, wrapped, exception, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private readonly record struct Proposal(
        string RenderedCopy,
        string ProposedDetail,
        JsonObject Proposed,
        DetailContentGuardResult Guard);

    /// <summary>
    /// Renders the copy with the given image URLs, composes the page and proves with the deep
    /// diff that only the detail content changes. Throws when any check fails.
    /// </summary>
    private Proposal BuildProposal(
        PublishQueueItem item,
        string originProductNo,
        AppSettings settings,
        JsonObject baseline,
        string? currentDetail,
        IReadOnlyDictionary<string, string> imageUrls)
    {
        string renderedCopy = PlainTextToHtmlRenderer.Render(item.CopyText, imageUrls);
        if (renderedCopy.Length == 0)
        {
            throw new StoreSyncException(SyncErrorCode.EmptyCopy);
        }

        IReadOnlyList<HtmlSafetyIssue> issues =
            HtmlSanitizer.FindUnsafeConstructs(renderedCopy, HtmlSanitizerPolicy.CopyRegion);

        if (issues.Count > 0)
        {
            // Unreachable unless the renderer regresses; failing loudly is better than
            // publishing markup the diff preview did not show.
            throw new StoreSyncException(SyncErrorCode.BadRequest,
                detail: "생성된 HTML에 허용되지 않는 요소가 있어 반영을 중단했습니다: "
                    + string.Join(", ", issues.Select(static issue => issue.Code)));
        }

        string proposedDetail = ComposeDetailContent(originProductNo, settings, currentDetail, renderedCopy);
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, proposedDetail);
        DetailContentGuardResult guard = DetailContentChangeGuard.Inspect(baseline, proposed);

        if (!guard.IsAllowed)
        {
            _logger.LogError(
                "상세페이지 외 항목이 변경될 수 있어 중단했습니다. 경로: {Paths}",
                guard.DescribeForbiddenChanges());

            throw new StoreSyncException(SyncErrorCode.ForbiddenFieldChange,
                detail: $"변경이 감지된 항목: {guard.DescribeForbiddenChanges()}");
        }

        return new Proposal(renderedCopy, proposedDetail, proposed, guard);
    }

    /// <summary>
    /// Builds the detail content to publish according to the product's configured mode.
    /// Managed region is the default and refuses to run when the preserved regions have changed;
    /// full replacement additionally requires a recorded explicit confirmation.
    /// </summary>
    private string ComposeDetailContent(
        string originProductNo,
        AppSettings settings,
        string? currentDetail,
        string renderedCopy)
    {
        DetailContentMode mode = settings.GetMode(originProductNo);

        if (mode == DetailContentMode.FullDetailContent)
        {
            if (!settings.IsFullReplacementConfirmed(originProductNo))
            {
                throw new StoreSyncException(SyncErrorCode.ConfigurationMissing,
                    detail: "전체 교체 모드는 상품별로 명시적인 확인이 필요합니다. 설정에서 확인 절차를 완료해 주세요.");
            }

            _logger.LogWarning(
                "상품 {OriginProductNo}는 전체 교체 모드입니다. 상세페이지 전체가 대체됩니다.", originProductNo);

            return renderedCopy;
        }

        ManagedRegionTemplate? regionTemplate = _templates.Load(originProductNo)
            ?? throw new StoreSyncException(SyncErrorCode.TemplateMissing);

        StaticRegionValidationResult validation =
            DetailContentComposer.ValidateStaticRegions(regionTemplate, currentDetail);

        if (!validation.IsValid)
        {
            SyncErrorCode code = validation.RequiresRebase
                ? SyncErrorCode.TemplateRebaseRequired
                : SyncErrorCode.TemplateMissing;

            throw new StoreSyncException(code, detail: validation.KoreanMessage);
        }

        return DetailContentComposer.Compose(regionTemplate, renderedCopy);
    }

    /// <summary>Resolves the origin product number from Notion, or through the channel endpoint.</summary>
    public async Task<ProductNumber> ResolveOriginProductNoAsync(
        PublishQueueItem item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.HasNoProductNumber)
        {
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid,
                detail: "원상품 번호와 채널 상품 번호가 모두 비어 있습니다.");
        }

        if (item.TryGetOriginProductNo(out ProductNumber origin, out string? originError))
        {
            return origin;
        }

        if (!string.IsNullOrWhiteSpace(item.OriginProductNoRaw))
        {
            // The property is filled in but unusable; do not silently fall back to the channel
            // number, because publishing to a different product than intended is unrecoverable.
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid, detail: originError);
        }

        if (!item.TryGetChannelProductNo(out ProductNumber channel, out string? channelError))
        {
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid, detail: channelError);
        }

        JsonObject channelResponse = await _naver
            .GetChannelProductAsync(channel, cancellationToken)
            .ConfigureAwait(false);

        if (!OriginProductPayload.TryResolveOriginProductNo(channelResponse, out ProductNumber resolved))
        {
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid,
                detail: $"채널 상품 번호 {channel.Value}에서 원상품 번호를 찾을 수 없습니다.");
        }

        _logger.LogInformation(
            "채널 상품 {ChannelProductNo}의 원상품 번호 {OriginProductNo}를 확인했습니다.",
            channel.Value, resolved.Value);

        return resolved;
    }

    /// <summary>
    /// Resolves operations that a previous run left unfinished.
    /// An operation that had already been sent is never sent again; it is confirmed by reading
    /// the product back, which is what prevents a duplicate update after a crash or power loss.
    /// </summary>
    public async Task RecoverInterruptedOperationsAsync(
        NotionSchema schema,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(settings);

        IReadOnlyList<OperationRecord> unfinished = _journal.GetUnfinishedOperations();
        if (unfinished.Count == 0)
        {
            return;
        }

        _logger.LogWarning("중단된 작업 {Count}건을 복구합니다.", unfinished.Count);
        NotionPropertyMapping mapping = settings.PropertyMapping;

        foreach (OperationRecord operation in unfinished)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                switch (operation.State)
                {
                    case OperationState.Claimed:
                        // Nothing was sent, so the row is simply returned to the queue.
                        await ResetToWaitingAsync(operation.PageId, schema, mapping, cancellationToken)
                            .ConfigureAwait(false);

                        _journal.Fail(operation.Id, SyncErrorCode.UnknownError,
                            "이전 실행이 중단되어 다시 대기 상태로 되돌렸습니다.", _clock.UtcNow);
                        break;

                    case OperationState.PutSent:
                        await RecoverSentOperationAsync(operation, schema, mapping, cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case OperationState.Verified:
                        // The update was confirmed; only the Notion write-back is missing.
                        _journal.Complete(operation.Id, PublishOutcomeKind.Published, _clock.UtcNow);
                        await WriteSuccessByPageIdAsync(operation.PageId, schema, mapping,
                            operation.CopyHash, cancellationToken).ConfigureAwait(false);
                        break;

                    default:
                        break;
                }
            }
            catch (StoreSyncException exception)
            {
                _logger.LogError(exception,
                    "중단된 작업 {OperationId} 복구에 실패했습니다.", operation.Id);

                _journal.Fail(operation.Id, exception.Code, exception.ToNotionErrorMessage(), _clock.UtcNow);
            }
        }
    }

    private async Task RecoverSentOperationAsync(
        OperationRecord operation,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(operation.OriginProductNo)
            || !ProductNumber.TryParse(operation.OriginProductNo, out ProductNumber originProductNo, out _))
        {
            _journal.Fail(operation.Id, SyncErrorCode.ProductNumberInvalid,
                "중단된 작업의 상품 번호를 확인할 수 없습니다.", _clock.UtcNow);
            return;
        }

        _logger.LogWarning(
            "상품 {OriginProductNo}에 대한 수정 요청이 전송된 뒤 중단되었습니다. "
            + "다시 전송하지 않고 현재 상태를 조회하여 확인합니다.", originProductNo.Value);

        JsonObject readResponse = await _naver
            .GetOriginProductAsync(originProductNo, cancellationToken)
            .ConfigureAwait(false);

        string? liveDetail = OriginProductPayload.ReadDetailContent(
            OriginProductPayload.BuildUpdateRequest(readResponse));

        string liveHash = ContentHasher.ComputeSha256(liveDetail ?? string.Empty);

        if (operation.ExpectedDetailHash is { Length: > 0 } expected
            && ContentHasher.HashesEqual(expected, liveHash))
        {
            _logger.LogInformation(
                "중단 전 전송한 수정이 이미 반영되어 있었습니다. 완료로 기록합니다. (상품 {OriginProductNo})",
                originProductNo.Value);

            _journal.MarkVerified(operation.Id, _clock.UtcNow);
            _journal.Complete(operation.Id, PublishOutcomeKind.Published, _clock.UtcNow);

            await WriteSuccessByPageIdAsync(operation.PageId, schema, mapping,
                operation.CopyHash, cancellationToken).ConfigureAwait(false);

            return;
        }

        // The update did not land. Return the row to the queue so the next cycle retries it
        // from the beginning, with a fresh read and a fresh diff.
        _logger.LogWarning(
            "중단 전 전송한 수정이 반영되지 않았습니다. 다시 대기 상태로 되돌립니다. (상품 {OriginProductNo})",
            originProductNo.Value);

        _journal.Fail(operation.Id, SyncErrorCode.VerificationFailed,
            "이전 실행이 중단되어 반영 여부를 확인했으나 반영되지 않았습니다. 다시 시도합니다.", _clock.UtcNow);

        await ResetToWaitingAsync(operation.PageId, schema, mapping, cancellationToken).ConfigureAwait(false);
    }

    private bool HasCompletedDryRun(string pageId, string copyHash)
    {
        foreach (OperationRecord record in _journal.GetHistory(200))
        {
            if (string.Equals(record.PageId, pageId, StringComparison.Ordinal)
                && ContentHasher.HashesEqual(record.CopyHash, copyHash)
                && record.State == OperationState.Completed
                && record.OutcomeKind == PublishOutcomeKind.DryRun)
            {
                return true;
            }
        }

        return false;
    }

    private void HaltForIpError(AppSettings settings)
    {
        _settingsStore.Save(settings with { PublishingHaltedByIpError = true });
        PublishingHalted?.Invoke(this, SyncErrorCode.IpNotAllowed.ToKoreanMessage());
    }

    private Task ClaimAsync(
        PublishQueueItem item,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken) =>
        _notion.UpdatePageAsync(
            item.PageId,
            NotionQueryBuilder.BuildClaimUpdate(schema, mapping),
            cancellationToken);

    private Task ResetToWaitingAsync(
        string pageId,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken) =>
        _notion.UpdatePageAsync(
            pageId,
            NotionQueryBuilder.BuildRecoveryUpdate(schema, mapping),
            cancellationToken);

    private Task WriteSuccessAsync(
        PublishQueueItem item,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        string copyHash,
        CancellationToken cancellationToken) =>
        WriteSuccessByPageIdAsync(item.PageId, schema, mapping, copyHash, cancellationToken);

    private Task WriteSuccessByPageIdAsync(
        string pageId,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        string copyHash,
        CancellationToken cancellationToken)
    {
        AppSettings settings = _settingsStore.Load();
        DateTimeOffset localNow = TimeZoneInfo.ConvertTime(_clock.UtcNow, settings.ResolveTimeZone());

        return _notion.UpdatePageAsync(
            pageId,
            NotionQueryBuilder.BuildSuccessUpdate(schema, mapping, localNow, copyHash),
            cancellationToken);
    }

    private Task WriteDryRunNoticeAsync(
        PublishQueueItem item,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken)
    {
        // Dry-run leaves the row waiting with an explanatory note rather than marking it failed:
        // nothing went wrong, the operator simply has not enabled real publishing yet.
        JsonObject body = NotionQueryBuilder.BuildRecoveryUpdate(schema, mapping);

        JsonObject notice = NotionQueryBuilder.BuildFailureUpdate(schema, mapping,
            "시험 실행(Dry-run) 모드로 확인만 했습니다. 실제 스토어 반영은 하지 않았습니다. "
            + "설정에서 시험 실행을 해제하면 반영됩니다.");

        // Take the error text from the failure builder but keep the waiting status.
        if (notice["properties"] is JsonObject noticeProperties
            && body["properties"] is JsonObject bodyProperties
            && mapping.GetName(NotionPropertyRole.ErrorMessage) is { } errorName
            && noticeProperties[errorName] is JsonNode errorNode)
        {
            bodyProperties[errorName] = errorNode.DeepClone();
        }

        return _notion.UpdatePageAsync(item.PageId, body, cancellationToken);
    }

    private async Task<PublishOutcome> FailAsync(
        PublishQueueItem item,
        NotionSchema schema,
        NotionPropertyMapping mapping,
        OperationRecord? operation,
        StoreSyncException exception,
        Exception? unexpected,
        CancellationToken cancellationToken)
    {
        string message = exception.ToNotionErrorMessage();

        if (unexpected is not null)
        {
            _logger.LogError(unexpected, "'{Product}' 처리 중 예상하지 못한 오류가 발생했습니다.", item.DisplayName);
        }
        else
        {
            _logger.LogWarning("'{Product}' 반영 실패: {Code} {Message}",
                item.DisplayName, exception.Code, message);
        }

        if (operation is not null)
        {
            _journal.Fail(operation.Id, exception.Code, message, _clock.UtcNow);
        }

        try
        {
            await _notion.UpdatePageAsync(
                item.PageId,
                NotionQueryBuilder.BuildFailureUpdate(schema, mapping, message),
                cancellationToken).ConfigureAwait(false);
        }
        catch (StoreSyncException writeFailure)
        {
            // The original failure is the useful one; a Notion write failure on top of it must
            // not replace it or throw out of this method.
            _logger.LogError(writeFailure,
                "실패 내용을 Notion에 기록하지 못했습니다. 페이지 {PageId}", item.PageId);
        }

        return new PublishOutcome
        {
            Item = item,
            Kind = PublishOutcomeKind.Failed,
            OriginProductNo = operation?.OriginProductNo,
            CopyHash = operation?.CopyHash,
            BackupPath = operation?.BackupPath,
            ErrorCode = exception.Code,
            ErrorMessage = message,
            CompletedAt = _clock.UtcNow,
        };
    }
}
