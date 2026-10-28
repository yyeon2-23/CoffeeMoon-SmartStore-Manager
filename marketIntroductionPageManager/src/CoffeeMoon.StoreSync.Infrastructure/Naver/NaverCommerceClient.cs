using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Naver;
using CoffeeMoon.StoreSync.Core.Retry;
using CoffeeMoon.StoreSync.Infrastructure.Http;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Naver;

/// <summary>Supplies the credentials the Naver client needs, read fresh from the secret store.</summary>
public interface INaverCredentialProvider
{
    /// <summary>Client id, client secret and optional seller account id.</summary>
    (string ClientId, string ClientSecret, string? SellerAccountId) GetCredentials();
}

/// <summary>
/// Naver Commerce API client.
///
/// Responsibilities kept deliberately narrow: authenticate, read, and send an already-validated
/// update. It performs no safety checks on the payload it is given, because the safety decision
/// belongs to the orchestrator where the operator's settings and the diff guard live.
/// </summary>
public sealed class NaverCommerceClient : INaverCommerceClient, IDisposable
{
    /// <summary>Naver Commerce API base address.</summary>
    public const string DefaultBaseAddress = "https://api.commerce.naver.com/external/";

    private const string TokenPath = "v1/oauth2/token";
    private const string OriginProductPath = "v2/products/origin-products/";
    private const string ChannelProductPath = "v2/products/channel-products/";
    private const string ProductImageUploadPath = "v1/product-images/upload";

    /// <summary>Multipart field name Naver requires for every uploaded image.</summary>
    public const string ImageUploadFieldName = "imageFiles";

    /// <summary>Documented token lifetime.</summary>
    public static readonly TimeSpan OfficialTokenLifetime = TimeSpan.FromSeconds(10800);

    /// <summary>Margin applied before expiry so a token is never used at the moment it lapses.</summary>
    public static readonly TimeSpan TokenRenewalMargin = TimeSpan.FromMinutes(5);

