using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CoffeeMoon.StoreSync.Infrastructure.Http;

/// <summary>
/// JSON serialization settings shared by the API clients.
///
/// The relaxed encoder writes Korean text as UTF-8 rather than as \uXXXX escapes. Both are valid
/// JSON, but escaping every Korean character inflates a request roughly six-fold, which matters for
/// a product description or a rich-text property near Notion's 200,000 character ceiling. It also
/// keeps logged request bodies readable. "Unsafe" here refers to HTML-embedding contexts; these
/// payloads are sent as an application/json body, never interpolated into markup.
/// </summary>
public static class ApiJson
{
    /// <summary>Options used when writing request bodies.</summary>
    public static JsonSerializerOptions RequestOptions { get; } = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>Serializes a node for use as an HTTP request body.</summary>
    public static string ToRequestBody(this JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.ToJsonString(RequestOptions);
    }
}
