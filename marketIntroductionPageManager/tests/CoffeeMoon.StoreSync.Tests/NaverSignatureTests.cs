using System.Text;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>
/// Verifies the Naver Commerce electronic signature.
///
/// The documented algorithm is bcrypt(clientId + "_" + timestamp) using the client secret as the
/// salt, base64-encoded. These tests pin each of those three steps separately, because a mistake in
/// any one of them produces an authentication failure indistinguishable from a wrong secret.
/// </summary>
public class NaverSignatureTests
{
    // A syntactically valid bcrypt salt used only by this test suite. Not a real credential.
    private const string TestSalt = "$2a$04$abcdefghijklmnopqrstuv";
    private const string TestClientId = "testClientId1234";

    private readonly NaverSignatureGenerator _generator = new();

    [Fact]
    public void BCryptPrimitive_MatchesPublishedTestVector()
    {
        // Published jBCrypt / BCrypt.Net known-answer vector. If this fails, the bcrypt
        // implementation itself is wrong and no signature it produces can be trusted.
        const string password = "abc";
        const string salt = "$2a$06$If6bvum7DFjUnE9p2uDeDu";
        const string expected = "$2a$06$If6bvum7DFjUnE9p2uDeDu0YHzrHM6tf.iqN8.yx.jNN1ILEf7h0i";

        Assert.Equal(expected, BCrypt.Net.BCrypt.HashPassword(password, salt));
    }

    [Fact]
    public void CreateSignature_IsBase64OfBcryptHashOfClientIdUnderscoreTimestamp()
    {
        const long timestamp = 1_700_000_000_000;

        string signature = _generator.CreateSignature(TestClientId, TestSalt, timestamp);

        // Recompute the documented steps independently and compare.
        string expectedPassword = TestClientId + "_" + timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string expectedHash = BCrypt.Net.BCrypt.HashPassword(expectedPassword, TestSalt);
        string expectedSignature = Convert.ToBase64String(Encoding.UTF8.GetBytes(expectedHash));

        Assert.Equal(expectedSignature, signature);
    }

    [Fact]
    public void CreateSignature_DecodesToACompleteBcryptHash()
    {
        string signature = _generator.CreateSignature(TestClientId, TestSalt, 1_700_000_000_000);

        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(signature));

        // A bcrypt hash is exactly 60 characters and carries its variant and cost up front.
        Assert.Equal(60, decoded.Length);
        Assert.StartsWith("$2a$04$", decoded, StringComparison.Ordinal);

        // The salt is echoed back, except that bcrypt's 22-character base64 salt encodes 128 bits,
        // so the final character carries only two significant bits and is re-canonicalized. The
        // first 28 characters therefore round-trip exactly while the 29th may differ.
        Assert.StartsWith(TestSalt[..28], decoded, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateSignature_UsesStandardBase64NotUrlSafe()
    {
        // Standard base64 uses '+' and '/'; the form encoder escapes them on the wire. A URL-safe
        // alphabet would silently produce a different value than Naver expects.
        string signature = _generator.CreateSignature(TestClientId, TestSalt, 1_700_000_000_000);

        Assert.DoesNotContain('_', signature);
        Assert.DoesNotContain('-', signature);
        // Base64 of a 60-character string is 80 characters including padding.
        Assert.Equal(80, signature.Length);
    }

    [Fact]
    public void CreateSignature_IsDeterministicForTheSameInputs()
    {
        string first = _generator.CreateSignature(TestClientId, TestSalt, 1_700_000_000_000);
        string second = _generator.CreateSignature(TestClientId, TestSalt, 1_700_000_000_000);

        Assert.Equal(first, second);
    }

    [Fact]
    public void CreateSignature_DiffersWhenTimestampDiffers()
    {
        string first = _generator.CreateSignature(TestClientId, TestSalt, 1_700_000_000_000);
        string second = _generator.CreateSignature(TestClientId, TestSalt, 1_700_000_000_001);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void CreateSignature_DiffersWhenClientIdDiffers()
    {
        string first = _generator.CreateSignature("clientA1234567", TestSalt, 1_700_000_000_000);
        string second = _generator.CreateSignature("clientB1234567", TestSalt, 1_700_000_000_000);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void CreateSignature_RejectsMissingArguments()
    {
        Assert.Throws<ArgumentException>(() => _generator.CreateSignature("", TestSalt, 1));
        Assert.Throws<ArgumentException>(() => _generator.CreateSignature(TestClientId, "", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _generator.CreateSignature(TestClientId, TestSalt, 0));
    }

    [Fact]
    public void CurrentTimestampMilliseconds_IsUnixMilliseconds()
    {
        long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long value = NaverSignatureGenerator.CurrentTimestampMilliseconds();
        long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.InRange(value, before, after);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("plaintextsecret", false)]
    [InlineData("$2a$04$short", false)]
    [InlineData("$2a$99$abcdefghijklmnopqrstuv", false)]
    [InlineData("$2a$04$abcdefghijklmnopqrstuv", true)]
    [InlineData("$2b$10$abcdefghijklmnopqrstuvw", true)]
    public void LooksLikeValidClientSecret_ChecksBcryptSaltShape(string? secret, bool expected) =>
        Assert.Equal(expected, NaverSignatureGenerator.LooksLikeValidClientSecret(secret, out _));

    [Theory]
    [InlineData(null, false)]
    [InlineData("short", false)]
    [InlineData("has space here", false)]
    [InlineData("valid_Client-Id123", true)]
    public void LooksLikeValidClientId_ChecksShape(string? clientId, bool expected) =>
        Assert.Equal(expected, NaverSignatureGenerator.LooksLikeValidClientId(clientId, out _));
}
