using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Naver;
using CoffeeMoon.StoreSync.Core.Retry;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using CoffeeMoon.StoreSync.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>Naver Commerce authentication, token caching, error handling and product resolution.</summary>
public class NaverClientTests
{
    private const string TokenPath = "/v1/oauth2/token";
    private const string OriginPath = "/v2/products/origin-products/";
    private const string ChannelPath = "/v2/products/channel-products/";

    private static string TokenResponse(string token = "test-access-token", int expiresIn = 10800) =>
        $$"""{ "access_token": "{{token}}", "expires_in": {{expiresIn}}, "token_type": "Bearer" }""";

    private static string ProductResponse(string detailContent = "<p>원래 내용</p>") =>
        $$"""
        {
          "originProduct": {
            "name": "테스트 상품",
            "detailContent": "{{detailContent}}",
            "salePrice": 19000,
            "stockQuantity": 5
          },
          "smartstoreChannelProduct": { "channelProductNo": 555000111 }
        }
        """;

    private static (NaverCommerceClient Client, MockHttpMessageHandler Handler, FakeClock Clock, StubCredentialProvider Credentials)
        CreateClient()
    {
        var handler = new MockHttpMessageHandler();
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(NaverCommerceClient.DefaultBaseAddress),
        };

        var clock = new FakeClock();
        var credentials = new StubCredentialProvider();

        var client = new NaverCommerceClient(
            httpClient,
            new NaverSignatureGenerator(),
            credentials,
            clock,
            NullLogger<NaverCommerceClient>.Instance,
            new BackoffPolicy(3, TimeSpan.Zero, TimeSpan.Zero, 0));

