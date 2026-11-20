using System.Net;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Notion;
using CoffeeMoon.StoreSync.Core.Retry;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Notion;
using CoffeeMoon.StoreSync.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>Notion querying, filtering, pagination, rich text and page updates.</summary>
public class NotionClientTests
{
    private const string DataSourceId = "11111111-2222-3333-4444-555555555555";

    private static NotionSchema BuildSchema(string copyStatusType = "status") =>
        new(DataSourceId, "상품 관리",
        [
            new NotionPropertyDefinition("상품명", "p1", NotionPropertyType.Title, "title", []),
            new NotionPropertyDefinition("최종 원고", "p2", NotionPropertyType.RichText, "rich_text", []),
            new NotionPropertyDefinition("원고 상태", "p3",
                copyStatusType == "status" ? NotionPropertyType.Status : NotionPropertyType.Select,
                copyStatusType, ["작성 중", "검수 완료"]),
            new NotionPropertyDefinition("스토어 반영 요청", "p4", NotionPropertyType.Checkbox, "checkbox", []),
            new NotionPropertyDefinition("반영 상태", "p5", NotionPropertyType.Status, "status",
                ["대기", "처리 중", "완료", "실패"]),
            new NotionPropertyDefinition("반영 일시", "p6", NotionPropertyType.Date, "date", []),
            new NotionPropertyDefinition("오류 내용", "p7", NotionPropertyType.RichText, "rich_text", []),
            new NotionPropertyDefinition("원상품 번호", "p8", NotionPropertyType.Number, "number", []),
            new NotionPropertyDefinition("채널 상품 번호", "p9", NotionPropertyType.RichText, "rich_text", []),
            new NotionPropertyDefinition("반영 해시", "p10", NotionPropertyType.RichText, "rich_text", []),
        ]);

    private static (NotionClient Client, MockHttpMessageHandler Handler) CreateClient()
    {
        var handler = new MockHttpMessageHandler();
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(NotionClient.DefaultBaseAddress),
        };

        var client = new NotionClient(
            httpClient,
            new StubCredentialProvider(),
            NullLogger<NotionClient>.Instance,
            // No real delays in tests.
            new BackoffPolicy(3, TimeSpan.Zero, TimeSpan.Zero, 0));

