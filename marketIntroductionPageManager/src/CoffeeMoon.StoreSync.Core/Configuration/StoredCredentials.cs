namespace CoffeeMoon.StoreSync.Core.Configuration;

/// <summary>
/// Credentials held only in the DPAPI-protected store.
/// This type is never serialized into settings, logs or crash reports; <see cref="ToString"/> is
/// overridden so an accidental interpolation cannot print a secret.
/// </summary>
public sealed record StoredCredentials
{
    /// <summary>Notion internal integration token.</summary>
    public string? NotionToken { get; init; }

    /// <summary>Naver Commerce application client id.</summary>
    public string? NaverClientId { get; init; }

    /// <summary>Naver Commerce application client secret, used as the bcrypt salt.</summary>
    public string? NaverClientSecret { get; init; }

    /// <summary>Seller account id, required for SELLER-type token issuance.</summary>
    public string? NaverSellerAccountId { get; init; }

    /// <summary>True when a Notion token is present.</summary>
    public bool HasNotionToken => !string.IsNullOrWhiteSpace(NotionToken);

    /// <summary>True when both Naver application credentials are present.</summary>
    public bool HasNaverCredentials =>
        !string.IsNullOrWhiteSpace(NaverClientId) && !string.IsNullOrWhiteSpace(NaverClientSecret);

    /// <summary>True when everything required to publish is present.</summary>
    public bool IsComplete => HasNotionToken && HasNaverCredentials;

    /// <summary>Masks a secret for display, revealing only enough to identify it.</summary>
    public static string Mask(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return "(미설정)";
        }

        string trimmed = secret.Trim();
        if (trimmed.Length <= 8)
        {
            return new string('*', trimmed.Length);
        }

        return string.Concat(trimmed.AsSpan(0, 4), new string('*', 8), trimmed.AsSpan(trimmed.Length - 4));
    }

    /// <summary>Returns only which credentials are present, never their values.</summary>
    public override string ToString() =>
        $"StoredCredentials(notion={HasNotionToken}, naver={HasNaverCredentials}, "
        + $"sellerAccount={!string.IsNullOrWhiteSpace(NaverSellerAccountId)})";
}