        return (client, handler, clock, credentials);
    }

    // ---------- token issuance ----------

    [Fact]
    public async Task TokenRequest_SendsTheDocumentedFormParameters()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());

        NaverConnectionTestResult result = await client.TestConnectionAsync(CancellationToken.None);

        Assert.True(result.Succeeded);

        RecordedRequest request = Assert.Single(handler.RequestsFor(HttpMethod.Post, TokenPath));
        Assert.Contains("grant_type=client_credentials", request.Body, StringComparison.Ordinal);
        Assert.Contains("client_id=testClientId1234", request.Body, StringComparison.Ordinal);
        Assert.Contains("client_secret_sign=", request.Body, StringComparison.Ordinal);
        Assert.Contains("timestamp=", request.Body, StringComparison.Ordinal);
        Assert.Contains("type=SELF", request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("account_id", request.Body, StringComparison.Ordinal);

        // The raw client secret must never be transmitted; only the signature derived from it.
        Assert.DoesNotContain("2a%2404", request.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TokenRequest_WithSellerAccount_UsesSellerType()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, StubCredentialProvider credentials) = CreateClient();
        credentials.SellerAccountId = "seller_account_01";
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());

        await client.TestConnectionAsync(CancellationToken.None);

        RecordedRequest request = Assert.Single(handler.RequestsFor(HttpMethod.Post, TokenPath));
        Assert.Contains("type=SELLER", request.Body, StringComparison.Ordinal);
        Assert.Contains("account_id=seller_account_01", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokenRequest_ReportsTheDocumentedLifetime()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse(expiresIn: 10800));

        NaverConnectionTestResult result = await client.TestConnectionAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(10800), result.ExpiresIn);
        Assert.Equal(NaverCommerceClient.OfficialTokenLifetime, result.ExpiresIn);
    }

    [Fact]
    public async Task MissingCredentials_AreReportedAsConfigurationMissing()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, StubCredentialProvider credentials) = CreateClient();
        credentials.ClientId = string.Empty;
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());

        NaverConnectionTestResult result = await client.TestConnectionAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Requests);
    }

    // ---------- token caching ----------

    [Fact]
    public async Task AccessToken_IsCachedAcrossRequests()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());
        handler.WhenJson(HttpMethod.Get, OriginPath, ProductResponse());

        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);
        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);
        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);

        // One token for three product reads.
        Assert.Equal(1, handler.CountFor(HttpMethod.Post, TokenPath));
        Assert.Equal(3, handler.CountFor(HttpMethod.Get, OriginPath));
    }

    [Fact]
    public async Task AccessToken_IsRenewedShortlyBeforeExpiry()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, FakeClock clock, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());
        handler.WhenJson(HttpMethod.Get, OriginPath, ProductResponse());

        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);
        Assert.Equal(1, handler.CountFor(HttpMethod.Post, TokenPath));

        // Still inside the usable window: no renewal.
        clock.Advance(NaverCommerceClient.OfficialTokenLifetime
            - NaverCommerceClient.TokenRenewalMargin
            - TimeSpan.FromMinutes(1));

        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);
        Assert.Equal(1, handler.CountFor(HttpMethod.Post, TokenPath));

        // Past the renewal margin: a new token is issued.
        clock.Advance(TimeSpan.FromMinutes(2));

        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);
        Assert.Equal(2, handler.CountFor(HttpMethod.Post, TokenPath));
    }

    [Fact]
    public async Task InvalidateToken_ForcesReauthentication()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());
        handler.WhenJson(HttpMethod.Get, OriginPath, ProductResponse());

        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);
        client.InvalidateToken();
        await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);

        Assert.Equal(2, handler.CountFor(HttpMethod.Post, TokenPath));
    }

    [Fact]
    public async Task Unauthorized_RefreshesTokenOnceAndRetriesOnce()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());

        handler.WhenSequence(HttpMethod.Get, OriginPath,
            () => MockHttpMessageHandler.JsonResponse(
                """{ "code": "UNAUTHORIZED", "message": "invalid token" }""", HttpStatusCode.Unauthorized),
            () => MockHttpMessageHandler.JsonResponse(ProductResponse()));

        JsonObject product = await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);

        Assert.NotNull(product["originProduct"]);
        Assert.Equal(2, handler.CountFor(HttpMethod.Get, OriginPath));
        // The first token plus exactly one refresh.
        Assert.Equal(2, handler.CountFor(HttpMethod.Post, TokenPath));
    }

    [Fact]
    public async Task Unauthorized_Twice_StopsWithAnAuthenticationError()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());
        handler.WhenJson(HttpMethod.Get, OriginPath,
            """{ "code": "UNAUTHORIZED", "message": "invalid token" }""", HttpStatusCode.Unauthorized);

        StoreSyncException exception = await Assert.ThrowsAsync<StoreSyncException>(
            () => client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None));

        Assert.Equal(SyncErrorCode.Unauthorized, exception.Code);
        // Exactly one retry: no infinite refresh loop.
        Assert.Equal(2, handler.CountFor(HttpMethod.Get, OriginPath));
    }

    // ---------- error handling ----------

    [Fact]
    public async Task IpNotAllowed_IsClassifiedAndSurfacedWithGuidance()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();

        handler.WhenJson(HttpMethod.Post, TokenPath,
            """{ "code": "GW.IP_NOT_ALLOWED", "message": "Not allowed IP address", "traceId": "trace-1" }""",
            HttpStatusCode.Forbidden);

        NaverConnectionTestResult result = await client.TestConnectionAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.True(result.IsIpNotAllowed);
        Assert.Contains("공용 IP", result.KoreanMessage, StringComparison.Ordinal);

        // The IP failure must not be retried: it cannot succeed without human action.
        Assert.Equal(1, handler.CountFor(HttpMethod.Post, TokenPath));
    }

    [Fact]
    public async Task RateLimit_IsRetriedWithBackoff()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());

        handler.WhenSequence(HttpMethod.Get, OriginPath,
            () => MockHttpMessageHandler.JsonResponse(
                """{ "code": "GW.RATE_LIMIT", "message": "too many requests" }""",
                HttpStatusCode.TooManyRequests),
            () => MockHttpMessageHandler.JsonResponse(ProductResponse()));

        JsonObject product = await client.GetOriginProductAsync(ProductNumber.Parse("1000"), CancellationToken.None);

        Assert.NotNull(product);
        Assert.Equal(2, handler.CountFor(HttpMethod.Get, OriginPath));
    }

    [Fact]
    public async Task BadRequest_IsNotRetriedAndKeepsInvalidInputs()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());

        handler.WhenJson(HttpMethod.Put, OriginPath, """
            {
              "code": "COMMON.INVALID_REQUEST",
              "message": "요청이 올바르지 않습니다",
              "traceId": "trace-9",
              "invalidInputs": [
                { "name": "originProduct.detailContent", "message": "길이 초과", "type": "LENGTH" }
              ]
            }
            """, HttpStatusCode.BadRequest);

        StoreSyncException exception = await Assert.ThrowsAsync<StoreSyncException>(
            () => client.UpdateOriginProductAsync(
                ProductNumber.Parse("1000"),
                JsonNode.Parse(ProductResponse())!.AsObject(),
                CancellationToken.None));

        Assert.Equal(SyncErrorCode.BadRequest, exception.Code);
        Assert.Equal("trace-9", exception.TraceId);
        Assert.Contains("invalidInputs", exception.Detail, StringComparison.Ordinal);
        Assert.Contains("originProduct.detailContent", exception.Detail, StringComparison.Ordinal);

        // Never retried: a repeat would fail identically.
        Assert.Equal(1, handler.CountFor(HttpMethod.Put, OriginPath));
    }

    [Fact]
    public async Task UpdateOriginProduct_SendsAPutWithTheCompleteBody()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());
        handler.WhenJson(HttpMethod.Put, OriginPath, """{ "originProductNo": 1000 }""");

        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(JsonNode.Parse(ProductResponse()));
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        await client.UpdateOriginProductAsync(ProductNumber.Parse("1000"), proposed, CancellationToken.None);

        RecordedRequest request = Assert.Single(handler.RequestsFor(HttpMethod.Put, OriginPath));
        Assert.Contains("/v2/products/origin-products/1000", request.Path, StringComparison.Ordinal);

        JsonObject sent = JsonNode.Parse(request.Body)!.AsObject();
        Assert.Equal("<p>새 내용</p>", OriginProductPayload.ReadDetailContent(sent));
        // Unrelated values travel with the request unchanged.
        Assert.Equal(19000, sent["originProduct"]!["salePrice"]!.GetValue<int>());
        Assert.NotNull(sent["smartstoreChannelProduct"]);
    }

    // ---------- error classification ----------

    [Theory]
    [InlineData(403, "GW.IP_NOT_ALLOWED", SyncErrorCode.IpNotAllowed)]
    [InlineData(401, "GW.IP_NOT_ALLOWED", SyncErrorCode.IpNotAllowed)]
    [InlineData(429, "GW.RATE_LIMIT", SyncErrorCode.RateLimited)]
    [InlineData(429, null, SyncErrorCode.RateLimited)]
    [InlineData(401, "UNAUTHORIZED", SyncErrorCode.Unauthorized)]
    [InlineData(401, null, SyncErrorCode.Unauthorized)]
    [InlineData(400, "COMMON.INVALID_REQUEST", SyncErrorCode.BadRequest)]
    [InlineData(404, null, SyncErrorCode.BadRequest)]
    [InlineData(500, null, SyncErrorCode.UnknownError)]
    [InlineData(503, null, SyncErrorCode.UnknownError)]
    public void ClassifyCode_MapsStatusAndErrorCode(int status, string? apiCode, SyncErrorCode expected) =>
        Assert.Equal(expected, NaverErrorClassifier.ClassifyCode(status, apiCode));

    [Fact]
    public void Classify_ErrorCodeWinsOverHttpStatus()
    {
        // Naver returns the IP error under more than one status; the code is authoritative.
        NaverErrorInfo info = NaverErrorClassifier.Classify(
            401, """{ "code": "GW.IP_NOT_ALLOWED", "message": "nope" }""");

        Assert.Equal(SyncErrorCode.IpNotAllowed, info.Code);
    }

    [Fact]
    public void Classify_NonJsonBody_StillProducesAUsefulError()
    {
        NaverErrorInfo info = NaverErrorClassifier.Classify(502, "<html>Bad Gateway</html>");

        Assert.Equal(SyncErrorCode.UnknownError, info.Code);
        Assert.Contains("Bad Gateway", info.ApiMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void IpNotAllowed_HaltsAllPublishingAndIsNotTransient()
    {
        Assert.True(SyncErrorCode.IpNotAllowed.StopsAllPublishing());
        Assert.False(SyncErrorCode.IpNotAllowed.IsTransient());
        Assert.True(SyncErrorCode.IpNotAllowed.DeservesNotification());
    }

    [Fact]
    public void TransientClassification_MatchesTheDocumentedPolicy()
    {
        Assert.True(SyncErrorCode.RateLimited.IsTransient());
        Assert.True(SyncErrorCode.NetworkError.IsTransient());
        Assert.False(SyncErrorCode.BadRequest.IsTransient());
        Assert.False(SyncErrorCode.ForbiddenFieldChange.IsTransient());
        Assert.False(SyncErrorCode.TemplateRebaseRequired.IsTransient());
        Assert.False(SyncErrorCode.EmptyCopy.IsTransient());
    }

    [Fact]
    public void ToNotionErrorMessage_CombinesKoreanTextWithTheOriginalCode()
    {
        var exception = new StoreSyncException(
            SyncErrorCode.IpNotAllowed, "GW.IP_NOT_ALLOWED", "Not allowed IP", null, 403, "trace-1");

        string message = exception.ToNotionErrorMessage();

        Assert.Contains("공용 IP", message, StringComparison.Ordinal);
        Assert.Contains("GW.IP_NOT_ALLOWED", message, StringComparison.Ordinal);
        Assert.Contains("HTTP 403", message, StringComparison.Ordinal);
        Assert.Contains("trace-1", message, StringComparison.Ordinal);
    }

    // ---------- product number resolution ----------

    [Theory]
    [InlineData("1000", "1000")]
    [InlineData(" 1000 ", "1000")]
    [InlineData("1,234,567", "1234567")]
    [InlineData("1000.0", "1000")]
    [InlineData("0001000", "1000")]
    public void ProductNumber_ParsesAcceptableForms(string raw, string expected)
    {
        Assert.True(ProductNumber.TryParse(raw, out ProductNumber number, out _));
        Assert.Equal(expected, number.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1000abc")]
    [InlineData("-1000")]
    [InlineData("1000.5")]
    [InlineData("0")]
    [InlineData("12345678901234567890123")]
    public void ProductNumber_RejectsUnusableForms(string? raw)
    {
        Assert.False(ProductNumber.TryParse(raw, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ProductNumber_LargeValue_IsNotRenderedInExponentNotation()
    {
        Assert.True(ProductNumber.TryParse("9007199254740993", out ProductNumber number, out _));
        Assert.Equal("9007199254740993", number.Value);
        Assert.DoesNotContain("E", number.Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryResolveOriginProductNo_ReadsTheTopLevelValue()
    {
        JsonNode response = JsonNode.Parse("""{ "originProductNo": 42424242, "channelProducts": [] }""")!;

        Assert.True(OriginProductPayload.TryResolveOriginProductNo(response, out ProductNumber number));
        Assert.Equal("42424242", number.Value);
    }

    [Fact]
    public void TryResolveOriginProductNo_ReadsAStringValue()
    {
        JsonNode response = JsonNode.Parse("""{ "originProductNo": "42424242" }""")!;

        Assert.True(OriginProductPayload.TryResolveOriginProductNo(response, out ProductNumber number));
        Assert.Equal("42424242", number.Value);
    }

    [Fact]
    public void TryResolveOriginProductNo_WhenAbsent_Fails()
    {
        JsonNode response = JsonNode.Parse("""{ "channelProducts": [] }""")!;

        Assert.False(OriginProductPayload.TryResolveOriginProductNo(response, out _));
    }

    [Fact]
    public async Task GetChannelProductAsync_UsesTheChannelEndpoint()
    {
        (NaverCommerceClient client, MockHttpMessageHandler handler, _, _) = CreateClient();
        handler.WhenJson(HttpMethod.Post, TokenPath, TokenResponse());
        handler.WhenJson(HttpMethod.Get, ChannelPath, """{ "originProductNo": 777 }""");

        JsonObject response = await client.GetChannelProductAsync(
            ProductNumber.Parse("555000111"), CancellationToken.None);

        Assert.True(OriginProductPayload.TryResolveOriginProductNo(response, out ProductNumber origin));
        Assert.Equal("777", origin.Value);

        RecordedRequest request = Assert.Single(handler.RequestsFor(HttpMethod.Get, ChannelPath));
        Assert.Contains("/v2/products/channel-products/555000111", request.Path, StringComparison.Ordinal);
    }

    // ---------- backoff ----------

    [Fact]
    public void Backoff_DoublesUpToTheCeiling()
    {
        var policy = new BackoffPolicy(6, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), 0);

        Assert.Equal(TimeSpan.FromSeconds(2), policy.GetDelayWithoutJitter(1));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.GetDelayWithoutJitter(2));
        Assert.Equal(TimeSpan.FromSeconds(8), policy.GetDelayWithoutJitter(3));
        Assert.Equal(TimeSpan.FromSeconds(16), policy.GetDelayWithoutJitter(4));
        Assert.Equal(TimeSpan.FromSeconds(20), policy.GetDelayWithoutJitter(5));
        Assert.Equal(TimeSpan.FromSeconds(20), policy.GetDelayWithoutJitter(20));
    }

    [Fact]
    public void Backoff_ShouldRetry_StopsAtMaxAttempts()
    {
        var policy = new BackoffPolicy(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), 0);

        Assert.True(policy.ShouldRetry(1));
        Assert.True(policy.ShouldRetry(2));
        Assert.False(policy.ShouldRetry(3));
        Assert.False(policy.ShouldRetry(99));
    }

    [Fact]
    public void Backoff_JitterStaysWithinTheConfiguredBand()
    {
        var policy = new BackoffPolicy(5, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), 0.25);
        var random = new Random(12345);

        for (int i = 0; i < 200; i++)
        {
            TimeSpan delay = policy.GetDelay(1, null, random);
            Assert.InRange(delay.TotalSeconds, 7.5, 12.5);
        }
    }

    [Fact]
    public void Backoff_RetryAfterHintWinsButIsCapped()
    {
        var policy = new BackoffPolicy(5, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), 0.25);

        Assert.Equal(TimeSpan.FromSeconds(7), policy.GetDelay(1, TimeSpan.FromSeconds(7)));
        Assert.Equal(TimeSpan.FromSeconds(30), policy.GetDelay(1, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Backoff_RejectsInvalidConfiguration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new BackoffPolicy(0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new BackoffPolicy(3, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new BackoffPolicy(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), 1.5));
    }
}
