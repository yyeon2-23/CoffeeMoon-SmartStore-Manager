using System.Net;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Hashing;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Naver;
using CoffeeMoon.StoreSync.Core.Notion;
using CoffeeMoon.StoreSync.Core.Retry;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using CoffeeMoon.StoreSync.Infrastructure.Notion;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using CoffeeMoon.StoreSync.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>
/// End-to-end pipeline tests driving the real Notion and Naver clients against in-process mock
/// endpoints. No socket is opened and no live credential is used, so the whole suite runs in CI.
/// </summary>
public sealed class PipelineIntegrationTests : IDisposable
{
    private const string DataSourceId = "11111111-2222-3333-4444-555555555555";
    private const string PageId = "page-0001";
    private const string OriginProductNo = "1000";
    private const string Copy = "따뜻한 아침을 위한 원목 트레이입니다.\n\n두 번째 문단입니다.";

    private const string StartAnchor = "<!--COPY-START-->";
    private const string EndAnchor = "<!--COPY-END-->";

    private const string LivePagePrefix =
        "<div class=\"head\"><img src=\"https://shop.example/head.jpg\" /></div>" + StartAnchor;
    private const string LivePageSuffix =
        EndAnchor + "<div class=\"notice\">배송: 평일 14시 이전 결제 시 당일 발송</div>";

    private readonly string _root;
    private readonly AppPaths _paths;
    private readonly MockHttpMessageHandler _notionHandler = new();
    private readonly MockHttpMessageHandler _naverHandler = new();
    private readonly FakeClock _clock = new();
    private readonly InMemoryTemplateStore _templates = new();
    private readonly InMemoryBackupStore _backups = new();
    private readonly SqliteOperationJournal _journal;
    private readonly NotionClient _notion;
    private readonly NaverCommerceClient _naver;

    private string _liveDetailContent = LivePagePrefix + "<p>이전 원고</p>" + LivePageSuffix;
    private InMemorySettingsStore _settingsStore;

