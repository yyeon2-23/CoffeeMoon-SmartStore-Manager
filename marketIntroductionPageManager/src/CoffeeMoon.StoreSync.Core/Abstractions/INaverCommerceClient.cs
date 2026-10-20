using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Naver;

namespace CoffeeMoon.StoreSync.Core.Abstractions;

/// <summary>Result of a Naver Commerce connection test.</summary>
/// <param name="Succeeded">True when a token was issued.</param>
/// <param name="KoreanMessage">Operator-facing Korean result.</param>
/// <param name="IsIpNotAllowed">True when Naver reported <c>GW.IP_NOT_ALLOWED</c>.</param>
/// <param name="ExpiresIn">Token lifetime Naver reported.</param>
public readonly record struct NaverConnectionTestResult(
    bool Succeeded,
    string KoreanMessage,
    bool IsIpNotAllowed,
    TimeSpan? ExpiresIn);

/// <summary>Access to the Naver Commerce product endpoints.</summary>
public interface INaverCommerceClient
{
    /// <summary>
    /// Issues a token to prove the credentials and the caller IP are accepted.
    /// Deliberately read-only: the setup wizard must be able to verify a connection without any
    /// possibility of touching a product.
    /// </summary>
    Task<NaverConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken);

    /// <summary>Reads an origin product.</summary>
    Task<JsonObject> GetOriginProductAsync(ProductNumber originProductNo, CancellationToken cancellationToken);

    /// <summary>Reads a channel product, used to resolve its origin product number.</summary>
    Task<JsonObject> GetChannelProductAsync(ProductNumber channelProductNo, CancellationToken cancellationToken);

    /// <summary>
    /// Sends the prepared update request. Callers must have run the deep-diff guard first; this
    /// method performs no safety checks of its own.
    /// </summary>
    Task UpdateOriginProductAsync(
        ProductNumber originProductNo,
        JsonObject updateRequest,
        CancellationToken cancellationToken);

    /// <summary>
    /// Uploads up to 10 images (under 10MB in total) to Naver's image server with
    /// <c>POST /v1/product-images/upload</c> and returns their URLs in the same order. Uploading
    /// does not change any product; the URLs are only used once a detail page refers to them.
    /// </summary>
    Task<IReadOnlyList<string>> UploadProductImagesAsync(
        IReadOnlyList<DetailImageFile> images,
        CancellationToken cancellationToken);

    /// <summary>Discards any cached access token, forcing the next call to re-authenticate.</summary>
    void InvalidateToken();
}
