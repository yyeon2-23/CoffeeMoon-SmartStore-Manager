using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Diffing;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Hashing;
using CoffeeMoon.StoreSync.Core.Naver;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>
/// The safety mechanisms that stand between approved copy and a live product:
/// the deep-diff guard, the managed-region static-hash check, and the payload conversion that
/// preserves everything except the approved field.
/// </summary>
public class SafetyGuardTests
{
    private static JsonObject BuildReadResponse(string detailContent = "<p>원래 내용</p>") =>
        new()
        {
            ["originProduct"] = new JsonObject
            {
                ["name"] = "테스트 상품",
                ["detailContent"] = detailContent,
                ["salePrice"] = 19000,
                ["stockQuantity"] = 42,
                ["images"] = new JsonArray
                {
                    new JsonObject { ["url"] = "https://shop.example/1.jpg" },
                    new JsonObject { ["url"] = "https://shop.example/2.jpg" },
                },
                ["detailAttribute"] = new JsonObject
                {
                    ["naverShoppingSearchInfo"] = new JsonObject { ["modelName"] = "DO-001" },
                    ["afterServiceInfo"] = new JsonObject { ["afterServiceTelephoneNumber"] = "0000" },
                },
                ["deliveryInfo"] = new JsonObject
                {
                    ["deliveryFee"] = new JsonObject { ["deliveryFeeType"] = "FREE" },
                },
            },
            ["smartstoreChannelProduct"] = new JsonObject
            {
                ["channelProductName"] = "테스트 상품",
                ["channelProductNo"] = 555000111,
                ["bbsSeq"] = 7,
            },
        };

    [Fact]
    public void BuildUpdateRequest_KeepsOnlyTheMembersTheUpdateEndpointAccepts()
    {
        JsonObject read = BuildReadResponse();
        read["someReadOnlyField"] = "네이버가 조회에만 반환하는 값";

        JsonObject request = OriginProductPayload.BuildUpdateRequest(read);

        Assert.NotNull(request["originProduct"]);
        Assert.NotNull(request["smartstoreChannelProduct"]);
        Assert.Null(request["someReadOnlyField"]);
    }

    [Fact]
    public void BuildUpdateRequest_PreservesEveryNestedValue()
    {
        JsonObject request = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());