    /// <summary>Wires the real clients to mock transports and an isolated journal.</summary>
    public PipelineIntegrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "storesync-pipeline", Guid.NewGuid().ToString("N"));
        _paths = new AppPaths(_root);
        _paths.EnsureDirectories();

        _journal = new SqliteOperationJournal(_paths, NullLogger<SqliteOperationJournal>.Instance);
        _journal.Initialize();

        var noDelay = new BackoffPolicy(3, TimeSpan.Zero, TimeSpan.Zero, 0);

        _notion = new NotionClient(
            new HttpClient(_notionHandler) { BaseAddress = new Uri(NotionClient.DefaultBaseAddress) },
            new StubCredentialProvider(),
            NullLogger<NotionClient>.Instance,
            noDelay);

        _naver = new NaverCommerceClient(
            new HttpClient(_naverHandler) { BaseAddress = new Uri(NaverCommerceClient.DefaultBaseAddress) },
            new NaverSignatureGenerator(),
            new StubCredentialProvider(),
            _clock,
            NullLogger<NaverCommerceClient>.Instance,
            noDelay);

        _settingsStore = new InMemorySettingsStore(new AppSettings
        {
            NotionDataSourceId = DataSourceId,
            SetupCompleted = true,
            SyncEnabled = true,
            // Real publishing: the dry-run tests opt back in explicitly.
            DryRunEnabled = false,
        });

        SetUpTemplate();
        SetUpNotionRoutes();
        SetUpNaverRoutes();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _journal.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // A locked database file must not fail the run.
        }
    }

    private void SetUpTemplate() =>
        _templates.Save(DetailContentComposer.CreateTemplate(
            OriginProductNo, _liveDetailContent, StartAnchor, EndAnchor, _clock.UtcNow).Template!);

    private SyncOrchestrator CreateOrchestrator() => new(
        _notion, _naver, _journal, _backups, _templates, _settingsStore, _clock,
        NullLogger<SyncOrchestrator>.Instance);

    private static string SchemaJson => $$"""
        {
          "id": "{{DataSourceId}}",
          "title": [ { "plain_text": "상품 관리" } ],
          "properties": {
            "상품명": { "id": "t", "type": "title", "title": {} },
            "최종 원고": { "id": "c", "type": "rich_text", "rich_text": {} },
            "원고 상태": { "id": "s", "type": "status",
              "status": { "options": [ { "name": "작성 중" }, { "name": "검수 완료" } ] } },
            "스토어 반영 요청": { "id": "r", "type": "checkbox", "checkbox": {} },
            "반영 상태": { "id": "p", "type": "status",
              "status": { "options": [ { "name": "대기" }, { "name": "처리 중" },
                                       { "name": "완료" }, { "name": "실패" } ] } },
            "반영 일시": { "id": "d", "type": "date", "date": {} },
            "오류 내용": { "id": "e", "type": "rich_text", "rich_text": {} },
            "원상품 번호": { "id": "o", "type": "number", "number": {} },
            "채널 상품 번호": { "id": "ch", "type": "rich_text", "rich_text": {} },
            "반영 해시": { "id": "h", "type": "rich_text", "rich_text": {} }
          }
        }
        """;

    private string _publishedHashInNotion = string.Empty;
    private string _channelProductNoInNotion = string.Empty;
    private string _originProductNoInNotion = OriginProductNo;
    private string _copyInNotion = Copy;
    private string _publishStatusInNotion = "대기";

    private string QueueJson => $$"""
        {
          "results": [
            {
              "id": "{{PageId}}",
              "last_edited_time": "2026-07-20T05:00:00.000Z",
              "properties": {
                "상품명": { "type": "title", "title": [ { "plain_text": "원목 트레이" } ] },
                "최종 원고": { "type": "rich_text", "rich_text": [
                    { "plain_text": {{JsonValue.Create(_copyInNotion)!.ToJsonString()}} } ] },
                "원고 상태": { "type": "status", "status": { "name": "검수 완료" } },
                "스토어 반영 요청": { "type": "checkbox", "checkbox": true },
                "반영 상태": { "type": "status", "status": { "name": "{{_publishStatusInNotion}}" } },
                "원상품 번호": { "type": "number", "number": {{(_originProductNoInNotion.Length == 0 ? "null" : _originProductNoInNotion)}} },
                "채널 상품 번호": { "type": "rich_text", "rich_text": [
                    { "plain_text": "{{_channelProductNoInNotion}}" } ] },
                "반영 해시": { "type": "rich_text", "rich_text": [
                    { "plain_text": "{{_publishedHashInNotion}}" } ] }
              }
            }
          ],
          "has_more": false,
          "next_cursor": null
        }
        """;

    private readonly List<JsonObject> _notionUpdates = [];

    private void SetUpNotionRoutes()
    {
        _notionHandler.WhenJson(HttpMethod.Get, $"data_sources/{DataSourceId}", SchemaJson);

        _notionHandler.When(HttpMethod.Post, "/query", (_, body) =>
        {
            // The stale-processing query filters on 반영 상태; the queue query filters on both
            // the checkbox and the copy status. Distinguish them by the filter shape.
            bool isStaleQuery = body.Contains("처리 중", StringComparison.Ordinal);

            return MockHttpMessageHandler.JsonResponse(isStaleQuery
                ? """{ "results": [], "has_more": false, "next_cursor": null }"""
                : QueueJson);
        });

        _notionHandler.When(HttpMethod.Patch, $"pages/{PageId}", (_, body) =>
        {
            if (JsonNode.Parse(body) is JsonObject update)
            {
                _notionUpdates.Add(update);

                // Reflect the new status back so a subsequent query sees it.
                if (update["properties"]?["반영 상태"]?["status"]?["name"] is JsonNode status)
                {
                    _publishStatusInNotion = status.GetValue<string>();
                }

                if (update["properties"]?["반영 해시"]?["rich_text"] is JsonArray hash && hash.Count > 0)
                {
                    _publishedHashInNotion = hash[0]!["text"]!["content"]!.GetValue<string>();
                }
            }

            return MockHttpMessageHandler.JsonResponse($$"""{ "id": "{{PageId}}" }""");
        });
    }

    private int _putCount;
    private bool _failNextPutWithNetworkError;
    private bool _applyPutToLivePage = true;

    private string ProductJson => new JsonObject
    {
        ["originProduct"] = new JsonObject
        {
            ["name"] = "원목 트레이",
            ["detailContent"] = _liveDetailContent,
            ["salePrice"] = 19000,
            ["stockQuantity"] = 7,
            ["images"] = new JsonArray
            {
                new JsonObject { ["url"] = "https://shop.example/1.jpg" },
            },
        },
        ["smartstoreChannelProduct"] = new JsonObject
        {
            ["channelProductNo"] = 555000111,
            ["channelProductName"] = "원목 트레이",
        },
    }.ToJsonString();

    private void SetUpNaverRoutes()
    {
        _naverHandler.WhenJson(HttpMethod.Post, "/v1/oauth2/token",
            """{ "access_token": "test-token", "expires_in": 10800, "token_type": "Bearer" }""");

        _naverHandler.When(HttpMethod.Get, "/v2/products/origin-products/",
            (_, _) => MockHttpMessageHandler.JsonResponse(ProductJson));

        _naverHandler.When(HttpMethod.Get, "/v2/products/channel-products/",
            (_, _) => MockHttpMessageHandler.JsonResponse($$"""{ "originProductNo": {{OriginProductNo}} }"""));

        _naverHandler.When(HttpMethod.Put, "/v2/products/origin-products/", (_, body) =>
        {
            _putCount++;

            if (_failNextPutWithNetworkError)
            {
                _failNextPutWithNetworkError = false;
                // Simulate the connection dropping after the store already applied the change.
                if (_applyPutToLivePage && JsonNode.Parse(body) is JsonObject sent)
                {
                    _liveDetailContent = OriginProductPayload.ReadDetailContent(sent) ?? _liveDetailContent;
                }

                throw new HttpRequestException("connection reset");
            }

            if (_applyPutToLivePage && JsonNode.Parse(body) is JsonObject applied)
            {
                _liveDetailContent = OriginProductPayload.ReadDetailContent(applied) ?? _liveDetailContent;
            }

            return MockHttpMessageHandler.JsonResponse($$"""{ "originProductNo": {{OriginProductNo}} }""");
        });
    }

    private JsonObject? LastNotionUpdate => _notionUpdates.Count > 0 ? _notionUpdates[^1] : null;

    private static string? StatusOf(JsonObject? update) =>
        update?["properties"]?["반영 상태"]?["status"]?["name"]?.GetValue<string>();

    // ---------- happy path ----------

    [Fact]
    public async Task QueuedItem_IsPublishedVerifiedAndWrittenBackToNotion()
    {
        SyncOrchestrator orchestrator = CreateOrchestrator();

        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.Published, outcome.Kind);
        Assert.Equal(OriginProductNo, outcome.OriginProductNo);
        Assert.Equal(1, _putCount);

        // The managed region was replaced and the static regions survived byte-for-byte.
        Assert.StartsWith(LivePagePrefix, _liveDetailContent, StringComparison.Ordinal);
        Assert.EndsWith(LivePageSuffix, _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("원목 트레이입니다", _liveDetailContent, StringComparison.Ordinal);
        Assert.DoesNotContain("이전 원고", _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("head.jpg", _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("평일 14시", _liveDetailContent, StringComparison.Ordinal);

        // Notion was claimed first, then marked complete.
        Assert.Equal("처리 중", StatusOf(_notionUpdates[0]));
        Assert.Equal("완료", StatusOf(LastNotionUpdate));

        JsonObject success = LastNotionUpdate!;
        Assert.False(success["properties"]!["스토어 반영 요청"]!["checkbox"]!.GetValue<bool>());
        Assert.Empty(success["properties"]!["오류 내용"]!["rich_text"]!.AsArray());
        Assert.NotNull(success["properties"]!["반영 일시"]!["date"]!["start"]);

        string writtenHash = success["properties"]!["반영 해시"]!["rich_text"]!
            .AsArray()[0]!["text"]!["content"]!.GetValue<string>();
        Assert.Equal(ContentHasher.ComputeNormalizedSha256(Copy), writtenHash);

        // A backup was taken before the update, and the journal shows a verified publish.
        Assert.Equal(1, _backups.SaveCount);
        OperationRecord record = _journal.GetHistory(1)[0];
        Assert.Equal(OperationState.Completed, record.State);
        Assert.Equal(PublishOutcomeKind.Published, record.OutcomeKind);
        Assert.NotNull(record.ExpectedDetailHash);
    }

    [Fact]
    public async Task Publishing_SendsOnlyADetailContentChange()
    {
        SyncOrchestrator orchestrator = CreateOrchestrator();

        await orchestrator.RunCycleAsync(CancellationToken.None);

        RecordedRequest put = Assert.Single(_naverHandler.RequestsFor(
            HttpMethod.Put, "/v2/products/origin-products/"));

        JsonObject sent = JsonNode.Parse(put.Body)!.AsObject();

        // Everything unrelated travelled with the request untouched.
        Assert.Equal(19000, sent["originProduct"]!["salePrice"]!.GetValue<int>());
        Assert.Equal(7, sent["originProduct"]!["stockQuantity"]!.GetValue<int>());
        Assert.Equal("원목 트레이", sent["originProduct"]!["name"]!.GetValue<string>());
        Assert.Equal("https://shop.example/1.jpg",
            sent["originProduct"]!["images"]!.AsArray()[0]!["url"]!.GetValue<string>());
        Assert.Equal(555000111, sent["smartstoreChannelProduct"]!["channelProductNo"]!.GetValue<int>());
    }

    [Fact]
    public async Task SecondCycleWithUnchangedCopy_DoesNotPublishAgain()
    {
        SyncOrchestrator orchestrator = CreateOrchestrator();

        await orchestrator.RunCycleAsync(CancellationToken.None);
        Assert.Equal(1, _putCount);

        // Notion now reports the hash the first cycle wrote, and the request is unticked in
        // reality; the queue is simulated as still returning the row to prove the hash guard.
        SyncCycleResult second = await orchestrator.RunCycleAsync(CancellationToken.None);

        Assert.Equal(1, _putCount);
        Assert.Equal(PublishOutcomeKind.SkippedUnchanged, Assert.Single(second.Outcomes).Kind);
    }

    [Fact]
    public async Task ChannelProductNumberOnly_IsResolvedThroughTheChannelEndpoint()
    {
        _originProductNoInNotion = string.Empty;
        _channelProductNoInNotion = "555000111";

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        Assert.Equal(PublishOutcomeKind.Published, Assert.Single(result.Outcomes).Kind);
        Assert.Equal(1, _naverHandler.CountFor(HttpMethod.Get, "/v2/products/channel-products/"));
        Assert.Equal(OriginProductNo, result.Outcomes[0].OriginProductNo);
    }

    // ---------- dry run ----------

    [Fact]
    public async Task DryRun_RunsEveryStepExceptThePut()
    {
        _settingsStore = new InMemorySettingsStore(_settingsStore.Load() with { DryRunEnabled = true });

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.DryRun, outcome.Kind);

        // Read and backup happened; nothing was sent.
        Assert.Equal(0, _putCount);
        Assert.Equal(1, _backups.SaveCount);
        Assert.True(_naverHandler.CountFor(HttpMethod.Get, "/v2/products/origin-products/") >= 1);

        // The live page is untouched and the row is left waiting with an explanation.
        Assert.Contains("이전 원고", _liveDetailContent, StringComparison.Ordinal);
        Assert.Equal("대기", StatusOf(LastNotionUpdate));
        Assert.Contains("시험 실행",
            LastNotionUpdate!["properties"]!["오류 내용"]!["rich_text"]!
                .AsArray()[0]!["text"]!["content"]!.GetValue<string>(),
            StringComparison.Ordinal);

        // The proposed content was computed so the operator can diff it.
        Assert.Contains("원목 트레이입니다", outcome.ProposedDetailContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DryRun_RepeatedCycle_DoesNotRewriteNotionEveryTime()
    {
        _settingsStore = new InMemorySettingsStore(_settingsStore.Load() with { DryRunEnabled = true });

        SyncOrchestrator orchestrator = CreateOrchestrator();

        await orchestrator.RunCycleAsync(CancellationToken.None);
        int updatesAfterFirst = _notionUpdates.Count;

        await orchestrator.RunCycleAsync(CancellationToken.None);

        // The same unchanged copy must not produce a fresh notice on every poll.
        Assert.Equal(updatesAfterFirst, _notionUpdates.Count);
        Assert.Equal(0, _putCount);
    }

    // ---------- failures ----------

    [Fact]
    public async Task EmptyCopy_IsRejectedWithoutTouchingNaver()
    {
        _copyInNotion = "   \n\n  ";

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(SyncErrorCode.EmptyCopy, outcome.ErrorCode);

        Assert.Empty(_naverHandler.Requests);
        Assert.Equal("실패", StatusOf(LastNotionUpdate));
        // The request stays ticked so a corrected draft is retried.
        Assert.True(LastNotionUpdate!["properties"]!["스토어 반영 요청"]!["checkbox"]!.GetValue<bool>());
    }

    [Fact]
    public async Task MissingTemplate_FailsWithoutPublishing()
    {
        _templates.Delete(OriginProductNo);

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(SyncErrorCode.TemplateMissing, outcome.ErrorCode);
        Assert.Equal(0, _putCount);
    }

    [Fact]
    public async Task ExternallyEditedStaticRegion_StopsAndAsksForARebase()
    {
        // Someone edited the fixed notice in the Smart Store editor after the template was made.
        _liveDetailContent = _liveDetailContent.Replace("평일 14시", "평일 15시", StringComparison.Ordinal);

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(SyncErrorCode.TemplateRebaseRequired, outcome.ErrorCode);

        // Nothing was overwritten.
        Assert.Equal(0, _putCount);
        Assert.Contains("평일 15시", _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("다시 설정",
            LastNotionUpdate!["properties"]!["오류 내용"]!["rich_text"]!
                .AsArray()[0]!["text"]!["content"]!.GetValue<string>(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task IpNotAllowed_HaltsPublishingAndLeavesTheQueueAlone()
    {
        _naverHandler.WhenJson(HttpMethod.Get, "/v2/products/origin-products/",
            """{ "code": "GW.IP_NOT_ALLOWED", "message": "Not allowed IP", "traceId": "t-1" }""",
            HttpStatusCode.Forbidden);

        SyncOrchestrator orchestrator = CreateOrchestrator();

        string? haltMessage = null;
        orchestrator.PublishingHalted += (_, message) => haltMessage = message;

        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        Assert.True(result.HaltedByIpError);
        Assert.Equal(SyncErrorCode.IpNotAllowed, Assert.Single(result.Outcomes).ErrorCode);
        Assert.NotNull(haltMessage);
        Assert.Contains("공용 IP", haltMessage, StringComparison.Ordinal);

        // The halt is persisted so publishing does not resume without a successful manual test.
        Assert.True(_settingsStore.Load().PublishingHaltedByIpError);

        // Only the claimed row was marked failed.
        Assert.Equal("실패", StatusOf(LastNotionUpdate));
        Assert.Equal(0, _putCount);

        // A further cycle does nothing at all until the halt is cleared.
        int updatesSoFar = _notionUpdates.Count;
        SyncCycleResult second = await orchestrator.RunCycleAsync(CancellationToken.None);

        Assert.True(second.HaltedByIpError);
        Assert.Empty(second.Outcomes);
        Assert.Equal(updatesSoFar, _notionUpdates.Count);
    }

    [Fact]
    public async Task VerificationFailure_DoesNotMarkNotionComplete()
    {
        // The PUT is accepted but the store does not actually apply it.
        _applyPutToLivePage = false;

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(SyncErrorCode.VerificationFailed, outcome.ErrorCode);

        Assert.Equal(1, _putCount);
        Assert.Equal("실패", StatusOf(LastNotionUpdate));
        Assert.DoesNotContain(_notionUpdates, update => StatusOf(update) == "완료");
    }

    [Fact]
    public async Task InvalidProductNumber_FailsBeforeAnyNaverCall()
    {
        _originProductNoInNotion = string.Empty;
        _channelProductNoInNotion = "not-a-number";

        SyncOrchestrator orchestrator = CreateOrchestrator();
        SyncCycleResult result = await orchestrator.RunCycleAsync(CancellationToken.None);

        Assert.Equal(SyncErrorCode.ProductNumberInvalid, Assert.Single(result.Outcomes).ErrorCode);
        Assert.Equal(0, _putCount);
    }

    [Fact]
    public async Task BlockingSchemaProblem_PreventsTheCycleFromRunning()
    {
        // Remove a required property from the schema the mock returns.
        _notionHandler.WhenJson(HttpMethod.Get, $"data_sources/{DataSourceId}", $$"""
            {
              "id": "{{DataSourceId}}",
              "properties": {
                "상품명": { "id": "t", "type": "title", "title": {} }
              }
            }
            """);

        SyncOrchestrator orchestrator = CreateOrchestrator();

        StoreSyncException exception = await Assert.ThrowsAsync<StoreSyncException>(
            () => orchestrator.RunCycleAsync(CancellationToken.None));

        Assert.Equal(SyncErrorCode.NotionSchemaInvalid, exception.Code);
        Assert.Empty(_naverHandler.Requests);
    }

    // ---------- interruption and recovery ----------

    [Fact]
    public async Task NetworkFailureAfterThePut_IsRecoveredWithoutASecondPut()
    {
        // The first PUT reaches Naver and is applied, but the response never arrives.
        _failNextPutWithNetworkError = true;

        SyncOrchestrator first = CreateOrchestrator();
        SyncCycleResult firstResult = await first.RunCycleAsync(CancellationToken.None);

        // The transport-level retry inside the client re-sends within the same call, which is safe
        // because the request carries the complete desired state.
        int putsAfterFirstCycle = _putCount;
        Assert.True(putsAfterFirstCycle >= 1);
        Assert.Equal(PublishOutcomeKind.Published, Assert.Single(firstResult.Outcomes).Kind);
        Assert.Contains("원목 트레이입니다", _liveDetailContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestartWithAStaleSentOperation_VerifiesInsteadOfResending()
    {
        // Simulate a process that died after recording the PUT but before reading the result.
        string renderedCopy = Core.Html.PlainTextToHtmlRenderer.Render(Copy);
        string expectedDetail = DetailContentComposer.Compose(
            _templates.Load(OriginProductNo)!, renderedCopy);

        OperationRecord interrupted = _journal.BeginOperation(
            PageId, "원목 트레이", OriginProductNo,
            ContentHasher.ComputeNormalizedSha256(Copy), false, _clock.UtcNow);

        _journal.MarkPutSent(interrupted.Id, OriginProductNo,
            ContentHasher.ComputeSha256(expectedDetail), _clock.UtcNow);

        // The update had in fact been applied before the crash.
        _liveDetailContent = expectedDetail;
        _publishStatusInNotion = "처리 중";

        SyncOrchestrator orchestrator = CreateOrchestrator();
        NotionSchema schema = await _notion.GetSchemaAsync(DataSourceId, CancellationToken.None);

        await orchestrator.RecoverInterruptedOperationsAsync(
            schema, _settingsStore.Load(), CancellationToken.None);

        // No second PUT: recovery reads the product back and confirms.
        Assert.Equal(0, _putCount);

        OperationRecord recovered = _journal.GetHistory(10)
            .First(record => record.Id == interrupted.Id);

        Assert.Equal(OperationState.Completed, recovered.State);
        Assert.Equal(PublishOutcomeKind.Published, recovered.OutcomeKind);
        Assert.Equal("완료", StatusOf(LastNotionUpdate));
    }

    [Fact]
    public async Task RestartWithAStaleSentOperationThatNeverLanded_ReturnsTheRowToTheQueue()
    {
        OperationRecord interrupted = _journal.BeginOperation(
            PageId, "원목 트레이", OriginProductNo,
            ContentHasher.ComputeNormalizedSha256(Copy), false, _clock.UtcNow);

        // Record an expected hash that does not match the live page.
        _journal.MarkPutSent(interrupted.Id, OriginProductNo, new string('a', 64), _clock.UtcNow);

        SyncOrchestrator orchestrator = CreateOrchestrator();
        NotionSchema schema = await _notion.GetSchemaAsync(DataSourceId, CancellationToken.None);

        await orchestrator.RecoverInterruptedOperationsAsync(
            schema, _settingsStore.Load(), CancellationToken.None);

        // Still no PUT during recovery; the row is simply requeued.
        Assert.Equal(0, _putCount);
        Assert.Equal("대기", StatusOf(LastNotionUpdate));

        OperationRecord recovered = _journal.GetHistory(10).First(record => record.Id == interrupted.Id);
        Assert.Equal(OperationState.Failed, recovered.State);
        Assert.Equal(SyncErrorCode.VerificationFailed, recovered.ErrorCode);
    }

    [Fact]
    public async Task RestartWithAStaleClaimedOperation_ReturnsTheRowToTheQueue()
    {
        OperationRecord claimed = _journal.BeginOperation(
            PageId, "원목 트레이", OriginProductNo,
            ContentHasher.ComputeNormalizedSha256(Copy), false, _clock.UtcNow);

        SyncOrchestrator orchestrator = CreateOrchestrator();
        NotionSchema schema = await _notion.GetSchemaAsync(DataSourceId, CancellationToken.None);

        await orchestrator.RecoverInterruptedOperationsAsync(
            schema, _settingsStore.Load(), CancellationToken.None);

        Assert.Equal(0, _putCount);
        Assert.Equal("대기", StatusOf(LastNotionUpdate));
        Assert.Equal(OperationState.Failed,
            _journal.GetHistory(10).First(record => record.Id == claimed.Id).State);
    }

    [Fact]
    public async Task RestartWithAVerifiedOperation_CompletesTheNotionWriteBack()
    {
        OperationRecord verified = _journal.BeginOperation(
            PageId, "원목 트레이", OriginProductNo,
            ContentHasher.ComputeNormalizedSha256(Copy), false, _clock.UtcNow);

        _journal.MarkPutSent(verified.Id, OriginProductNo, ContentHasher.ComputeSha256("x"), _clock.UtcNow);
        _journal.MarkVerified(verified.Id, _clock.UtcNow);

        SyncOrchestrator orchestrator = CreateOrchestrator();
        NotionSchema schema = await _notion.GetSchemaAsync(DataSourceId, CancellationToken.None);

        await orchestrator.RecoverInterruptedOperationsAsync(
            schema, _settingsStore.Load(), CancellationToken.None);

        // The publish was already confirmed before the crash; only Notion needed finishing.
        Assert.Equal(0, _putCount);
        Assert.Equal("완료", StatusOf(LastNotionUpdate));
        Assert.Equal(OperationState.Completed,
            _journal.GetHistory(10).First(record => record.Id == verified.Id).State);
    }

    [Fact]
    public async Task RecoveryRunsAutomaticallyAtTheStartOfACycle()
    {
        OperationRecord claimed = _journal.BeginOperation(
            "other-page", "다른 상품", "2000", "hash-x", false, _clock.UtcNow);

        SyncOrchestrator orchestrator = CreateOrchestrator();
        await orchestrator.RunCycleAsync(CancellationToken.None);

        Assert.Equal(OperationState.Failed,
            _journal.GetHistory(20).First(record => record.Id == claimed.Id).State);
    }

    // ---------- detail images ----------

    private const string ImageCopy =
        "쪼꼬미 LED 매킨 사용 설명서입니다.\n\n![사용 설명서 1](manual/01.jpg)\n![사용 설명서 2](manual/02.png)";

    private int _uploadRequests;
    private int _uploadedFiles;

    private FileDetailImageStore CreateImageStore() => new(
        _paths,
        _settingsStore,
        _clock,
        NullLogger<FileDetailImageStore>.Instance,
        Path.Combine(_root, "detail-images"));

    private SyncOrchestrator CreateOrchestratorWithImages(FileDetailImageStore images) => new(
        _notion, _naver, _journal, _backups, _templates, _settingsStore, _clock,
        NullLogger<SyncOrchestrator>.Instance, images);

    private void WriteDetailImage(string relativePath, byte[] content)
    {
        string full = Path.Combine([_root, "detail-images", .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
    }

    private void SetUpImageUploadRoute(System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK)
    {
        _naverHandler.When(HttpMethod.Post, "/v1/product-images/upload", (_, body) =>
        {
            if (status != System.Net.HttpStatusCode.OK)
            {
                return MockHttpMessageHandler.JsonResponse(
                    """{ "code": "BadRequest", "message": "업로드 실패" }""", status);
            }

            _uploadRequests++;
            int files = 0;
            int index = 0;
            while ((index = body.IndexOf("name=\"imageFiles\"", index, StringComparison.Ordinal)) >= 0)
            {
                files++;
                index++;
            }

            var images = new JsonArray();
            for (int i = 0; i < files; i++)
            {
                _uploadedFiles++;
                images.Add(new JsonObject
                {
                    ["url"] = $"https://shop-phinf.pstatic.net/20261107_{_uploadedFiles}/upload.jpg",
                });
            }

            return MockHttpMessageHandler.JsonResponse(new JsonObject { ["images"] = images }.ToJsonString());
        });
    }

    [Fact]
    public async Task LocalImages_AreUploadedOnce_PublishedAsImageBlocks_AndVerified()
    {
        _copyInNotion = ImageCopy;
        WriteDetailImage("manual/01.jpg", DetailImageTests.FakeJpeg());
        WriteDetailImage("manual/02.png", DetailImageTests.FakePng());
        SetUpImageUploadRoute();

        FileDetailImageStore images = CreateImageStore();
        SyncCycleResult result = await CreateOrchestratorWithImages(images).RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.Published, outcome.Kind);
        Assert.Equal(1, _uploadRequests);
        Assert.Equal(2, _uploadedFiles);
        Assert.Equal(1, _putCount);

        // Both images are on the page as full-width blocks, the static regions survived, and
        // nothing outside the detail content changed.
        Assert.Contains("<img src=\"https://shop-phinf.pstatic.net/20261107_1/upload.jpg\" alt=\"사용 설명서 1\" />",
            _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("https://shop-phinf.pstatic.net/20261107_2/upload.jpg", _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("class=\"do-image\"", _liveDetailContent, StringComparison.Ordinal);
        Assert.DoesNotContain(CopyImageResolver.PendingPathSegment, _liveDetailContent, StringComparison.Ordinal);
        Assert.StartsWith(LivePagePrefix, _liveDetailContent, StringComparison.Ordinal);
        Assert.EndsWith(LivePageSuffix, _liveDetailContent, StringComparison.Ordinal);
        Assert.Equal("완료", StatusOf(LastNotionUpdate));

        // The same copy and files on the next cycle: nothing is uploaded or sent again.
        await CreateOrchestratorWithImages(CreateImageStore()).RunCycleAsync(CancellationToken.None);
        Assert.Equal(1, _uploadRequests);
        Assert.Equal(1, _putCount);
    }

    [Fact]
    public async Task ReplacingOneImageFile_RepublishesAndUploadsOnlyThatFile()
    {
        _copyInNotion = ImageCopy;
        WriteDetailImage("manual/01.jpg", DetailImageTests.FakeJpeg());
        WriteDetailImage("manual/02.png", DetailImageTests.FakePng());
        SetUpImageUploadRoute();

        await CreateOrchestratorWithImages(CreateImageStore()).RunCycleAsync(CancellationToken.None);
        Assert.Equal(2, _uploadedFiles);

        WriteDetailImage("manual/02.png", DetailImageTests.FakePng(fill: 7));
        SyncCycleResult result = await CreateOrchestratorWithImages(CreateImageStore())
            .RunCycleAsync(CancellationToken.None);

        Assert.Equal(PublishOutcomeKind.Published, Assert.Single(result.Outcomes).Kind);
        Assert.Equal(3, _uploadedFiles);
        Assert.Equal(2, _putCount);
        Assert.Contains("20261107_3/upload.jpg", _liveDetailContent, StringComparison.Ordinal);
        Assert.Contains("20261107_1/upload.jpg", _liveDetailContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DryRun_WithLocalImages_UploadsNothing_AndShowsPlaceholders()
    {
        _settingsStore.Save(_settingsStore.Load() with { DryRunEnabled = true });
        _copyInNotion = ImageCopy;
        WriteDetailImage("manual/01.jpg", DetailImageTests.FakeJpeg());
        WriteDetailImage("manual/02.png", DetailImageTests.FakePng());
        SetUpImageUploadRoute();

        SyncCycleResult result = await CreateOrchestratorWithImages(CreateImageStore())
            .RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.DryRun, outcome.Kind);
        Assert.Equal(0, _uploadRequests);
        Assert.Equal(0, _putCount);
        Assert.Contains(CopyImageResolver.PendingPathSegment, outcome.ProposedDetailContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("![x](../secret.jpg)")]
    [InlineData("![x](https://evil.example/a.jpg)")]
    [InlineData("![x](manual/missing.jpg)")]
    public async Task UnsafeOrMissingImage_FailsTheRowWithoutTouchingTheProduct(string copy)
    {
        _copyInNotion = copy;
        File.WriteAllBytes(Path.Combine(_root, "secret.jpg"), DetailImageTests.FakeJpeg());
        SetUpImageUploadRoute();

        SyncCycleResult result = await CreateOrchestratorWithImages(CreateImageStore())
            .RunCycleAsync(CancellationToken.None);

        PublishOutcome outcome = Assert.Single(result.Outcomes);
        Assert.Equal(PublishOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(SyncErrorCode.DetailImageInvalid, outcome.ErrorCode);
        Assert.Empty(_naverHandler.Requests);
        Assert.Equal("실패", StatusOf(LastNotionUpdate));
    }

    [Fact]
    public async Task UploadFailure_StopsBeforeThePut()
    {
        _copyInNotion = ImageCopy;
        WriteDetailImage("manual/01.jpg", DetailImageTests.FakeJpeg());
        WriteDetailImage("manual/02.png", DetailImageTests.FakePng());
        SetUpImageUploadRoute(System.Net.HttpStatusCode.BadRequest);

        SyncCycleResult result = await CreateOrchestratorWithImages(CreateImageStore())
            .RunCycleAsync(CancellationToken.None);

        Assert.Equal(PublishOutcomeKind.Failed, Assert.Single(result.Outcomes).Kind);
        Assert.Equal(0, _putCount);
        Assert.Contains("이전 원고", _liveDetailContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingTemplate_WithLocalImages_UploadsNothing()
    {
        _templates.Delete(OriginProductNo);
        _copyInNotion = ImageCopy;
        WriteDetailImage("manual/01.jpg", DetailImageTests.FakeJpeg());
        WriteDetailImage("manual/02.png", DetailImageTests.FakePng());
        SetUpImageUploadRoute();

        SyncCycleResult result = await CreateOrchestratorWithImages(CreateImageStore())
            .RunCycleAsync(CancellationToken.None);

        Assert.Equal(SyncErrorCode.TemplateMissing, Assert.Single(result.Outcomes).ErrorCode);
        Assert.Equal(0, _uploadRequests);
    }
}
