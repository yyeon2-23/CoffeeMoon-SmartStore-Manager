using System.Globalization;
using System.Text.Json.Nodes;

namespace CoffeeMoon.StoreSync.Core.Notion;

/// <summary>
/// Reads and writes Notion rich-text arrays.
/// Notion splits long text into fragments arbitrarily, so reading must concatenate every
/// fragment; writing must re-split within Notion's per-item and per-array limits.
/// </summary>
public static class NotionRichText
{
    /// <summary>Maximum characters Notion accepts in a single rich-text item.</summary>
    public const int MaxCharactersPerItem = 2000;

    /// <summary>Maximum rich-text items Notion accepts in one property value.</summary>
    public const int MaxItemsPerProperty = 100;

    /// <summary>Effective maximum characters for one rich-text property.</summary>
    public const int MaxCharactersPerProperty = MaxCharactersPerItem * MaxItemsPerProperty;

    /// <summary>
    /// Concatenates every fragment of a rich-text array into one string.
    /// <c>plain_text</c> is preferred because it already resolves mentions and equations;
    /// <c>text.content</c> is the fallback for payloads that omit it.
    /// </summary>
    public static string Concatenate(JsonNode? richTextArray)
    {
        if (richTextArray is not JsonArray array || array.Count == 0)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject fragment)
            {
                continue;
            }

            if (fragment.TryGetPropertyValue("plain_text", out JsonNode? plainText)
                && plainText is JsonValue plainValue
                && plainValue.TryGetValue(out string? plain)
                && plain is not null)
            {
                builder.Append(plain);
                continue;
            }

            if (fragment.TryGetPropertyValue("text", out JsonNode? text)
                && text is JsonObject textObject
                && textObject.TryGetPropertyValue("content", out JsonNode? content)
                && content is JsonValue contentValue
                && contentValue.TryGetValue(out string? contentText)
                && contentText is not null)
            {
                builder.Append(contentText);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Splits text into chunks Notion will accept, never breaking a surrogate pair or a
    /// combining sequence. Korean text with emoji would otherwise be corrupted at the boundary.
    /// </summary>
    public static IReadOnlyList<string> SplitIntoChunks(
        string? text,
        int maxCharactersPerItem = MaxCharactersPerItem,
        int maxItems = MaxItemsPerProperty)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCharactersPerItem, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxItems, 1);

        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var chunks = new List<string>();
        var current = new System.Text.StringBuilder(Math.Min(text.Length, maxCharactersPerItem));

        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            string element = (string)enumerator.Current;

            // A single text element longer than the limit cannot be placed anywhere without
            // splitting it; emit it on its own so the content is preserved rather than dropped.
            if (element.Length > maxCharactersPerItem)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }

                chunks.Add(element);
                if (chunks.Count >= maxItems)
                {
                    return TrimToLimit(chunks, maxItems);
                }

                continue;
            }

            if (current.Length + element.Length > maxCharactersPerItem)
            {
                chunks.Add(current.ToString());
                current.Clear();

                if (chunks.Count >= maxItems)
                {
                    return TrimToLimit(chunks, maxItems);
                }
            }

            current.Append(element);
        }

        if (current.Length > 0)
        {
            chunks.Add(current.ToString());
        }

        return TrimToLimit(chunks, maxItems);
    }

    private static List<string> TrimToLimit(List<string> chunks, int maxItems)
    {
        if (chunks.Count <= maxItems)
        {
            return chunks;
        }

        chunks.RemoveRange(maxItems, chunks.Count - maxItems);
        return chunks;
    }

    /// <summary>Builds a rich-text array suitable for a page update.</summary>
    public static JsonArray BuildRichTextArray(string? text)
    {
        var array = new JsonArray();
        foreach (string chunk in SplitIntoChunks(text))
        {
            array.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = new JsonObject { ["content"] = chunk },
            });
        }

        return array;
    }

    /// <summary>
    /// Shortens text so it fits in one rich-text property, appending an ellipsis marker when
    /// truncation happens. Used for error messages, which can be long API payloads.
    /// </summary>
    public static string Truncate(string? text, int maxCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCharacters, 1);

        if (string.IsNullOrEmpty(text) || text.Length <= maxCharacters)
        {
            return text ?? string.Empty;
        }

        const string marker = "...";
        if (maxCharacters <= marker.Length)
        {
            return text[..maxCharacters];
        }

        int cut = maxCharacters - marker.Length;

        // Do not cut in the middle of a surrogate pair.
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), marker);
    }
}