        return (client, handler);
    }

    private static string BuildPage(
        string id,
        string productName,
        string copy,
        double? originProductNo = 1000,
        string? publishedHash = null) =>
        $$"""
        {
          "id": "{{id}}",
          "last_edited_time": "2026-07-20T05:00:00.000Z",
          "properties": {
            "상품명": { "type": "title", "title": [ { "plain_text": "{{productName}}" } ] },
            "최종 원고": { "type": "rich_text", "rich_text": [ { "plain_text": "{{copy}}" } ] },
            "원고 상태": { "type": "status", "status": { "name": "검수 완료" } },
            "스토어 반영 요청": { "type": "checkbox", "checkbox": true },
            "반영 상태": { "type": "status", "status": { "name": "대기" } },
            "원상품 번호": { "type": "number", "number": {{(originProductNo?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")}} },
            "채널 상품 번호": { "type": "rich_text", "rich_text": [] },
            "반영 해시": { "type": "rich_text", "rich_text": [ { "plain_text": "{{publishedHash ?? string.Empty}}" } ] }
          }
        }
        """;

    // ---------- filter construction ----------

    [Fact]
    public void BuildQueueFilter_RequiresBothConditions()
    {
        JsonObject filter = NotionQueryBuilder.BuildQueueFilter(BuildSchema(), NotionPropertyMapping.CreateDefault());

        JsonArray conditions = filter["and"]!.AsArray();
        Assert.Equal(2, conditions.Count);

        JsonNode checkbox = conditions.First(node => node!["property"]!.GetValue<string>() == "스토어 반영 요청")!;
        Assert.True(checkbox["checkbox"]!["equals"]!.GetValue<bool>());

        JsonNode status = conditions.First(node => node!["property"]!.GetValue<string>() == "원고 상태")!;
        Assert.Equal("검수 완료", status["status"]!["equals"]!.GetValue<string>());
    }

    [Fact]
    public void BuildQueueFilter_UsesSelectKeyWhenThePropertyIsASelect()
    {
        JsonObject filter = NotionQueryBuilder.BuildQueueFilter(
            BuildSchema("select"), NotionPropertyMapping.CreateDefault());

        JsonNode status = filter["and"]!.AsArray()
            .First(node => node!["property"]!.GetValue<string>() == "원고 상태")!;

        Assert.NotNull(status["select"]);
        Assert.Null(status["status"]);
        Assert.Equal("검수 완료", status["select"]!["equals"]!.GetValue<string>());
    }

    [Fact]
    public void BuildQueueQuery_IncludesCursorOnlyWhenSupplied()
    {
        NotionSchema schema = BuildSchema();
        NotionPropertyMapping mapping = NotionPropertyMapping.CreateDefault();

        Assert.Null(NotionQueryBuilder.BuildQueueQuery(schema, mapping)["start_cursor"]);
        Assert.Equal("abc",
            NotionQueryBuilder.BuildQueueQuery(schema, mapping, "abc")["start_cursor"]!.GetValue<string>());
    }

    [Fact]
    public void BuildSuccessUpdate_SetsEveryDocumentedProperty()
    {
        var publishedAt = new DateTimeOffset(2026, 7, 26, 14, 30, 0, TimeSpan.FromHours(9));

        JsonObject body = NotionQueryBuilder.BuildSuccessUpdate(
            BuildSchema(), NotionPropertyMapping.CreateDefault(), publishedAt, "abc123");

        JsonObject properties = body["properties"]!.AsObject();

        Assert.Equal("완료", properties["반영 상태"]!["status"]!["name"]!.GetValue<string>());
        Assert.False(properties["스토어 반영 요청"]!["checkbox"]!.GetValue<bool>());
        Assert.Empty(properties["오류 내용"]!["rich_text"]!.AsArray());
        Assert.Equal("abc123",
            properties["반영 해시"]!["rich_text"]!.AsArray()[0]!["text"]!["content"]!.GetValue<string>());

        // The timestamp keeps the Korean offset so Notion shows local time.
        string start = properties["반영 일시"]!["date"]!["start"]!.GetValue<string>();
        Assert.Equal("2026-07-26T14:30:00+09:00", start);
    }

    [Fact]
    public void BuildFailureUpdate_LeavesTheRequestTickedForRetry()
    {
        JsonObject body = NotionQueryBuilder.BuildFailureUpdate(
            BuildSchema(), NotionPropertyMapping.CreateDefault(), "오류 메시지 [GW.RATE_LIMIT]");

        JsonObject properties = body["properties"]!.AsObject();

        Assert.Equal("실패", properties["반영 상태"]!["status"]!["name"]!.GetValue<string>());
        Assert.True(properties["스토어 반영 요청"]!["checkbox"]!.GetValue<bool>());
        Assert.Contains("GW.RATE_LIMIT",
            properties["오류 내용"]!["rich_text"]!.AsArray()[0]!["text"]!["content"]!.GetValue<string>(),
            StringComparison.Ordinal);
    }

    // ---------- rich text ----------

    [Fact]
    public void Concatenate_JoinsEveryFragmentInOrder()
    {
        JsonNode array = JsonNode.Parse("""
            [
              { "plain_text": "첫 번째 조각 " },
              { "plain_text": "두 번째 조각 " },
              { "text": { "content": "세 번째 조각" } }
            ]
            """)!;

        Assert.Equal("첫 번째 조각 두 번째 조각 세 번째 조각", NotionRichText.Concatenate(array));
    }

    [Fact]
    public void Concatenate_EmptyOrMissing_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, NotionRichText.Concatenate(null));
        Assert.Equal(string.Empty, NotionRichText.Concatenate(JsonNode.Parse("[]")));
    }

    [Fact]
    public void SplitIntoChunks_RespectsThePerItemLimit()
    {
        string text = new('가', 4500);

        IReadOnlyList<string> chunks = NotionRichText.SplitIntoChunks(text);

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, chunk => Assert.True(chunk.Length <= NotionRichText.MaxCharactersPerItem));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void SplitIntoChunks_NeverSplitsASurrogatePair()
    {
        // 🎁 is a surrogate pair; a naive split at an odd offset would corrupt it.
        string text = string.Concat(Enumerable.Repeat("🎁", 1500));

        IReadOnlyList<string> chunks = NotionRichText.SplitIntoChunks(text);

        Assert.Equal(text, string.Concat(chunks));
        foreach (string chunk in chunks)
        {
            Assert.False(char.IsLowSurrogate(chunk[0]));
            Assert.False(char.IsHighSurrogate(chunk[^1]));
        }
    }

    [Fact]
    public void SplitIntoChunks_HonoursTheItemCountLimit()
    {
        string text = new('나', NotionRichText.MaxCharactersPerProperty + 5000);

        IReadOnlyList<string> chunks = NotionRichText.SplitIntoChunks(text);

        Assert.Equal(NotionRichText.MaxItemsPerProperty, chunks.Count);
    }

    [Fact]
    public void BuildRichTextArray_ProducesNotionShapedItems()
    {
        JsonArray array = NotionRichText.BuildRichTextArray("안녕하세요");

        Assert.Single(array);
        Assert.Equal("text", array[0]!["type"]!.GetValue<string>());
        Assert.Equal("안녕하세요", array[0]!["text"]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void Truncate_AddsMarkerAndKeepsSurrogatePairsIntact()
    {
        string text = string.Concat(Enumerable.Repeat("🎁", 50));

        string truncated = NotionRichText.Truncate(text, 21);

        Assert.True(truncated.Length <= 21);
        Assert.EndsWith("...", truncated, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(truncated[^4]));
    }

    // ---------- id extraction ----------

    [Theory]
    [InlineData("https://www.notion.so/myworkspace/1234567890abcdef1234567890abcdef?v=fedcba0987654321fedcba0987654321",
        "12345678-90ab-cdef-1234-567890abcdef")]
    [InlineData("1234567890abcdef1234567890abcdef", "12345678-90ab-cdef-1234-567890abcdef")]
    [InlineData("12345678-90ab-cdef-1234-567890abcdef", "12345678-90ab-cdef-1234-567890abcdef")]
    public void ExtractId_HandlesUrlsBareIdsAndDashedIds(string input, string expected) =>
        Assert.Equal(expected, NotionClient.ExtractId(input));

    [Fact]
    public void ExtractId_PrefersTheDatabaseIdOverTheViewId()
    {
        // The view id follows "?v=" and must never win.
        string? id = NotionClient.ExtractId(
            "https://www.notion.so/ws/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa?v=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");

        Assert.Equal("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", id);
    }

    [Fact]
    public void ExtractId_WithNoIdPresent_ReturnsNull() =>
        Assert.Null(NotionClient.ExtractId("https://www.notion.so/myworkspace/"));

    // ---------- HTTP behaviour ----------

    [Fact]
    public async Task GetQueueAsync_FollowsEveryCursorPage()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenSequence(HttpMethod.Post, "/query",
            () => MockHttpMessageHandler.JsonResponse($$"""
                {
                  "results": [ {{BuildPage("page-1", "상품 A", "원고 A")}} ],
                  "has_more": true,
                  "next_cursor": "cursor-2"
                }
                """),
            () => MockHttpMessageHandler.JsonResponse($$"""
                {
                  "results": [ {{BuildPage("page-2", "상품 B", "원고 B")}} ],
                  "has_more": true,
                  "next_cursor": "cursor-3"
                }
                """),
            () => MockHttpMessageHandler.JsonResponse($$"""
                {
                  "results": [ {{BuildPage("page-3", "상품 C", "원고 C")}} ],
                  "has_more": false,
                  "next_cursor": null
                }
                """));

        IReadOnlyList<PublishQueueItem> items = await client.GetQueueAsync(
            BuildSchema(), NotionPropertyMapping.CreateDefault(), CancellationToken.None);

        Assert.Equal(3, items.Count);
        Assert.Equal(["상품 A", "상품 B", "상품 C"], items.Select(item => item.ProductName));
        Assert.Equal(3, handler.CountFor(HttpMethod.Post, "/query"));

        // The second and third requests must carry the cursor the previous page returned.
        IReadOnlyList<RecordedRequest> queries = handler.RequestsFor(HttpMethod.Post, "/query");
        Assert.DoesNotContain("start_cursor", queries[0].Body, StringComparison.Ordinal);
        Assert.Contains("cursor-2", queries[1].Body, StringComparison.Ordinal);
        Assert.Contains("cursor-3", queries[2].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetQueueAsync_SendsTheTokenAndApiVersion()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenJson(HttpMethod.Post, "/query", """{ "results": [], "has_more": false }""");

        await client.GetQueueAsync(BuildSchema(), NotionPropertyMapping.CreateDefault(), CancellationToken.None);

        RecordedRequest request = handler.RequestsFor(HttpMethod.Post, "/query")[0];
        Assert.StartsWith("Bearer ", request.AuthorizationHeader, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetQueueAsync_ReadsKoreanCopyAndNumericProductNumber()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenJson(HttpMethod.Post, "/query", $$"""
            { "results": [ {{BuildPage("page-1", "커피문 머그컵", "따뜻한 아침을 위한 머그컵입니다.", 987654321)}} ],
              "has_more": false }
            """);

        IReadOnlyList<PublishQueueItem> items = await client.GetQueueAsync(
            BuildSchema(), NotionPropertyMapping.CreateDefault(), CancellationToken.None);

        PublishQueueItem item = Assert.Single(items);
        Assert.Equal("커피문 머그컵", item.ProductName);
        Assert.Equal("따뜻한 아침을 위한 머그컵입니다.", item.CopyText);

        // A large product number must not be rendered in exponent notation.
        Assert.Equal("987654321", item.OriginProductNoRaw);
    }

    [Fact]
    public async Task SendAsync_RetriesOnRateLimitThenSucceeds()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenSequence(HttpMethod.Post, "/query",
            () => MockHttpMessageHandler.JsonResponse(
                """{ "code": "rate_limited", "message": "too many" }""", HttpStatusCode.TooManyRequests),
            () => MockHttpMessageHandler.JsonResponse("""{ "results": [], "has_more": false }"""));

        IReadOnlyList<PublishQueueItem> items = await client.GetQueueAsync(
            BuildSchema(), NotionPropertyMapping.CreateDefault(), CancellationToken.None);

        Assert.Empty(items);
        Assert.Equal(2, handler.CountFor(HttpMethod.Post, "/query"));
    }

    [Fact]
    public async Task SendAsync_ValidationError_DoesNotRetry()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenJson(HttpMethod.Post, "/query",
            """{ "code": "validation_error", "message": "속성이 올바르지 않습니다" }""",
            HttpStatusCode.BadRequest);

        StoreSyncException exception = await Assert.ThrowsAsync<StoreSyncException>(
            () => client.GetQueueAsync(BuildSchema(), NotionPropertyMapping.CreateDefault(), CancellationToken.None));

        Assert.Equal(SyncErrorCode.BadRequest, exception.Code);
        Assert.Equal("validation_error", exception.ApiErrorCode);
        Assert.Equal(1, handler.CountFor(HttpMethod.Post, "/query"));
    }

    [Fact]
    public async Task SendAsync_Unauthorized_IsClassifiedAsAuthenticationFailure()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenJson(HttpMethod.Get, "users/me",
            """{ "code": "unauthorized", "message": "API token is invalid." }""",
            HttpStatusCode.Unauthorized);

        NotionConnectionTestResult result = await client.TestConnectionAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("토큰", result.KoreanMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSchemaAsync_ParsesPropertiesAndStatusOptions()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenJson(HttpMethod.Get, $"data_sources/{DataSourceId}", """
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "title": [ { "plain_text": "상품 관리" } ],
              "properties": {
                "상품명": { "id": "title", "type": "title", "title": {} },
                "원고 상태": {
                  "id": "abcd", "type": "status",
                  "status": { "options": [ { "name": "작성 중" }, { "name": "검수 완료" } ] }
                },
                "스토어 반영 요청": { "id": "efgh", "type": "checkbox", "checkbox": {} },
                "지원하지 않는 속성": { "id": "ijkl", "type": "rollup", "rollup": {} }
              }
            }
            """);

        NotionSchema schema = await client.GetSchemaAsync(DataSourceId, CancellationToken.None);

        Assert.Equal("상품 관리", schema.Title);
        Assert.Equal(4, schema.Properties.Count);
        Assert.Equal(NotionPropertyType.Title, schema.Find("상품명")!.Type);
        Assert.Equal(NotionPropertyType.Unsupported, schema.Find("지원하지 않는 속성")!.Type);

        NotionPropertyDefinition status = schema.Find("원고 상태")!;
        Assert.True(status.HasOption("검수 완료"));
        Assert.False(status.HasOption("없는 값"));
    }

    [Fact]
    public async Task UpdatePageAsync_SendsAPatchToThePageEndpoint()
    {
        (NotionClient client, MockHttpMessageHandler handler) = CreateClient();

        handler.WhenJson(HttpMethod.Patch, "pages/page-1", """{ "id": "page-1" }""");

        await client.UpdatePageAsync(
            "page-1",
            NotionQueryBuilder.BuildClaimUpdate(BuildSchema(), NotionPropertyMapping.CreateDefault()),
            CancellationToken.None);

        RecordedRequest request = Assert.Single(handler.RequestsFor(HttpMethod.Patch, "pages/page-1"));
        Assert.Contains("처리 중", request.Body, StringComparison.Ordinal);
    }
}
