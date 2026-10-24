using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Notion;
using CoffeeMoon.StoreSync.Core.Retry;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Http;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Notion;

/// <summary>Supplies the Notion integration token, read fresh from the secret store.</summary>
public interface INotionCredentialProvider
{
    /// <summary>The stored integration token, or null when none is configured.</summary>
    string? GetToken();

    /// <summary>The Notion API version to send.</summary>
    string GetApiVersion();
}

/// <summary>
/// Notion client built on the current data-source API.
///
/// Uses <c>POST /v1/data_sources/{id}/query</c> rather than the older database query endpoint,
/// because a Notion database can now hold several data sources and the database endpoint no
/// longer describes the row set unambiguously.
/// </summary>
public sealed partial class NotionClient : INotionClient
{
    /// <summary>Notion API base address.</summary>
    public const string DefaultBaseAddress = "https://api.notion.com/v1/";

    private readonly HttpClient _httpClient;
    private readonly INotionCredentialProvider _credentialProvider;
    private readonly ILogger<NotionClient> _logger;
    private readonly BackoffPolicy _backoffPolicy;

    /// <summary>Initializes the client.</summary>
    public NotionClient(
        HttpClient httpClient,
        INotionCredentialProvider credentialProvider,
        ILogger<NotionClient> logger,
        BackoffPolicy? backoffPolicy = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _credentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _backoffPolicy = backoffPolicy ?? BackoffPolicy.Default;

        _httpClient.BaseAddress ??= new Uri(DefaultBaseAddress);

        if (_httpClient.Timeout == Timeout.InfiniteTimeSpan)
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(60);
        }
    }

    [GeneratedRegex("[0-9a-fA-F]{32}", RegexOptions.CultureInvariant)]
    private static partial Regex BareIdPattern();

    [GeneratedRegex(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.CultureInvariant)]
    private static partial Regex DashedIdPattern();

    /// <inheritdoc />
    public async Task<NotionConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            JsonObject? me = await SendAsync(HttpMethod.Get, "users/me", null, cancellationToken)
                .ConfigureAwait(false);

            string? name = me?["name"]?.GetValue<string>()
                ?? me?["bot"]?["owner"]?["user"]?["name"]?.GetValue<string>();

            return new NotionConnectionTestResult(
                true,
                string.IsNullOrWhiteSpace(name)
                    ? "Notion 연결에 성공했습니다."
                    : $"Notion 연결에 성공했습니다. 통합 이름: {name}",
                name);
        }
        catch (StoreSyncException exception)
        {
            _logger.LogWarning("Notion 연결 테스트 실패: {Code}", exception.Code);

            string message = exception.Code switch
            {
                SyncErrorCode.Unauthorized =>
                    "Notion 토큰이 올바르지 않습니다. 통합 토큰을 다시 확인해 주세요.",
                SyncErrorCode.ConfigurationMissing =>
                    "Notion 통합 토큰이 저장되어 있지 않습니다.",
                _ => $"Notion 연결에 실패했습니다. {exception.ToNotionErrorMessage()}",
            };

            return new NotionConnectionTestResult(false, message, null);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string DataSourceId, string Name)>> ResolveDataSourcesAsync(
        string databaseUrlOrId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseUrlOrId);

        string id = ExtractId(databaseUrlOrId)
            ?? throw new StoreSyncException(SyncErrorCode.ConfigurationMissing,
                detail: "Notion 데이터베이스 주소 또는 ID에서 식별자를 찾을 수 없습니다.");

        // The identifier may already be a data source id. Try it as a data source first so an
        // operator who pasted the value from this application's own settings is not blocked.
        try
        {
            JsonObject? dataSource = await SendAsync(
                HttpMethod.Get, $"data_sources/{id}", null, cancellationToken).ConfigureAwait(false);

            if (dataSource is not null)
            {
                return [(id, ReadPlainTitle(dataSource) ?? "데이터 소스")];
            }
        }
        catch (StoreSyncException exception) when (exception.Code is SyncErrorCode.BadRequest)
        {
            _logger.LogDebug("{Id}는 데이터 소스 ID가 아닙니다. 데이터베이스로 조회합니다.", id);
        }

        JsonObject? database = await SendAsync(
            HttpMethod.Get, $"databases/{id}", null, cancellationToken).ConfigureAwait(false)
            ?? throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                detail: "Notion 데이터베이스 조회 응답이 비어 있습니다.");

        var results = new List<(string DataSourceId, string Name)>();

        if (database["data_sources"] is JsonArray dataSources)
        {
            foreach (JsonNode? item in dataSources)
            {
                if (item is not JsonObject entry)
                {
                    continue;
                }

                string? dataSourceId = entry["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(dataSourceId))
                {
                    continue;
                }

                string name = entry["name"]?.GetValue<string>()
                    ?? ReadPlainTitle(database)
                    ?? "데이터 소스";

                results.Add((dataSourceId, name));
            }
        }

        if (results.Count == 0)
        {
            throw new StoreSyncException(SyncErrorCode.NotionSchemaInvalid,
                detail: "이 데이터베이스에서 데이터 소스를 찾을 수 없습니다. 통합이 데이터베이스에 연결(공유)되어 있는지 확인해 주세요.");
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<NotionSchema> GetSchemaAsync(string dataSourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataSourceId);

        JsonObject? response = await SendAsync(
            HttpMethod.Get, $"data_sources/{dataSourceId}", null, cancellationToken).ConfigureAwait(false)
            ?? throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                detail: "Notion 데이터 소스 조회 응답이 비어 있습니다.");

        var definitions = new List<NotionPropertyDefinition>();

        if (response["properties"] is JsonObject properties)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in properties)
            {
                if (pair.Value is not JsonObject property)
                {
                    continue;
                }

                string rawType = property["type"]?.GetValue<string>() ?? string.Empty;
                NotionPropertyType type = NotionPropertyRoles.ParseType(rawType);

                definitions.Add(new NotionPropertyDefinition(
                    pair.Key,
                    property["id"]?.GetValue<string>() ?? string.Empty,
                    type,
                    rawType,
                    ReadOptions(property, rawType)));
            }
        }

        _logger.LogInformation(
            "Notion 데이터 소스 스키마를 읽었습니다. 속성 {Count}개.", definitions.Count);

        return new NotionSchema(dataSourceId, ReadPlainTitle(response), definitions);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PublishQueueItem>> GetQueueAsync(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        JsonObject filter = NotionQueryBuilder.BuildQueueFilter(schema, mapping);
        return await QueryAllPagesAsync(schema, mapping, filter, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PublishQueueItem>> GetStaleProcessingItemsAsync(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(mapping);

        string statusName = mapping.GetRequiredName(NotionPropertyRole.PublishStatus);
        NotionPropertyDefinition definition = schema.Find(statusName)
            ?? throw new StoreSyncException(SyncErrorCode.NotionSchemaInvalid,
                detail: $"'{statusName}' 속성을 찾을 수 없습니다.");

        var filter = new JsonObject
        {
            ["property"] = statusName,
            [NotionPropertyRoles.ToApiTypeString(definition.Type)] = new JsonObject
            {
                ["equals"] = mapping.PublishStatusProcessing,
            },
        };

        return await QueryAllPagesAsync(schema, mapping, filter, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdatePageAsync(string pageId, JsonObject updateBody, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pageId);
        ArgumentNullException.ThrowIfNull(updateBody);

        await SendAsync(HttpMethod.Patch, $"pages/{pageId}", updateBody, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogDebug("Notion 페이지 {PageId}를 업데이트했습니다.", pageId);
    }

    /// <summary>
    /// Runs a query and follows the cursor until Notion reports there are no more results.
    /// Stopping after the first page would silently drop queued work once more than one hundred
    /// rows are waiting.
    /// </summary>
    private async Task<IReadOnlyList<PublishQueueItem>> QueryAllPagesAsync(
        NotionSchema schema,
        NotionPropertyMapping mapping,
        JsonObject filter,
        CancellationToken cancellationToken)
    {
        var items = new List<PublishQueueItem>();
        string? cursor = null;
        int pageCount = 0;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var body = new JsonObject
            {
                ["filter"] = filter.DeepClone(),
                ["page_size"] = NotionQueryBuilder.DefaultPageSize,
            };

            if (!string.IsNullOrWhiteSpace(cursor))
            {
                body["start_cursor"] = cursor;
            }

            JsonObject? response = await SendAsync(
                HttpMethod.Post,
                $"data_sources/{schema.DataSourceId}/query",
                body,
                cancellationToken).ConfigureAwait(false);

            if (response is null)
            {
                break;
            }

            if (response["results"] is JsonArray results)
            {
                foreach (JsonNode? node in results)
                {
                    if (node is JsonObject page && TryReadQueueItem(page, mapping, schema, out PublishQueueItem item))
                    {
                        items.Add(item);
                    }
                }
            }

            bool hasMore = response["has_more"]?.GetValue<bool>() ?? false;
            cursor = hasMore ? response["next_cursor"]?.GetValue<string>() : null;
            pageCount++;

            // Defensive bound: a server that always reports has_more would otherwise loop forever.
            if (pageCount > 200)
            {
                _logger.LogWarning("Notion 조회 페이지 수가 200을 넘어 중단했습니다. 조회된 항목 {Count}개.", items.Count);
                break;
            }
        }
        while (!string.IsNullOrWhiteSpace(cursor));

        return items;
    }

    private static bool TryReadQueueItem(
        JsonObject page,
        NotionPropertyMapping mapping,
        NotionSchema schema,
        out PublishQueueItem item)
    {
        item = null!;

        string? pageId = page["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(pageId))
        {
            return false;
        }

        if (page["properties"] is not JsonObject properties)
        {
            return false;
        }

        item = new PublishQueueItem
        {
            PageId = pageId,
            ProductName = ReadTitle(properties, mapping.GetName(NotionPropertyRole.ProductName)),
            CopyText = ReadRichText(properties, mapping.GetName(NotionPropertyRole.FinalCopy)),
            OriginProductNoRaw = ReadScalar(properties, mapping.GetName(NotionPropertyRole.OriginProductNumber), schema),
            ChannelProductNoRaw = ReadScalar(properties, mapping.GetName(NotionPropertyRole.ChannelProductNumber), schema),
            PublishedHash = ReadRichText(properties, mapping.GetName(NotionPropertyRole.PublishedHash)),
            PublishStatusValue = ReadStatus(properties, mapping.GetName(NotionPropertyRole.PublishStatus)),
            LastEditedAt = ReadTimestamp(page, "last_edited_time"),
        };

        return true;
    }

    private static string ReadTitle(JsonObject properties, string? propertyName)
    {
        if (propertyName is null || properties[propertyName] is not JsonObject property)
        {
            return string.Empty;
        }

        return NotionRichText.Concatenate(property["title"]);
    }

    private static string ReadRichText(JsonObject properties, string? propertyName)
    {
        if (propertyName is null || properties[propertyName] is not JsonObject property)
        {
            return string.Empty;
        }

        return NotionRichText.Concatenate(property["rich_text"]);
    }

    private static string? ReadStatus(JsonObject properties, string? propertyName)
    {
        if (propertyName is null || properties[propertyName] is not JsonObject property)
        {
            return null;
        }

        return property["status"]?["name"]?.GetValue<string>()
            ?? property["select"]?["name"]?.GetValue<string>();
    }

    /// <summary>
    /// Reads a value that may be stored either as a Notion number or as rich text, which is why
    /// both types are accepted for the product-number properties.
    /// </summary>
    private static string? ReadScalar(JsonObject properties, string? propertyName, NotionSchema schema)
    {
        if (propertyName is null || properties[propertyName] is not JsonObject property)
        {
            return null;
        }

        NotionPropertyType type = schema.Find(propertyName)?.Type ?? NotionPropertyType.Unsupported;

        if (type == NotionPropertyType.Number)
        {
            JsonNode? number = property["number"];
            if (number is null)
            {
                return null;
            }

            // Render through decimal so a large product number never acquires exponent notation.
            return number.GetValueKind() == JsonValueKind.Number
                && decimal.TryParse(number.ToJsonString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out decimal value)
                    ? value.ToString("0.############################", CultureInfo.InvariantCulture)
                    : number.ToString();
        }

        string text = NotionRichText.Concatenate(property["rich_text"]);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static DateTimeOffset? ReadTimestamp(JsonObject page, string member) =>
        page[member] is JsonValue value
            && value.TryGetValue(out string? text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
                ? parsed
                : null;

    private static List<string> ReadOptions(JsonObject property, string rawType)
    {
        if (property[rawType] is not JsonObject typeDetail)
        {
            return [];
        }

        if (typeDetail["options"] is not JsonArray options)
        {
            return [];
        }

        var names = new List<string>();
        foreach (JsonNode? option in options)
        {
            string? name = option?["name"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static string? ReadPlainTitle(JsonObject response)
    {
        if (response["title"] is JsonArray title)
        {
            string text = NotionRichText.Concatenate(title);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        if (response["name"] is JsonValue name && name.TryGetValue(out string? nameText))
        {
            return nameText;
        }

        return null;
    }

    /// <summary>
    /// Extracts a 32-character Notion identifier from a URL, a dashed UUID or a bare id.
    /// A Notion database URL carries the id as the last path segment before any query string, and
    /// may also carry a <c>?v=</c> view id that must not be mistaken for it.
    /// </summary>
    public static string? ExtractId(string input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);

        string candidate = input.Trim();

        // Strip a query string first so a view id cannot win the match.
        int queryIndex = candidate.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            candidate = candidate[..queryIndex];
        }

        Match dashed = DashedIdPattern().Match(candidate);
        if (dashed.Success)
        {
            return dashed.Value.ToLowerInvariant();
        }

        // Use the last bare match: a Notion URL contains the workspace slug before the id.
        MatchCollection bare = BareIdPattern().Matches(candidate);
        if (bare.Count > 0)
        {
            string value = bare[^1].Value.ToLowerInvariant();
            return $"{value[..8]}-{value[8..12]}-{value[12..16]}-{value[16..20]}-{value[20..]}";
        }

        return null;
    }

    /// <summary>
    /// Sends a request with the integration token, honouring Notion's rate-limit response.
    /// Notion supplies Retry-After on 429 and expects the client to wait rather than retry
    /// immediately.
    /// </summary>
    private async Task<JsonObject?> SendAsync(
        HttpMethod method,
        string relativeUrl,
        JsonObject? body,
        CancellationToken cancellationToken)
    {
        string token = _credentialProvider.GetToken()
            ?? throw new StoreSyncException(SyncErrorCode.ConfigurationMissing,
                detail: "Notion 통합 토큰이 저장되어 있지 않습니다.");

        int attempt = 0;

        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();

            using var request = new HttpRequestMessage(method, relativeUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("Notion-Version", _credentialProvider.GetApiVersion());
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (body is not null)
            {
                request.Content = new StringContent(body.ToRequestBody(), Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                if (!_backoffPolicy.ShouldRetry(attempt))
                {
                    throw new StoreSyncException(SyncErrorCode.NetworkError,
                        detail: "Notion에 연결하지 못했습니다.",
                        innerException: exception);
                }

                TimeSpan wait = _backoffPolicy.GetDelay(attempt);
                _logger.LogWarning(exception,
                    "Notion 연결 실패로 {Delay}초 후 재시도합니다. (시도 {Attempt}/{Max})",
                    (int)wait.TotalSeconds, attempt, _backoffPolicy.MaxAttempts);

                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return string.IsNullOrWhiteSpace(content) ? null : JsonNode.Parse(content) as JsonObject;
                }

                (SyncErrorCode code, string? apiCode, string? message) = ClassifyNotionError(
                    (int)response.StatusCode, content);

                _logger.LogWarning(
                    "Notion API 오류. 상태 {Status}, 코드 {ApiCode}, 응답 {Body}",
                    (int)response.StatusCode,
                    apiCode ?? "(없음)",
                    SecretRedactor.RedactAndTruncate(content, 600));

                if (code.IsTransient() && _backoffPolicy.ShouldRetry(attempt))
                {
                    TimeSpan wait = _backoffPolicy.GetDelay(attempt, ReadRetryAfter(response));
                    _logger.LogWarning(
                        "Notion 일시 오류로 {Delay}초 후 재시도합니다. (시도 {Attempt}/{Max})",
                        (int)wait.TotalSeconds, attempt, _backoffPolicy.MaxAttempts);

                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new StoreSyncException(code, apiCode, message,
                    httpStatusCode: (int)response.StatusCode);
            }
        }
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            return delta;
        }

        if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            TimeSpan until = date - DateTimeOffset.UtcNow;
            return until > TimeSpan.Zero ? until : null;
        }

        return null;
    }

    private static (SyncErrorCode Code, string? ApiCode, string? Message) ClassifyNotionError(
        int statusCode,
        string? body)
    {
        string? apiCode = null;
        string? message = null;

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject error)
                {
                    apiCode = error["code"]?.GetValue<string>();
                    message = error["message"]?.GetValue<string>();
                }
            }
            catch (JsonException)
            {
                message = SecretRedactor.RedactAndTruncate(body, 300);
            }
        }

        SyncErrorCode code = statusCode switch
        {
            401 => SyncErrorCode.Unauthorized,
            403 => SyncErrorCode.Unauthorized,
            404 => SyncErrorCode.BadRequest,
            400 or 409 or 422 => SyncErrorCode.BadRequest,
            429 => SyncErrorCode.RateLimited,
            >= 500 => SyncErrorCode.UnknownError,
            _ => SyncErrorCode.UnknownError,
        };

        // Notion signals a validation failure with a code rather than a distinct status.
        if (apiCode is "validation_error" or "object_not_found" or "invalid_request")
        {
            code = SyncErrorCode.BadRequest;
        }
        else if (apiCode is "unauthorized" or "restricted_resource")
        {
            code = SyncErrorCode.Unauthorized;
        }
        else if (apiCode is "rate_limited")
        {
            code = SyncErrorCode.RateLimited;
        }

        return (code, apiCode, SecretRedactor.Redact(message));
    }
}
