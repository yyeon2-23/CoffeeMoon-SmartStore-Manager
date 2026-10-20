namespace CoffeeMoon.StoreSync.Core.Errors;

/// <summary>
/// Failure raised anywhere in the sync pipeline, carrying enough context to write a useful
/// Korean message plus the original API code into Notion.
/// </summary>
public sealed class StoreSyncException : Exception
{
    /// <summary>Initializes a new instance.</summary>
    public StoreSyncException(
        SyncErrorCode code,
        string? apiErrorCode = null,
        string? apiMessage = null,
        string? detail = null,
        int? httpStatusCode = null,
        string? traceId = null,
        Exception? innerException = null)
        : base(BuildMessage(code, apiErrorCode, apiMessage), innerException)
    {
        Code = code;
        ApiErrorCode = apiErrorCode;
        ApiMessage = apiMessage;
        Detail = detail;
        HttpStatusCode = httpStatusCode;
        TraceId = traceId;
    }

    /// <summary>Initializes a new instance with only a code.</summary>
    public StoreSyncException()
        : this(SyncErrorCode.UnknownError)
    {
    }

    /// <summary>Initializes a new instance with a plain message.</summary>
    public StoreSyncException(string message)
        : base(message) => Code = SyncErrorCode.UnknownError;

    /// <summary>Initializes a new instance with a plain message and inner exception.</summary>
    public StoreSyncException(string message, Exception innerException)
        : base(message, innerException) => Code = SyncErrorCode.UnknownError;

    /// <summary>Classification of the failure.</summary>
    public SyncErrorCode Code { get; }

    /// <summary>Original API error code such as <c>GW.IP_NOT_ALLOWED</c>.</summary>
    public string? ApiErrorCode { get; }

    /// <summary>Original API message, already redacted of secrets.</summary>
    public string? ApiMessage { get; }

    /// <summary>Extra detail such as invalidInputs content or a forbidden diff path list.</summary>
    public string? Detail { get; }

    /// <summary>HTTP status code when the failure came from an HTTP response.</summary>
    public int? HttpStatusCode { get; }

    /// <summary>Naver trace identifier, useful when contacting Naver support.</summary>
    public string? TraceId { get; }

    /// <summary>True when a bounded retry is appropriate.</summary>
    public bool IsTransient => Code.IsTransient();

    /// <summary>
    /// Message written to the Notion error property: a Korean explanation followed by the
    /// original API error code so the operator can search Naver's documentation.
    /// </summary>
    public string ToNotionErrorMessage()
    {
        string korean = Code.ToKoreanMessage();
        var parts = new List<string>(4);

        if (korean.Length > 0)
        {
            parts.Add(korean);
        }

        if (!string.IsNullOrWhiteSpace(Detail))
        {
            parts.Add(Detail);
        }

        var technical = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(ApiErrorCode))
        {
            technical.Add(ApiErrorCode);
        }

        if (HttpStatusCode is int status)
        {
            technical.Add($"HTTP {status}");
        }

        if (!string.IsNullOrWhiteSpace(ApiMessage))
        {
            technical.Add(ApiMessage);
        }

        if (!string.IsNullOrWhiteSpace(TraceId))
        {
            technical.Add($"traceId={TraceId}");
        }

        if (technical.Count > 0)
        {
            parts.Add($"[{string.Join(" | ", technical)}]");
        }

        return string.Join(" ", parts);
    }

    private static string BuildMessage(SyncErrorCode code, string? apiErrorCode, string? apiMessage)
    {
        var parts = new List<string>(3) { code.ToString() };
        if (!string.IsNullOrWhiteSpace(apiErrorCode))
        {
            parts.Add(apiErrorCode);
        }

        if (!string.IsNullOrWhiteSpace(apiMessage))
        {
            parts.Add(apiMessage);
        }

        return string.Join(": ", parts);
    }
}
