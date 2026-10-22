using System.Text.RegularExpressions;

namespace CoffeeMoon.StoreSync.Infrastructure.Http;

/// <summary>
/// Removes credentials from any text that may reach a log file, the UI or a Notion error property.
///
/// This runs on every logged response body and error message. It is a safety net rather than the
/// primary control: the clients never log request bodies that contain credentials in the first
/// place, but an API error message can quote back the value that was sent.
/// </summary>
public static partial class SecretRedactor
{
    /// <summary>Text substituted for a removed secret.</summary>
    public const string Placeholder = "[REDACTED]";

    [GeneratedRegex(
        """(?i)\b(authorization)\s*[:=]\s*("?)(bearer\s+)?[A-Za-z0-9._\-+/=]{8,}\2""",
        RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderPattern();

    [GeneratedRegex(
        """(?i)"?(client_secret_sign|client_secret|clientSecret|access_token|accessToken|refresh_token|notion_token|notionToken|token|password|secret)"?\s*[:=]\s*"?([^"'\s,;}&]{4,})"?""",
        RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecretPattern();

    // Notion internal integration tokens are recognizable on their own and must never appear
    // in a log even if they are not attached to a labelled field.
    [GeneratedRegex("""(?i)\b(ntn|secret)_[A-Za-z0-9]{20,}""", RegexOptions.CultureInvariant)]
    private static partial Regex NotionTokenPattern();

    // A bcrypt salt or hash, which is the shape of a Naver client secret.
    [GeneratedRegex("""\$2[abxy]?\$\d{2}\$[A-Za-z0-9./]{20,}""", RegexOptions.CultureInvariant)]
    private static partial Regex BcryptPattern();

    /// <summary>Redacts every recognizable credential in the text.</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        string result = AuthorizationHeaderPattern().Replace(text, $"$1: {Placeholder}");
        result = NamedSecretPattern().Replace(result, $"$1={Placeholder}");
        result = NotionTokenPattern().Replace(result, Placeholder);
        result = BcryptPattern().Replace(result, Placeholder);

        return result;
    }

    /// <summary>
    /// Redacts the text and additionally removes the exact credential values in use, which
    /// catches any value whose shape the patterns above do not recognize.
    /// </summary>
    public static string Redact(string? text, params ReadOnlySpan<string?> knownSecrets)
    {
        string result = Redact(text);
        if (result.Length == 0)
        {
            return result;
        }

        foreach (string? secret in knownSecrets)
        {
            // Short values would match far too much ordinary text to replace safely.
            if (string.IsNullOrWhiteSpace(secret) || secret.Length < 8)
            {
                continue;
            }

            result = result.Replace(secret, Placeholder, StringComparison.Ordinal);
        }

        return result;
    }

    /// <summary>
    /// Truncates a response body to a bounded excerpt after redaction, so a large error payload
    /// cannot fill the log directory.
    /// </summary>
    public static string RedactAndTruncate(string? text, int maxLength = 2000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 16);

        string redacted = Redact(text);
        return redacted.Length <= maxLength
            ? redacted
            : string.Concat(redacted.AsSpan(0, maxLength), "...[생략]");
    }
}