    private readonly HttpClient _httpClient;
    private readonly INaverSignatureGenerator _signatureGenerator;
    private readonly INaverCredentialProvider _credentialProvider;
    private readonly IClock _clock;
    private readonly ILogger<NaverCommerceClient> _logger;
    private readonly BackoffPolicy _backoffPolicy;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    /// <summary>Initializes the client.</summary>
    public NaverCommerceClient(
        HttpClient httpClient,
        INaverSignatureGenerator signatureGenerator,
        INaverCredentialProvider credentialProvider,
        IClock clock,
        ILogger<NaverCommerceClient> logger,
        BackoffPolicy? backoffPolicy = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _signatureGenerator = signatureGenerator ?? throw new ArgumentNullException(nameof(signatureGenerator));
        _credentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _backoffPolicy = backoffPolicy ?? BackoffPolicy.Default;

        if (_httpClient.BaseAddress is null)
        {
            _httpClient.BaseAddress = new Uri(DefaultBaseAddress);
        }

        if (_httpClient.Timeout == Timeout.InfiniteTimeSpan)
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(60);
        }
    }

    /// <inheritdoc />
    public void InvalidateToken()
    {
        _accessToken = null;
        _accessTokenExpiresAt = DateTimeOffset.MinValue;
    }

    /// <inheritdoc />
    public async Task<NaverConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            InvalidateToken();
            TimeSpan lifetime = await IssueTokenAsync(cancellationToken).ConfigureAwait(false);

            return new NaverConnectionTestResult(
                true,
                $"네이버 커머스 API 인증에 성공했습니다. 토큰 유효 시간 {(int)lifetime.TotalSeconds}초.",
                false,
                lifetime);
        }
        catch (StoreSyncException exception)
        {
            bool ipError = exception.Code == SyncErrorCode.IpNotAllowed;
            string message = ipError
                ? SyncErrorCode.IpNotAllowed.ToKoreanMessage()
                : $"네이버 커머스 API 연결에 실패했습니다. {exception.ToNotionErrorMessage()}";

            _logger.LogWarning("네이버 연결 테스트 실패: {Code} {ApiCode}", exception.Code, exception.ApiErrorCode);
            return new NaverConnectionTestResult(false, message, ipError, null);
        }
    }

    /// <inheritdoc />
    public async Task<JsonObject> GetOriginProductAsync(
        ProductNumber originProductNo,
        CancellationToken cancellationToken)
    {
        if (!originProductNo.HasValue)
        {
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid,
                detail: "원상품 번호가 지정되지 않았습니다.");
        }

        return await SendJsonAsync(
            HttpMethod.Get,
            OriginProductPath + originProductNo.Value,
            content: null,
            cancellationToken).ConfigureAwait(false)
            ?? throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                detail: "원상품 조회 응답이 비어 있습니다.");
    }

    /// <inheritdoc />
    public async Task<JsonObject> GetChannelProductAsync(
        ProductNumber channelProductNo,
        CancellationToken cancellationToken)
    {
        if (!channelProductNo.HasValue)
        {
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid,
                detail: "채널 상품 번호가 지정되지 않았습니다.");
        }

        return await SendJsonAsync(
            HttpMethod.Get,
            ChannelProductPath + channelProductNo.Value,
            content: null,
            cancellationToken).ConfigureAwait(false)
            ?? throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                detail: "채널 상품 조회 응답이 비어 있습니다.");
    }

    /// <inheritdoc />
    public async Task UpdateOriginProductAsync(
        ProductNumber originProductNo,
        JsonObject updateRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(updateRequest);

        if (!originProductNo.HasValue)
        {
            throw new StoreSyncException(SyncErrorCode.ProductNumberInvalid,
                detail: "원상품 번호가 지정되지 않았습니다.");
        }

        _logger.LogInformation("상품 {OriginProductNo} 수정 요청을 전송합니다.", originProductNo.Value);

        await SendJsonAsync(
            HttpMethod.Put,
            OriginProductPath + originProductNo.Value,
            updateRequest,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> UploadProductImagesAsync(
        IReadOnlyList<DetailImageFile> images,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(images);

        if (images.Count == 0)
        {
            return [];
        }

        if (images.Count > CopyImageResolver.MaxFilesPerUpload
            || images.Sum(static image => image.Content.LongLength) > CopyImageResolver.MaxBytesPerUpload)
        {
            throw new ArgumentException("이미지 업로드 한 번에 10장, 10MB 미만까지만 보낼 수 있습니다.", nameof(images));
        }

        _logger.LogInformation("상세페이지 이미지 {Count}장을 업로드합니다.", images.Count);

        JsonObject? response = await SendAsync(
            HttpMethod.Post,
            ProductImageUploadPath,
            () => BuildImageUploadContent(images),
            cancellationToken).ConfigureAwait(false);

        if (response?["images"] is not JsonArray uploaded)
        {
            throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                detail: "이미지 업로드 응답에 images 항목이 없습니다.");
        }

        var urls = new List<string>(uploaded.Count);
        foreach (JsonNode? entry in uploaded)
        {
            string? url = entry is JsonObject image && image["url"] is JsonValue value
                && value.TryGetValue(out string? text)
                ? text
                : null;

            if (string.IsNullOrWhiteSpace(url))
            {
                throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                    detail: "이미지 업로드 응답에 주소가 비어 있는 항목이 있습니다.");
            }

            urls.Add(url);
        }

        return urls;
    }

    /// <summary>
    /// Builds the multipart body. Every part is named <c>imageFiles</c> with quoted parameters
    /// and an ASCII file name (hash + extension), and no RFC 5987 <c>filename*</c> parameter,
    /// because the server's handling of encoded names is undocumented. Each part carries the
    /// content type detected from the file's bytes, as Naver requires.
    /// </summary>
    public static MultipartFormDataContent BuildImageUploadContent(IReadOnlyList<DetailImageFile> images)
    {
        ArgumentNullException.ThrowIfNull(images);

        var content = new MultipartFormDataContent();
        foreach (DetailImageFile image in images)
        {
            var part = new ByteArrayContent(image.Content);
            part.Headers.ContentType = new MediaTypeHeaderValue(image.ContentType);
            part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = "\"" + ImageUploadFieldName + "\"",
                FileName = "\"" + image.Sha256[..16] + image.Extension + "\"",
            };

            content.Add(part);
        }

        return content;
    }

    /// <summary>
    /// Sends a request, adding the bearer token and applying the documented recovery behaviour:
    /// one token refresh and one retry on 401, bounded backoff on transient failures, and no
    /// retry at all on a validation failure.
    /// </summary>
    private Task<JsonObject?> SendJsonAsync(
        HttpMethod method,
        string relativeUrl,
        JsonObject? content,
        CancellationToken cancellationToken) =>
        SendAsync(
            method,
            relativeUrl,
            content is null
                ? static () => null
                : () => new StringContent(content.ToRequestBody(), Encoding.UTF8, "application/json"),
            cancellationToken);

    /// <summary>
    /// Sends one request with token refresh and retries. The body is rebuilt from
    /// <paramref name="contentFactory"/> for every attempt because an HTTP content can be sent once.
    /// </summary>
    private async Task<JsonObject?> SendAsync(
        HttpMethod method,
        string relativeUrl,
        Func<HttpContent?> contentFactory,
        CancellationToken cancellationToken)
    {
        bool refreshedOnce = false;
        int attempt = 0;

        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();

            string token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(method, relativeUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            request.Content = contentFactory();

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                StoreSyncException networkFailure = new(
                    SyncErrorCode.NetworkError,
                    detail: "네이버 API에 연결하지 못했습니다.",
                    innerException: exception);

                if (!_backoffPolicy.ShouldRetry(attempt))
                {
                    throw networkFailure;
                }

                // A PUT that failed at the transport layer may still have been applied. Retrying
                // is safe only because the orchestrator journals PutSent before calling this and
                // re-verifies instead of re-sending after a restart; within one call the request
                // is idempotent because it carries the complete desired state.
                TimeSpan wait = _backoffPolicy.GetDelay(attempt);
                _logger.LogWarning(exception,
                    "네이버 API 연결 실패로 {Delay}초 후 재시도합니다. (시도 {Attempt}/{Max})",
                    (int)wait.TotalSeconds, attempt, _backoffPolicy.MaxAttempts);

                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return ParseJsonObject(body);
                }

                NaverErrorInfo error = NaverErrorClassifier.Classify((int)response.StatusCode, body);
                _logger.LogWarning(
                    "네이버 API 오류. 상태 {Status}, 코드 {ApiCode}, 분류 {Classification}, 응답 {Body}",
                    (int)response.StatusCode,
                    error.ApiErrorCode ?? "(없음)",
                    error.Code,
                    SecretRedactor.RedactAndTruncate(body, 600));

                if (error.Code == SyncErrorCode.Unauthorized && !refreshedOnce)
                {
                    // Exactly one refresh-and-retry, as documented. A second failure is a real
                    // credential problem and must surface rather than loop.
                    refreshedOnce = true;
                    InvalidateToken();
                    _logger.LogInformation("액세스 토큰을 갱신하고 한 번 다시 시도합니다.");
                    continue;
                }

                if (error.Code.IsTransient() && _backoffPolicy.ShouldRetry(attempt))
                {
                    TimeSpan wait = _backoffPolicy.GetDelay(attempt, ReadRetryAfter(response));
                    _logger.LogWarning(
                        "네이버 API 일시 오류로 {Delay}초 후 재시도합니다. (시도 {Attempt}/{Max})",
                        (int)wait.TotalSeconds, attempt, _backoffPolicy.MaxAttempts);

                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw error.ToException((int)response.StatusCode);
            }
        }
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        if (retryAfter.Delta is TimeSpan delta)
        {
            return delta;
        }

        if (retryAfter.Date is DateTimeOffset date)
        {
            TimeSpan until = date - DateTimeOffset.UtcNow;
            return until > TimeSpan.Zero ? until : null;
        }

        return null;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_accessToken is { Length: > 0 } cached && _clock.UtcNow < _accessTokenExpiresAt)
        {
            return cached;
        }

        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check inside the gate: a concurrent caller may have refreshed it already.
            if (_accessToken is { Length: > 0 } refreshed && _clock.UtcNow < _accessTokenExpiresAt)
            {
                return refreshed;
            }

            await IssueTokenAsync(cancellationToken).ConfigureAwait(false);
            return _accessToken
                ?? throw new StoreSyncException(SyncErrorCode.Unauthorized,
                    detail: "액세스 토큰을 발급받지 못했습니다.");
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<TimeSpan> IssueTokenAsync(CancellationToken cancellationToken)
    {
        (string clientId, string clientSecret, string? sellerAccountId) = _credentialProvider.GetCredentials();

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new StoreSyncException(SyncErrorCode.ConfigurationMissing,
                detail: "네이버 애플리케이션 ID 또는 시크릿이 저장되어 있지 않습니다.");
        }

        long timestamp = NaverSignatureGenerator.CurrentTimestampMilliseconds();
        string signature;
        try
        {
            signature = _signatureGenerator.CreateSignature(clientId, clientSecret, timestamp);
        }
        catch (Exception exception) when (exception is ArgumentException
            or FormatException
            or BCrypt.Net.SaltParseException)
        {
            throw new StoreSyncException(SyncErrorCode.ConfigurationMissing,
                detail: "애플리케이션 시크릿 형식이 올바르지 않아 전자서명을 만들 수 없습니다.",
                innerException: exception);
        }

        var parameters = new List<KeyValuePair<string, string>>(6)
        {
            new("client_id", clientId),
            new("timestamp", timestamp.ToString(CultureInfo.InvariantCulture)),
            new("client_secret_sign", signature),
            new("grant_type", "client_credentials"),
        };

        // SELF issues a token for the application's own seller account. SELLER is used when the
        // application acts for a specific seller account and requires that account id.
        if (string.IsNullOrWhiteSpace(sellerAccountId))
        {
            parameters.Add(new KeyValuePair<string, string>("type", "SELF"));
        }
        else
        {
            parameters.Add(new KeyValuePair<string, string>("type", "SELLER"));
            parameters.Add(new KeyValuePair<string, string>("account_id", sellerAccountId));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenPath)
        {
            Content = new FormUrlEncodedContent(parameters),
        };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            throw new StoreSyncException(SyncErrorCode.NetworkError,
                detail: "네이버 인증 서버에 연결하지 못했습니다.",
                innerException: exception);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                NaverErrorInfo error = NaverErrorClassifier.Classify((int)response.StatusCode, body);

                if (error.Code == SyncErrorCode.IpNotAllowed)
                {
                    _logger.LogError(
                        "네이버 API가 이 PC의 공용 IP를 허용하지 않습니다. ({ApiCode})",
                        error.ApiErrorCode ?? NaverErrorClassifier.IpNotAllowedCode);
                }

                throw error.ToException((int)response.StatusCode);
            }

            JsonObject? payload = ParseJsonObject(body);
            string? token = payload?["access_token"]?.GetValue<string>();

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                    detail: "인증 응답에 access_token이 없습니다.",
                    httpStatusCode: (int)response.StatusCode);
            }

            TimeSpan lifetime = ReadExpiresIn(payload) ?? OfficialTokenLifetime;

            _accessToken = token;

            // Renew a little early; a token that expires mid-request would surface as a
            // confusing authentication error rather than a refresh.
            TimeSpan usable = lifetime - TokenRenewalMargin;
            if (usable <= TimeSpan.Zero)
            {
                usable = lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromMinutes(1);
            }

            _accessTokenExpiresAt = _clock.UtcNow + usable;

            _logger.LogInformation(
                "네이버 액세스 토큰을 발급받았습니다. 유효 시간 {Seconds}초, 갱신 예정 {ExpiresAt:u}.",
                (int)lifetime.TotalSeconds, _accessTokenExpiresAt);

            return lifetime;
        }
    }

    private static TimeSpan? ReadExpiresIn(JsonObject? payload)
    {
        if (payload?["expires_in"] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out long seconds) && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (value.TryGetValue(out string? text)
            && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
            && parsed > 0)
        {
            return TimeSpan.FromSeconds(parsed);
        }

        return null;
    }

    private static JsonObject? ParseJsonObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException exception)
        {
            throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                detail: "네이버 API 응답을 JSON으로 해석할 수 없습니다.",
                innerException: exception);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _tokenGate.Dispose();
}
