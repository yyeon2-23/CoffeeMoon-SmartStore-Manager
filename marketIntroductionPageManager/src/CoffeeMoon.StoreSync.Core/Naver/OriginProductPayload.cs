using System.Text.Json;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Errors;

namespace CoffeeMoon.StoreSync.Core.Naver;

/// <summary>
/// Converts a Naver origin-product read response into the update request structure and applies
/// the single approved change.
///
/// The conversion is deliberately a filtered deep copy rather than a typed model: Naver's product
/// payload has hundreds of fields across many product types, and deserializing into a partial
/// model would silently drop whatever the model does not know about. Copying the response
/// verbatim preserves price, stock, options, images and notices exactly as the store has them.
/// </summary>
public static class OriginProductPayload
{
    /// <summary>Top-level members the update endpoint accepts.</summary>
    public static IReadOnlyList<string> UpdateRequestMembers { get; } =
        ["originProduct", "smartstoreChannelProduct", "windowChannelProduct"];

    /// <summary>Name of the field this application is allowed to change.</summary>
    public const string DetailContentField = "detailContent";

    /// <summary>Name of the origin product member.</summary>
    public const string OriginProductMember = "originProduct";

    /// <summary>
    /// Builds the update request body from a read response, keeping only the members the update
    /// endpoint accepts and copying everything inside them unchanged.
    /// </summary>
    /// <exception cref="StoreSyncException">The response has no usable origin product.</exception>
    public static JsonObject BuildUpdateRequest(JsonNode? readResponse)
    {
        if (readResponse is not JsonObject response)
        {
            throw new StoreSyncException(
                SyncErrorCode.UnexpectedApiResponse,
                detail: "네이버 상품 조회 응답이 JSON 객체가 아닙니다.");
        }

        var request = new JsonObject();
        foreach (string member in UpdateRequestMembers)
        {
            if (!response.TryGetPropertyValue(member, out JsonNode? value) || value is null)
            {
                continue;
            }

            request[member] = value.DeepClone();
        }

        if (request[OriginProductMember] is not JsonObject)
        {
            throw new StoreSyncException(
                SyncErrorCode.UnexpectedApiResponse,
                detail: "네이버 상품 조회 응답에 originProduct 정보가 없습니다.");
        }

        return request;
    }

    /// <summary>Reads the current detail content out of a read response or update request.</summary>
    public static string? ReadDetailContent(JsonNode? payload)
    {
        if (payload is not JsonObject root)
        {
            return null;
        }

        if (root[OriginProductMember] is not JsonObject originProduct)
        {
            return null;
        }

        return originProduct[DetailContentField] is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : null;
    }

    /// <summary>
    /// Returns a copy of the update request with a new detail content value.
    /// The original is not mutated so the caller retains an untouched baseline to diff against.
    /// </summary>
    public static JsonObject WithDetailContent(JsonObject updateRequest, string detailContent)
    {
        ArgumentNullException.ThrowIfNull(updateRequest);
        ArgumentNullException.ThrowIfNull(detailContent);

        JsonObject clone = (JsonObject)updateRequest.DeepClone();
        if (clone[OriginProductMember] is not JsonObject originProduct)
        {
            throw new StoreSyncException(
                SyncErrorCode.UnexpectedApiResponse,
                detail: "수정 요청 본문에 originProduct 정보가 없습니다.");
        }

        originProduct[DetailContentField] = detailContent;
        return clone;
    }

    /// <summary>
    /// Resolves the origin product number from a channel-product read response.
    /// Naver reports it at the top level for channel reads; the nested form is accepted as a
    /// fallback so a shape change does not break resolution outright.
    /// </summary>
    public static bool TryResolveOriginProductNo(JsonNode? channelReadResponse, out ProductNumber originProductNo)
    {
        originProductNo = default;

        if (channelReadResponse is not JsonObject response)
        {
            return false;
        }

        if (TryReadNumber(response, "originProductNo", out originProductNo))
        {
            return true;
        }

        if (response[OriginProductMember] is JsonObject originProduct
            && TryReadNumber(originProduct, "originProductNo", out originProductNo))
        {
            return true;
        }

        if (response["originProduct"] is JsonObject nested
            && nested["originProductNo"] is not null
            && TryReadNumber(nested, "originProductNo", out originProductNo))
        {
            return true;
        }

        return false;
    }

    private static bool TryReadNumber(JsonObject owner, string member, out ProductNumber number)
    {
        number = default;

        if (!owner.TryGetPropertyValue(member, out JsonNode? node) || node is not JsonValue value)
        {
            return false;
        }

        string? raw = value.GetValueKind() switch
        {
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.String => value.GetValue<string>(),
            _ => null,
        };

        return raw is not null && ProductNumber.TryParse(raw, out number, out _);
    }

    /// <summary>
    /// Reads the channel product numbers a read response exposes, used to warn the operator when
    /// the Notion channel number does not belong to the resolved origin product.
    /// </summary>
    public static IReadOnlyList<string> ReadChannelProductNumbers(JsonNode? readResponse)
    {
        if (readResponse is not JsonObject response)
        {
            return [];
        }

        var numbers = new List<string>();

        foreach (string member in UpdateRequestMembers)
        {
            if (member == OriginProductMember)
            {
                continue;
            }

            if (response[member] is JsonObject channel
                && TryReadNumber(channel, "channelProductNo", out ProductNumber channelNumber))
            {
                numbers.Add(channelNumber.Value);
            }
        }

        if (response["channelProducts"] is JsonArray channelProducts)
        {
            foreach (JsonNode? item in channelProducts)
            {
                if (item is JsonObject channel
                    && TryReadNumber(channel, "channelProductNo", out ProductNumber channelNumber))
                {
                    numbers.Add(channelNumber.Value);
                }
            }
        }

        return numbers;
    }
}