        Assert.Equal(19000, request["originProduct"]!["salePrice"]!.GetValue<int>());
        Assert.Equal(42, request["originProduct"]!["stockQuantity"]!.GetValue<int>());
        Assert.Equal(2, request["originProduct"]!["images"]!.AsArray().Count);
        Assert.Equal("DO-001",
            request["originProduct"]!["detailAttribute"]!["naverShoppingSearchInfo"]!["modelName"]!.GetValue<string>());
        Assert.Equal("FREE",
            request["originProduct"]!["deliveryInfo"]!["deliveryFee"]!["deliveryFeeType"]!.GetValue<string>());
    }

    [Fact]
    public void BuildUpdateRequest_WithoutOriginProduct_Throws()
    {
        var read = new JsonObject { ["smartstoreChannelProduct"] = new JsonObject() };

        StoreSyncException exception = Assert.Throws<StoreSyncException>(
            () => OriginProductPayload.BuildUpdateRequest(read));

        Assert.Equal(SyncErrorCode.UnexpectedApiResponse, exception.Code);
    }

    [Fact]
    public void WithDetailContent_DoesNotMutateTheOriginalPayload()
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());

        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        Assert.Equal("<p>원래 내용</p>", OriginProductPayload.ReadDetailContent(baseline));
        Assert.Equal("<p>새 내용</p>", OriginProductPayload.ReadDetailContent(proposed));
    }

    [Fact]
    public void Guard_AllowsAChangeToDetailContentAlone()
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        DetailContentGuardResult result = DetailContentChangeGuard.Inspect(baseline, proposed);

        Assert.True(result.IsAllowed);
        Assert.False(result.IsNoOp);
        Assert.Single(result.Differences);
        Assert.Equal("originProduct.detailContent", result.Differences[0].Path);
        Assert.Empty(result.ForbiddenDifferences);
    }

    [Theory]
    [InlineData("salePrice", 25000)]
    [InlineData("stockQuantity", 0)]
    [InlineData("name", "다른 이름")]
    public void Guard_BlocksAChangeToAnyOtherOriginProductField(string field, object newValue)
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        proposed["originProduct"]![field] = newValue is int number
            ? JsonValue.Create(number)
            : JsonValue.Create((string)newValue);

        DetailContentGuardResult result = DetailContentChangeGuard.Inspect(baseline, proposed);

        Assert.False(result.IsAllowed);
        Assert.Contains(result.ForbiddenDifferences,
            difference => difference.Path == $"originProduct.{field}");
    }

    [Fact]
    public void Guard_BlocksAChangeToAnImageUrl()
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        proposed["originProduct"]!["images"]!.AsArray()[0]!["url"] = "https://evil.example/x.jpg";

        DetailContentGuardResult result = DetailContentChangeGuard.Inspect(baseline, proposed);

        Assert.False(result.IsAllowed);
        Assert.Contains(result.ForbiddenDifferences,
            difference => difference.Path == "originProduct.images[0].url");
    }

    [Fact]
    public void Guard_BlocksARemovedField()
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        // A partial-model round trip would drop fields exactly like this.
        proposed["originProduct"]!.AsObject().Remove("deliveryInfo");

        DetailContentGuardResult result = DetailContentChangeGuard.Inspect(baseline, proposed);

        Assert.False(result.IsAllowed);
        Assert.Contains(result.ForbiddenDifferences,
            difference => difference.Path == "originProduct.deliveryInfo"
                && difference.Kind == JsonDifferenceKind.Removed);
    }

    [Fact]
    public void Guard_BlocksARemovedChannelProduct()
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());
        JsonObject proposed = OriginProductPayload.WithDetailContent(baseline, "<p>새 내용</p>");

        proposed.Remove("smartstoreChannelProduct");

        DetailContentGuardResult result = DetailContentChangeGuard.Inspect(baseline, proposed);

        Assert.False(result.IsAllowed);
        Assert.Contains(result.ForbiddenDifferences,
            difference => difference.Path == "smartstoreChannelProduct");
    }

    [Fact]
    public void Guard_IdenticalPayloads_AreReportedAsNoOp()
    {
        JsonObject baseline = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());
        JsonObject proposed = OriginProductPayload.BuildUpdateRequest(BuildReadResponse());

        DetailContentGuardResult result = DetailContentChangeGuard.Inspect(baseline, proposed);

        Assert.True(result.IsAllowed);
        Assert.True(result.IsNoOp);
    }

    [Fact]
    public void DeepDiff_NumericFormattingDifferences_AreNotTreatedAsChanges()
    {
        // A JSON round trip may render 19000 as 19000.0; that is not a real change.
        var left = new JsonObject { ["price"] = JsonValue.Create(19000) };
        var right = new JsonObject { ["price"] = JsonValue.Create(19000.0m) };

        Assert.Empty(JsonDeepDiff.Compare(left, right));
    }

    // ---------- managed region ----------

    private const string SamplePage =
        "<div class=\"top\"><img src=\"https://shop.example/head.jpg\" /></div>"
        + "<!--COPY-START-->"
        + "<p>이전 원고</p>"
        + "<!--COPY-END-->"
        + "<div class=\"notice\">배송 안내: 평일 오후 2시 이전 주문 당일 발송</div>";

    private static ManagedRegionTemplate CreateSampleTemplate() =>
        DetailContentComposer.CreateTemplate(
            "1000", SamplePage, "<!--COPY-START-->", "<!--COPY-END-->",
            DateTimeOffset.UnixEpoch).Template!;

    [Fact]
    public void CreateTemplate_SplitsPrefixAndSuffixAroundTheAnchors()
    {
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();

        Assert.EndsWith("<!--COPY-START-->", regionTemplate.PrefixHtml, StringComparison.Ordinal);
        Assert.StartsWith("<!--COPY-END-->", regionTemplate.SuffixHtml, StringComparison.Ordinal);
        Assert.Contains("head.jpg", regionTemplate.PrefixHtml, StringComparison.Ordinal);
        Assert.Contains("배송 안내", regionTemplate.SuffixHtml, StringComparison.Ordinal);
        Assert.True(regionTemplate.HashesAreSelfConsistent());
    }

    [Fact]
    public void Compose_ReplacesOnlyTheManagedRegion()
    {
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();

        string composed = DetailContentComposer.Compose(regionTemplate, "<p>새 원고</p>");

        Assert.Contains("head.jpg", composed, StringComparison.Ordinal);
        Assert.Contains("배송 안내", composed, StringComparison.Ordinal);
        Assert.Contains("<p>새 원고</p>", composed, StringComparison.Ordinal);
        Assert.DoesNotContain("이전 원고", composed, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateTemplate_AmbiguousAnchor_IsRejected()
    {
        const string page = "<p>A</p><hr /><p>B</p><hr /><p>C</p>";

        TemplateCreationResult result = DetailContentComposer.CreateTemplate(
            "1000", page, "<hr />", "<hr />", DateTimeOffset.UnixEpoch);

        Assert.False(result.Succeeded);
        Assert.Equal(TemplateCreationError.AnchorNotUnique, result.Error);
    }

    [Fact]
    public void CreateTemplate_MissingAnchor_IsRejected()
    {
        TemplateCreationResult result = DetailContentComposer.CreateTemplate(
            "1000", SamplePage, "<!--NOT-THERE-->", "<!--COPY-END-->", DateTimeOffset.UnixEpoch);

        Assert.False(result.Succeeded);
        Assert.Equal(TemplateCreationError.AnchorNotFound, result.Error);
    }

    [Fact]
    public void CreateTemplate_AnchorsInWrongOrder_IsRejected()
    {
        TemplateCreationResult result = DetailContentComposer.CreateTemplate(
            "1000", SamplePage, "<!--COPY-END-->", "<!--COPY-START-->", DateTimeOffset.UnixEpoch);

        Assert.False(result.Succeeded);
        Assert.Equal(TemplateCreationError.AnchorsOutOfOrder, result.Error);
    }

    [Fact]
    public void ValidateStaticRegions_UnchangedPage_IsValid()
    {
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();

        StaticRegionValidationResult result =
            DetailContentComposer.ValidateStaticRegions(regionTemplate, SamplePage);

        Assert.True(result.IsValid);
        Assert.Equal("<p>이전 원고</p>", result.CurrentManagedRegion);
    }

    [Fact]
    public void ValidateStaticRegions_AfterAnExternalEditToThePrefix_RequiresRebase()
    {
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();

        // Someone changed the header image in the Smart Store editor.
        string edited = SamplePage.Replace("head.jpg", "head-v2.jpg", StringComparison.Ordinal);

        StaticRegionValidationResult result =
            DetailContentComposer.ValidateStaticRegions(regionTemplate, edited);

        Assert.False(result.IsValid);
        Assert.True(result.RequiresRebase);
        Assert.Equal(StaticRegionStatus.PrefixChanged, result.Status);
    }

    [Fact]
    public void ValidateStaticRegions_AfterAnExternalEditToTheSuffix_RequiresRebase()
    {
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();
        string edited = SamplePage.Replace("평일 오후 2시", "평일 오후 3시", StringComparison.Ordinal);

        StaticRegionValidationResult result =
            DetailContentComposer.ValidateStaticRegions(regionTemplate, edited);

        Assert.False(result.IsValid);
        Assert.True(result.RequiresRebase);
        Assert.Equal(StaticRegionStatus.SuffixChanged, result.Status);
    }

    [Fact]
    public void ValidateStaticRegions_CorruptTemplate_IsRejectedWithoutRebase()
    {
        ManagedRegionTemplate corrupt = CreateSampleTemplate() with { PrefixHash = new string('0', 64) };

        StaticRegionValidationResult result =
            DetailContentComposer.ValidateStaticRegions(corrupt, SamplePage);

        Assert.False(result.IsValid);
        Assert.Equal(StaticRegionStatus.TemplateCorrupt, result.Status);
    }

    [Fact]
    public void ValidateStaticRegions_TruncatedPage_IsRejected()
    {
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();

        StaticRegionValidationResult result =
            DetailContentComposer.ValidateStaticRegions(regionTemplate, "<p>짧음</p>");

        Assert.False(result.IsValid);
        Assert.Equal(StaticRegionStatus.DetailContentTooShort, result.Status);
    }

    // ---------- post-update verification ----------

    [Fact]
    public void Verify_ExactEcho_IsVerified()
    {
        const string copy = "<p>새 원고</p>";
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();
        string composed = DetailContentComposer.Compose(regionTemplate, copy);

        DetailContentVerificationResult result =
            DetailContentVerifier.Verify(composed, composed, copy);

        Assert.True(result.IsVerified);
        Assert.True(result.ExactHtmlMatch);
        Assert.False(result.MarkupWasRewritten);
    }

    [Fact]
    public void Verify_MarkupRewrittenButTextIntact_IsVerifiedAndFlagged()
    {
        const string copy = "<p>새 원고</p>";
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();
        string composed = DetailContentComposer.Compose(regionTemplate, copy);

        // Smart Store reformatted the paragraph but the shopper still reads the same words.
        string returned = composed.Replace("<p>새 원고</p>", "<p style=\"margin:0\">새 원고</p>", StringComparison.Ordinal);

        DetailContentVerificationResult result =
            DetailContentVerifier.Verify(returned, composed, copy);

        Assert.True(result.IsVerified);
        Assert.False(result.ExactHtmlMatch);
        Assert.True(result.MarkupWasRewritten);
    }

    [Fact]
    public void Verify_ContentMissing_IsNotVerified()
    {
        const string copy = "<p>새 원고</p>";
        ManagedRegionTemplate regionTemplate = CreateSampleTemplate();
        string composed = DetailContentComposer.Compose(regionTemplate, copy);

        DetailContentVerificationResult result =
            DetailContentVerifier.Verify(SamplePage, composed, copy);

        Assert.False(result.IsVerified);
    }

    [Fact]
    public void Verify_EmptyResponse_IsNotVerified()
    {
        DetailContentVerificationResult result =
            DetailContentVerifier.Verify(null, "<p>x</p>", "<p>x</p>");

        Assert.False(result.IsVerified);
    }

    // ---------- hashing ----------

    [Fact]
    public void Normalize_IgnoresTrailingWhitespaceAndRepeatedBlankLines()
    {
        string first = ContentHasher.ComputeNormalizedSha256("가   \n\n\n나  ");
        string second = ContentHasher.ComputeNormalizedSha256("가\n\n나");

        Assert.Equal(first, second);
    }

    [Fact]
    public void Normalize_TreatsCrlfAndLfIdentically() =>
        Assert.Equal(
            ContentHasher.ComputeNormalizedSha256("가\r\n나"),
            ContentHasher.ComputeNormalizedSha256("가\n나"));

    [Fact]
    public void Hash_DiffersWhenContentDiffers() =>
        Assert.NotEqual(
            ContentHasher.ComputeNormalizedSha256("가격 19,000원"),
            ContentHasher.ComputeNormalizedSha256("가격 21,000원"));

    [Fact]
    public void HashesEqual_IsCaseInsensitiveAndNullSafe()
    {
        string hash = ContentHasher.ComputeNormalizedSha256("테스트");

        Assert.True(ContentHasher.HashesEqual(hash, hash.ToUpperInvariant()));
        Assert.False(ContentHasher.HashesEqual(hash, null));
        Assert.False(ContentHasher.HashesEqual(null, hash));
        Assert.False(ContentHasher.HashesEqual(hash, "short"));
    }

    [Fact]
    public void ComputeSha256_ProducesKnownAnswerForEmptyString() =>
        // Published SHA-256 of the empty string.
        Assert.Equal(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            ContentHasher.ComputeSha256(string.Empty));
}
