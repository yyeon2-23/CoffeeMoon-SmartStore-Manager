using System.Globalization;
using System.Text.Json.Nodes;

namespace CoffeeMoon.StoreSync.Core.Diffing;

/// <summary>How a value changed between two JSON documents.</summary>
public enum JsonDifferenceKind
{
    /// <summary>The property or element exists only in the proposed document.</summary>
    Added,

    /// <summary>The property or element exists only in the original document.</summary>
    Removed,

    /// <summary>The value exists in both documents but differs.</summary>
    Modified,
}

/// <summary>A single structural difference between two JSON documents.</summary>
/// <param name="Path">Dotted path such as <c>originProduct.detailContent</c>.</param>
/// <param name="Kind">Whether the value was added, removed or modified.</param>
/// <param name="OriginalValue">Compact rendering of the original value, or null.</param>
/// <param name="ProposedValue">Compact rendering of the proposed value, or null.</param>
public readonly record struct JsonDifference(
    string Path,
    JsonDifferenceKind Kind,
    string? OriginalValue,
    string? ProposedValue)
{
    /// <summary>Short description suitable for logs and the diff preview window.</summary>
    public override string ToString() => Kind switch
    {
        JsonDifferenceKind.Added => $"+ {Path} = {Truncate(ProposedValue)}",
        JsonDifferenceKind.Removed => $"- {Path} (was {Truncate(OriginalValue)})",
        _ => $"~ {Path}: {Truncate(OriginalValue)} -> {Truncate(ProposedValue)}",
    };

    private static string Truncate(string? value)
    {
        if (value is null)
        {
            return "null";
        }

        const int limit = 120;
        return value.Length <= limit ? value : string.Concat(value.AsSpan(0, limit), "...");
    }
}

/// <summary>
/// Structural deep comparison of two JSON documents.
/// This is the mechanism that proves a proposed Naver update touches nothing but the approved
/// field, so it must report every difference rather than only the ones it expects.
/// </summary>
public static class JsonDeepDiff
{
    /// <summary>Compares two JSON documents and returns every difference, ordered by path.</summary>
    public static IReadOnlyList<JsonDifference> Compare(JsonNode? original, JsonNode? proposed)
    {
        var differences = new List<JsonDifference>();
        CompareNodes(string.Empty, original, proposed, differences);
        differences.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));
        return differences;
    }

    private static void CompareNodes(string path, JsonNode? original, JsonNode? proposed, List<JsonDifference> differences)
    {
        if (original is null && proposed is null)
        {
            return;
        }

        if (original is null)
        {
            differences.Add(new JsonDifference(path, JsonDifferenceKind.Added, null, Render(proposed)));
            return;
        }

        if (proposed is null)
        {
            differences.Add(new JsonDifference(path, JsonDifferenceKind.Removed, Render(original), null));
            return;
        }

        switch (original)
        {
            case JsonObject originalObject when proposed is JsonObject proposedObject:
                CompareObjects(path, originalObject, proposedObject, differences);
                return;

            case JsonArray originalArray when proposed is JsonArray proposedArray:
                CompareArrays(path, originalArray, proposedArray, differences);
                return;

            case JsonObject or JsonArray:
            case JsonValue when proposed is JsonObject or JsonArray:
                // Kind changed entirely (for example object replaced by string).
                differences.Add(new JsonDifference(path, JsonDifferenceKind.Modified, Render(original), Render(proposed)));
                return;

            default:
                CompareValues(path, original, proposed, differences);
                return;
        }
    }

    private static void CompareObjects(string path, JsonObject original, JsonObject proposed, List<JsonDifference> differences)
    {
        // Union of both key sets so removals are detected as well as additions.
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> pair in original)
        {
            keys.Add(pair.Key);
        }

        foreach (KeyValuePair<string, JsonNode?> pair in proposed)
        {
            keys.Add(pair.Key);
        }

        foreach (string key in keys)
        {
            string childPath = path.Length == 0 ? key : $"{path}.{key}";
            bool inOriginal = original.TryGetPropertyValue(key, out JsonNode? originalChild);
            bool inProposed = proposed.TryGetPropertyValue(key, out JsonNode? proposedChild);

            if (inOriginal && !inProposed)
            {
                differences.Add(new JsonDifference(childPath, JsonDifferenceKind.Removed, Render(originalChild), null));
                continue;
            }

            if (!inOriginal && inProposed)
            {
                differences.Add(new JsonDifference(childPath, JsonDifferenceKind.Added, null, Render(proposedChild)));
                continue;
            }

            CompareNodes(childPath, originalChild, proposedChild, differences);
        }
    }

    private static void CompareArrays(string path, JsonArray original, JsonArray proposed, List<JsonDifference> differences)
    {
        int shared = Math.Min(original.Count, proposed.Count);
        for (int i = 0; i < shared; i++)
        {
            CompareNodes($"{path}[{i}]", original[i], proposed[i], differences);
        }

        for (int i = shared; i < original.Count; i++)
        {
            differences.Add(new JsonDifference($"{path}[{i}]", JsonDifferenceKind.Removed, Render(original[i]), null));
        }

        for (int i = shared; i < proposed.Count; i++)
        {
            differences.Add(new JsonDifference($"{path}[{i}]", JsonDifferenceKind.Added, null, Render(proposed[i])));
        }
    }

    private static void CompareValues(string path, JsonNode original, JsonNode proposed, List<JsonDifference> differences)
    {
        string? originalText = Render(original);
        string? proposedText = Render(proposed);

        if (!string.Equals(originalText, proposedText, StringComparison.Ordinal))
        {
            differences.Add(new JsonDifference(path, JsonDifferenceKind.Modified, originalText, proposedText));
        }
    }

    /// <summary>
    /// Renders a node to a canonical string. Numbers are normalized so that 1 and 1.0 compare
    /// equal; a round-trip through Naver's JSON serializer must not look like a real change.
    /// </summary>
    private static string? Render(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;

            case JsonValue value:
                if (value.TryGetValue(out bool boolean))
                {
                    return boolean ? "true" : "false";
                }

                if (value.TryGetValue(out decimal number))
                {
                    return number.ToString("0.############################", CultureInfo.InvariantCulture);
                }

                if (value.TryGetValue(out double doubleNumber))
                {
                    return doubleNumber.ToString("R", CultureInfo.InvariantCulture);
                }

                if (value.TryGetValue(out string? text))
                {
                    return text;
                }

                return value.ToJsonString();

            default:
                return node.ToJsonString();
        }
    }
}
