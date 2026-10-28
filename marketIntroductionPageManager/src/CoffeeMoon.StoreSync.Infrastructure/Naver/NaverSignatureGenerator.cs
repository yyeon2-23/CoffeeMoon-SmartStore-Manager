using System.Globalization;
using System.Text;

namespace CoffeeMoon.StoreSync.Infrastructure.Naver;

/// <summary>Generates the Naver Commerce <c>client_secret_sign</c> value.</summary>
public interface INaverSignatureGenerator
{
    /// <summary>Signs a client id for a given timestamp.</summary>
    string CreateSignature(string clientId, string clientSecret, long timestampMilliseconds);
}

/// <summary>
/// Implements the Naver Commerce electronic signature exactly as documented:
///
///   1. password = clientId + "_" + timestamp   (timestamp is Unix time in milliseconds)
///   2. hashed   = bcrypt(password, clientSecret)   -- the client secret IS the bcrypt salt
///   3. sign     = base64(UTF-8 bytes of the bcrypt hash string)
///
/// The client secret is issued by Naver already in bcrypt salt form (for example
/// <c>$2a$04$...</c>), which is why it can be passed straight in as the salt. No part of this is
/// approximated: a wrong encoding step produces a signature Naver rejects with an authentication
/// error that looks identical to a wrong secret.
/// </summary>
public sealed class NaverSignatureGenerator : INaverSignatureGenerator
{
    /// <inheritdoc />
    public string CreateSignature(string clientId, string clientSecret, long timestampMilliseconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampMilliseconds);

        string password = string.Concat(
            clientId,
            "_",
            timestampMilliseconds.ToString(CultureInfo.InvariantCulture));

        // BCrypt.Net's two-argument overload uses the supplied salt verbatim rather than
        // generating one, which is required here: the signature must be reproducible by Naver.
        string hashed = BCrypt.Net.BCrypt.HashPassword(password, clientSecret);

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(hashed));
    }

    /// <summary>Current Unix time in milliseconds, the value Naver expects in the request.</summary>
    public static long CurrentTimestampMilliseconds() =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// Validates the shape of a client secret before it is stored, so an operator who pastes the
    /// wrong field gets an immediate message instead of an opaque authentication failure later.
    /// </summary>
    public static bool LooksLikeValidClientSecret(string? clientSecret, out string koreanMessage)
    {
        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            koreanMessage = "애플리케이션 시크릿을 입력해 주세요.";
            return false;
        }

        string trimmed = clientSecret.Trim();

        // A bcrypt salt is "$2<variant>$<cost>$<22-character base64 salt>", 29 characters total.
        if (!trimmed.StartsWith("$2", StringComparison.Ordinal))
        {
            koreanMessage = "애플리케이션 시크릿 형식이 올바르지 않습니다. '$2'로 시작하는 값이어야 합니다.";
            return false;
        }

        string[] parts = trimmed.Split('$', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            koreanMessage = "애플리케이션 시크릿 형식이 올바르지 않습니다. 네이버 API 센터에서 발급받은 값을 그대로 붙여넣어 주세요.";
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cost)
            || cost is < 4 or > 31)
        {
            koreanMessage = "애플리케이션 시크릿의 작업 계수 값이 올바르지 않습니다.";
            return false;
        }

        if (parts[2].Length < 22)
        {
            koreanMessage = "애플리케이션 시크릿이 잘린 것으로 보입니다. 전체 값을 붙여넣어 주세요.";
            return false;
        }

        koreanMessage = "형식이 올바릅니다.";
        return true;
    }

    /// <summary>Validates the shape of a client id.</summary>
    public static bool LooksLikeValidClientId(string? clientId, out string koreanMessage)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            koreanMessage = "애플리케이션 ID를 입력해 주세요.";
            return false;
        }

        string trimmed = clientId.Trim();
        if (trimmed.Length < 8)
        {
            koreanMessage = "애플리케이션 ID가 너무 짧습니다.";
            return false;
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
            {
                koreanMessage = "애플리케이션 ID에 사용할 수 없는 문자가 있습니다.";
                return false;
            }
        }

        koreanMessage = "형식이 올바릅니다.";
        return true;
    }
}
