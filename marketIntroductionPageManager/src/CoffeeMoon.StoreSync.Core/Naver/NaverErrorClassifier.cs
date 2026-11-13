using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Errors;

namespace CoffeeMoon.StoreSync.Core.Naver;

/// <summary>Parsed Naver Commerce error response.</summary>
/// <param name="Code">Classification used by the pipeline.</param>
/// <param name="ApiErrorCode">Naver error code such as <c>GW.IP_NOT_ALLOWED</c>.</param>
/// <param name="ApiMessage">Naver message text.</param>
/// <param name="TraceId">Naver trace identifier.</param>
/// <param name="InvalidInputs">Flattened invalidInputs detail, when supplied.</param>
public readonly record struct NaverErrorInfo(
    SyncErrorCode Code,
    string? ApiErrorCode,
    string? ApiMessage,
    string? TraceId,
    string? InvalidInputs)
{
    /// <summary>Converts the parsed error into the exception the pipeline propagates.</summary>
    public StoreSyncException ToException(int httpStatusCode, Exception? innerException = null) =>
        new(Code, ApiErrorCode, ApiMessage, InvalidInputs, httpStatusCode, TraceId, innerException);
}

/// <summary>
/// Maps Naver Commerce error responses onto pipeline error codes.
///
/// Classification is by error code first and HTTP status second: Naver returns
/// <c>GW.IP_NOT_ALLOWED</c> with more than one status depending on the gateway path, and treating
/// it as a generic authorization failure would send the operator looking at their credentials
/// instead of their registered IP address.
/// </summary>
public static class NaverErrorClassifier
{
    /// <summary>Naver's error code for a caller IP that is not registered in the API Center.</summary>
    public const string IpNotAllowedCode = "GW.IP_NOT_ALLOWED";

    /// <summary>Naver's error code for exceeding the call rate limit.</summary>
    public const string RateLimitCode = "GW.RATE_LIMIT";

    /// <summary>Parses an error response body and HTTP status into a classified error.</summary>
    /// <param name="httpStatusCode">HTTP status of the failing response.</param>
    /// <param name="responseBody">Raw response body; may be empty or non-JSON.</param>
    public static NaverErrorInfo Classify(int httpStatusCode, string? responseBody)
    {
        string? apiErrorCode = null;
        string? apiMessage = null;
        string? traceId = null;
        string? invalidInputs = null;

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                if (JsonNode.Parse(responseBody) is JsonObject error)
                {
                    apiErrorCode = ReadString(error, "code") ?? ReadString(error, "errorCode");
                    apiMessage = ReadString(error, "message") ?? ReadString(error, "errorMessage");
                    traceId = ReadString(error, "traceId");
                    invalidInputs = FlattenInvalidInputs(error["invalidInputs"]);
                }
            }
            catch (JsonException)
            {
                // A non-JSON error body is still useful; keep a bounded excerpt as the message.
                apiMessage = Excerpt(responseBody);
            }
        }

        SyncErrorCode code = ClassifyCode(httpStatusCode, apiErrorCode);
        return new NaverErrorInfo(code, apiErrorCode, apiMessage, traceId, invalidInputs);
    }

    /// <summary>Classifies from an error code and HTTP status alone.</summary>
    public static SyncErrorCode ClassifyCode(int httpStatusCode, string? apiErrorCode)
    {
        if (!string.IsNullOrWhiteSpace(apiErrorCode))
        {
            string upper = apiErrorCode.ToUpperInvariant();

            if (upper.Contains("IP_NOT_ALLOWED", StringComparison.Ordinal))
            {
                return SyncErrorCode.IpNotAllowed;
            }

            if (upper.Contains("RATE_LIMIT", StringComparison.Ordinal)
                || upper.Contains("TOO_MANY", StringComparison.Ordinal)
                || upper.Contains("QUOTA", StringComparison.Ordinal))
            {
                return SyncErrorCode.RateLimited;
            }

            if (upper.Contains("UNAUTHORIZED", StringComparison.Ordinal)
                || upper.Contains("INVALID_TOKEN", StringComparison.Ordinal)
                || upper.Contains("EXPIRED_TOKEN", StringComparison.Ordinal)
                || upper.Contains("INVALID_CLIENT", StringComparison.Ordinal)
                || upper.Contains("AUTH", StringComparison.Ordinal))
            {
                return SyncErrorCode.Unauthorized;
            }
        }

        return httpStatusCode switch
        {
            400 or 404 or 405 or 409 or 415 or 422 => SyncErrorCode.BadRequest,
            401 or 403 => SyncErrorCode.Unauthorized,
            429 => SyncErrorCode.RateLimited,
            >= 500 => SyncErrorCode.UnknownError,
            _ => SyncErrorCode.UnknownError,
        };
    }

    private static string? ReadString(JsonObject owner, string member) =>
        owner.TryGetPropertyValue(member, out JsonNode? node)
            && node is JsonValue value
            && value.TryGetValue(out string? text)
            && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;

    /// <summary>
    /// Flattens Naver's invalidInputs array into one readable line so the operator sees which
    /// field the API objected to without having to open the log file.
    /// </summary>
    public static string? FlattenInvalidInputs(JsonNode? invalidInputs)
    {
        if (invalidInputs is not JsonArray array || array.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject entry)
            {
                continue;
            }

            string? name = ReadString(entry, "name");
            string? message = ReadString(entry, "message");
            string? type = ReadString(entry, "type");

            var pieces = new List<string>(3);
            if (name is not null)
            {
                pieces.Add(name);
            }

            if (type is not null)
            {
                pieces.Add($"({type})");
            }

            if (message is not null)
            {
                pieces.Add(message);
            }

            if (pieces.Count > 0)
            {
                parts.Add(string.Join(' ', pieces));
            }
        }

        return parts.Count == 0 ? null : $"invalidInputs: {string.Join("; ", parts)}";
    }

    private static string Excerpt(string body)
    {
        const int limit = 300;
        var builder = new StringBuilder(Math.Min(body.Length, limit));

        foreach (char c in body.AsSpan(0, Math.Min(body.Length, limit)))
        {
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        string excerpt = builder.ToString().Trim();
        return body.Length > limit ? excerpt + "..." : excerpt;
    }
}
