using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace CoffeeMoon.StoreSync.Core.Naver;

/// <summary>
/// A Naver product number. Stored as a normalized digit string rather than a numeric type
/// because Naver numbers are identifiers, not quantities, and must never be reformatted with
/// a thousands separator or exponent notation on their way into a URL.
/// </summary>
public readonly record struct ProductNumber
{
    private ProductNumber(string value) => Value = value;

    /// <summary>Normalized digit string.</summary>
    public string Value { get; }

    /// <summary>True when this instance holds a usable number.</summary>
    public bool HasValue => !string.IsNullOrEmpty(Value);

    /// <summary>Maximum digits accepted; comfortably above any real Naver product number.</summary>
    public const int MaxDigits = 19;

    /// <summary>
    /// Parses a product number from free-form Notion input.
    /// Accepts a plain number, a number formatted with separators or a decimal that is exactly
    /// integral, and rejects everything else rather than guessing.
    /// </summary>
    public static bool TryParse(string? raw, out ProductNumber number, [NotNullWhen(false)] out string? koreanError)
    {
        number = default;
        koreanError = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            koreanError = "상품 번호가 비어 있습니다.";
            return false;
        }

        string trimmed = raw.Trim();

        // Notion number properties round-trip as "12345" or "12345.0"; both are acceptable.
        if (trimmed.Contains('.', StringComparison.Ordinal))
        {
            if (!decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal asDecimal))
            {
                koreanError = $"상품 번호 '{trimmed}'을(를) 숫자로 해석할 수 없습니다.";
                return false;
            }

            if (asDecimal != Math.Truncate(asDecimal))
            {
                koreanError = $"상품 번호 '{trimmed}'에 소수점이 있습니다. 정수만 사용할 수 있습니다.";
                return false;
            }

            trimmed = Math.Truncate(asDecimal).ToString("0", CultureInfo.InvariantCulture);
        }
        else
        {
            // Strip thousands separators and whitespace an operator may have pasted in.
            trimmed = trimmed.Replace(",", string.Empty, StringComparison.Ordinal)
                             .Replace(" ", string.Empty, StringComparison.Ordinal)
                             .Replace("_", string.Empty, StringComparison.Ordinal);
        }

        if (trimmed.StartsWith('-'))
        {
            koreanError = "상품 번호는 음수일 수 없습니다.";
            return false;
        }

        if (trimmed.Length == 0)
        {
            koreanError = "상품 번호가 비어 있습니다.";
            return false;
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiDigit(c))
            {
                koreanError = $"상품 번호 '{raw.Trim()}'에 숫자가 아닌 문자가 있습니다.";
                return false;
            }
        }

        string normalized = trimmed.TrimStart('0');
        if (normalized.Length == 0)
        {
            koreanError = "상품 번호가 0입니다.";
            return false;
        }

        if (normalized.Length > MaxDigits)
        {
            koreanError = $"상품 번호가 너무 깁니다. ({normalized.Length}자리)";
            return false;
        }

        number = new ProductNumber(normalized);
        return true;
    }

    /// <summary>Parses a product number or throws.</summary>
    public static ProductNumber Parse(string? raw) =>
        TryParse(raw, out ProductNumber number, out string? error)
            ? number
            : throw new FormatException(error);

    /// <summary>Returns the normalized digit string.</summary>
    public override string ToString() => Value;

    /// <summary>Implicitly exposes the normalized digit string.</summary>
    public static implicit operator string(ProductNumber number) => number.Value;
}
