using System.Security.Cryptography;
using System.Text;

namespace CoffeeMoon.StoreSync.Core.Hashing;

/// <summary>
/// Produces the stable content hashes used for idempotency and post-update verification.
/// Normalization must be deterministic across runs and machines, because a hash mismatch
/// is what stops the application from publishing the same copy twice.
/// </summary>
public static class ContentHasher
{
    /// <summary>
    /// Normalizes text for hashing: unifies line endings, strips trailing whitespace on each
    /// line, collapses runs of blank lines to a single blank line, and trims the result.
    /// Unicode is normalized to form C so that visually identical Korean text hashes equally.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string unified = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                             .Replace('\r', '\n');

        string[] rawLines = unified.Split('\n');
        var lines = new List<string>(rawLines.Length);
        int consecutiveBlank = 0;

        foreach (string rawLine in rawLines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                consecutiveBlank++;
                if (consecutiveBlank > 1)
                {
                    continue;
                }
            }
            else
            {
                consecutiveBlank = 0;
            }

            lines.Add(line);
        }

        string joined = string.Join("\n", lines).Trim('\n');
        return joined.Normalize(NormalizationForm.FormC);
    }

    /// <summary>Returns the lowercase hexadecimal SHA-256 hash of the normalized text.</summary>
    public static string ComputeNormalizedSha256(string? text)
    {
        string normalized = Normalize(text);
        return ComputeSha256(normalized);
    }

    /// <summary>Returns the lowercase hexadecimal SHA-256 hash of the exact input string.</summary>
    public static string ComputeSha256(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>
    /// Compares two hashes without leaking timing information. Hash equality gates publishing,
    /// so it is treated as a security-relevant comparison.
    /// </summary>
    public static bool HashesEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        if (left.Length != right.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(left.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(right.ToLowerInvariant()));
    }
}
