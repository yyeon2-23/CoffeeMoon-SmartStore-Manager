using System.Security.Cryptography;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Html;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Retry;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using CoffeeMoon.StoreSync.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>Image lines in the copy: parsing, rendering, sanitizing, local files and upload.</summary>
public sealed class DetailImageTests : IDisposable
{
    private const string NaverUrl = "https://shop-phinf.pstatic.net/20261107_1/manual-01.jpg";

    private readonly string _root;
    private readonly string _imageFolder;
    private readonly AppPaths _paths;

    /// <summary>Creates an isolated app-data root and image folder.</summary>
    public DetailImageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "storesync-images", Guid.NewGuid().ToString("N"));
        _imageFolder = Path.Combine(_root, "images");
        _paths = new AppPaths(Path.Combine(_root, "app"));
        _paths.EnsureDirectories();
        Directory.CreateDirectory(_imageFolder);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Temporary files only.
        }
    }

    internal static byte[] FakeJpeg(int size = 64, byte fill = 1)
    {
        byte[] bytes = new byte[size];
        Array.Fill(bytes, fill);
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        return bytes;
    }

    internal static byte[] FakePng(int size = 64, byte fill = 2)
    {
        byte[] bytes = new byte[size];
        Array.Fill(bytes, fill);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    private FileDetailImageStore CreateStore(AppSettings? settings = null) => new(
        _paths,
        new InMemorySettingsStore(settings),
        new FakeClock(),
        NullLogger<FileDetailImageStore>.Instance,
        _imageFolder);

    private string WriteImage(string relativePath, byte[] content)
    {
        string full = Path.Combine([_imageFolder, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    // ---------- syntax ----------

    [Theory]
    [InlineData("![설명서 1](manual/01.jpg)", "설명서 1", "manual/01.jpg")]
    [InlineData("  ![](a.png)  ", "", "a.png")]
    [InlineData("![사진](쪼꼬미 LED 매킨/01 사용법.jpg)", "사진", "쪼꼬미 LED 매킨/01 사용법.jpg")]
    [InlineData("![x](" + NaverUrl + ")", "x", NaverUrl)]
    public void ImageLine_IsRecognised(string line, string alt, string source)
    {
        Assert.True(CopyImageSyntax.TryParse(line, out CopyImageLine image));
        Assert.Equal(alt, image.Alt);
        Assert.Equal(source, image.Source);
    }

    [Theory]
    [InlineData("설명은 ![x](a.jpg) 여기")]
    [InlineData("![x](a.jpg) 뒤에 글")]
    [InlineData("![x]()")]
    [InlineData("[x](a.jpg)")]
    [InlineData("")]
    public void TextThatIsNotAWholeImageLine_StaysText(string line) =>
        Assert.False(CopyImageSyntax.TryParse(line, out _));

    [Theory]
    [InlineData(NaverUrl, true)]
    [InlineData("https://shopping-phinf.pstatic.net/a.png", true)]
    [InlineData("http://shop-phinf.pstatic.net/a.png", false)]
    [InlineData("https://evil.example/pstatic.net/a.png", false)]
    [InlineData("https://pstatic.net.evil.example/a.png", false)]
    [InlineData("https://user@shop-phinf.pstatic.net/a.png", false)]
    [InlineData("https://shop-phinf.pstatic.net:8443/a.png", false)]
    [InlineData("manual/01.jpg", false)]
    public void OnlyNaverImageHostsCount(string source, bool expected) =>
        Assert.Equal(expected, CopyImageSyntax.IsNaverHostedImageUrl(source));

    // ---------- rendering ----------

    [Fact]
    public void NaverImageLine_RendersAsFullWidthImageBlock()
    {
        string html = PlainTextToHtmlRenderer.Render($"![사용 설명서](" + NaverUrl + ")");

        Assert.Equal(
            "<div class=\"do-image\"><img src=\"" + NaverUrl + "\" alt=\"사용 설명서\" /></div>",
            html);
    }

    [Fact]
    public void MappedLocalImage_UsesUploadedUrl_AndSplitsTheParagraph()
    {
        var map = new Dictionary<string, string> { ["manual/01.jpg"] = NaverUrl };

        string html = PlainTextToHtmlRenderer.Render("위 문장\n![설명서](manual/01.jpg)\n아래 문장", map);

        Assert.Equal(
            "<p>위 문장</p>\n<div class=\"do-image\"><img src=\"" + NaverUrl + "\" alt=\"설명서\" /></div>\n<p>아래 문장</p>",
            html);
    }

    [Theory]
    [InlineData("![x](manual/01.jpg)")]
    [InlineData("![x](https://evil.example/a.jpg)")]
    [InlineData("![x](javascript:alert(1))")]
    public void UnresolvedOrForeignImageLine_StaysEscapedText(string line)
    {
        string html = PlainTextToHtmlRenderer.Render(line);

        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.StartsWith("<p>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AltText_IsEscaped()
    {
        string html = PlainTextToHtmlRenderer.Render("![\"><script>x</script>](" + NaverUrl + ")");

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(HtmlSanitizer.FindUnsafeConstructs(html, HtmlSanitizerPolicy.CopyRegion));
    }

    // ---------- sanitizer ----------

    [Fact]
    public void CopyRegion_KeepsNaverImages_AndDropsOtherImageSources()
    {
        string html = "<img src=\"" + NaverUrl + "\" alt=\"a\" />"
            + "<img src=\"https://evil.example/x.jpg\" alt=\"b\" />"
            + "<img src=\"/relative.jpg\" alt=\"c\" />";

        string sanitized = HtmlSanitizer.SanitizeCopyRegion(html);

        Assert.Contains(NaverUrl, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("relative.jpg", sanitized, StringComparison.Ordinal);

        IReadOnlyList<HtmlSafetyIssue> issues =
            HtmlSanitizer.FindUnsafeConstructs(html, HtmlSanitizerPolicy.CopyRegion);
        Assert.Equal(2, issues.Count(static issue => issue.Code == "IMAGE_HOST_NOT_ALLOWED"));
    }

    [Fact]
    public void PreviewPolicy_StillShowsExistingThirdPartyImages()
    {
        string sanitized = HtmlSanitizer.SanitizeForPreview("<img src=\"https://shop.example/head.jpg\" />");
        Assert.Contains("shop.example/head.jpg", sanitized, StringComparison.Ordinal);
    }

    // ---------- local image folder ----------

    [Fact]
    public void Store_LoadsAnImageInsideTheFolder_AndDetectsItsType()
    {
        byte[] png = FakePng();
        WriteImage("쪼꼬미/01.png", png);

        DetailImageFile file = CreateStore().Load("쪼꼬미/01.png");

        Assert.Equal("image/png", file.ContentType);
        Assert.Equal(".png", file.Extension);
        Assert.Equal("01.png", file.FileName);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(png)), file.Sha256);
    }

    [Theory]
    [InlineData("../outside.jpg")]
    [InlineData("a/../../outside.jpg")]
    [InlineData("/etc/passwd.jpg")]
    [InlineData("C:\\Windows\\a.jpg")]
    [InlineData("a//b.jpg")]
    [InlineData("./a.jpg")]
    public void Store_RejectsPathsThatCouldLeaveTheFolder(string source)
    {
        File.WriteAllBytes(Path.Combine(_root, "outside.jpg"), FakeJpeg());

        StoreSyncException exception = Assert.Throws<StoreSyncException>(() => CreateStore().Load(source));
        Assert.Equal(SyncErrorCode.DetailImageInvalid, exception.Code);
    }

    [Fact]
    public void Store_RejectsWrongExtensionMissingEmptyOversizedAndFakeImages()
    {
        WriteImage("doc.txt", FakeJpeg());
        WriteImage("empty.jpg", []);
        WriteImage("big.jpg", FakeJpeg((int)FileDetailImageStore.MaxFileBytes + 1));
        WriteImage("fake.jpg", "not an image at all"u8.ToArray());

        FileDetailImageStore store = CreateStore();

        foreach (string source in new[] { "doc.txt", "missing.jpg", "empty.jpg", "big.jpg", "fake.jpg" })
        {
            StoreSyncException exception = Assert.Throws<StoreSyncException>(() => store.Load(source));
            Assert.Equal(SyncErrorCode.DetailImageInvalid, exception.Code);
        }
    }

    [Fact]
    public void Store_UsesTheConfiguredFolder_WhenOneIsSet()
    {
        string custom = Path.Combine(_root, "custom");
        Directory.CreateDirectory(custom);
        File.WriteAllBytes(Path.Combine(custom, "a.jpg"), FakeJpeg());

        FileDetailImageStore store = CreateStore(new AppSettings { DetailImageFolder = custom });

        Assert.Equal(Path.GetFullPath(custom), store.RootDirectory);
        Assert.Equal("image/jpeg", store.Load("a.jpg").ContentType);
    }

    [Fact]
    public void Store_RemembersUploads_AcrossInstances()
    {
        CreateStore().RecordUploadedUrl("abc", NaverUrl);

        Assert.Equal(NaverUrl, CreateStore().FindUploadedUrl("abc"));
        Assert.Null(CreateStore().FindUploadedUrl("other"));
    }

    [Fact]
    public void Store_TreatsADamagedRecordAsEmpty()
    {
        File.WriteAllText(_paths.ImageUploadRecordFile, "{ not json");
        Assert.Null(CreateStore().FindUploadedUrl("abc"));
    }

    // ---------- plan and batching ----------

    [Fact]
    public void Plan_RejectsExternalUrls_AndLeavesNaverUrlsAlone()
    {
        StoreSyncException exception = Assert.Throws<StoreSyncException>(() =>
            CopyImageResolver.Prepare("![x](https://evil.example/a.jpg)", CreateStore()));
        Assert.Equal(SyncErrorCode.DetailImageInvalid, exception.Code);

        CopyImagePlan plan = CopyImageResolver.Prepare("![x](" + NaverUrl + ")", store: null);
        Assert.False(plan.HasLocalImages);
        Assert.Single(plan.Lines);
    }

    [Fact]
    public void Plan_HashInputIsUnchangedWithoutLocalImages_AndTracksFileContentWithThem()
    {
        Assert.Equal("본문", CopyImageResolver.Prepare("본문", CreateStore()).ToHashInput("본문"));

        WriteImage("a.jpg", FakeJpeg(fill: 1));
        string first = CopyImageResolver.Prepare("![x](a.jpg)", CreateStore()).ToHashInput("c");

        WriteImage("a.jpg", FakeJpeg(fill: 9));
        string second = CopyImageResolver.Prepare("![x](a.jpg)", CreateStore()).ToHashInput("c");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Batches_RespectTheFileCountAndByteLimits()
    {
        static DetailImageFile File(int i, int size) =>
            new($"{i}.jpg", $"{i}.jpg", "image/jpeg", new byte[size], i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture));

        List<List<DetailImageFile>> byCount = [.. CopyImageResolver.Batch(Enumerable.Range(0, 12).Select(i => File(i, 10)))];
        Assert.Equal([10, 2], byCount.Select(static batch => batch.Count));

        List<List<DetailImageFile>> bySize = [.. CopyImageResolver.Batch(Enumerable.Range(0, 3).Select(i => File(i, 4_000_000)))];
        Assert.Equal([2, 1], bySize.Select(static batch => batch.Count));
    }

    // ---------- verification ----------

    [Fact]
    public void Verifier_AcceptsImageOnlyCopy_WhenEveryImageIsLive_EvenWithAQueryString()
    {
        string copy = PlainTextToHtmlRenderer.Render("![a](" + NaverUrl + ")");
        string live = "<div><img src=\"" + NaverUrl + "?type=w860\" alt=\"a\"></div>";

        DetailContentVerificationResult result = DetailContentVerifier.Verify(live, copy, copy);

        Assert.True(result.IsVerified);
        Assert.Empty(result.MissingImageSources);
    }

    [Fact]
    public void Verifier_RejectsAPageThatLostAnImage()
    {
        string copy = PlainTextToHtmlRenderer.Render("본문\n\n![a](" + NaverUrl + ")");
        string live = "<p>본문</p>";

        DetailContentVerificationResult result = DetailContentVerifier.Verify(live, copy, copy);

        Assert.False(result.IsVerified);
        Assert.Single(result.MissingImageSources);
    }

    // ---------- Naver upload ----------

    [Fact]
    public async Task Upload_SendsMultipartImageFiles_AndReturnsUrlsInOrder()
    {
        var handler = new MockHttpMessageHandler();
        handler.WhenJson(HttpMethod.Post, "/v1/oauth2/token",
            """{ "access_token": "test-token", "expires_in": 10800, "token_type": "Bearer" }""");
        handler.WhenJson(HttpMethod.Post, "/v1/product-images/upload",
            """{ "images": [ { "url": "https://shop-phinf.pstatic.net/1.png" }, { "url": "https://shop-phinf.pstatic.net/2.jpg" } ] }""");

        using var client = new NaverCommerceClient(
            new HttpClient(handler) { BaseAddress = new Uri(NaverCommerceClient.DefaultBaseAddress) },
            new NaverSignatureGenerator(),
            new StubCredentialProvider(),
            new FakeClock(),
            NullLogger<NaverCommerceClient>.Instance,
            new BackoffPolicy(2, TimeSpan.Zero, TimeSpan.Zero, 0));

        WriteImage("1.png", FakePng());
        WriteImage("2.jpg", FakeJpeg());
        FileDetailImageStore store = CreateStore();

        IReadOnlyList<string> urls = await client.UploadProductImagesAsync(
            [store.Load("1.png"), store.Load("2.jpg")], CancellationToken.None);

        Assert.Equal(["https://shop-phinf.pstatic.net/1.png", "https://shop-phinf.pstatic.net/2.jpg"], urls);

        RecordedRequest upload = Assert.Single(handler.RequestsFor(HttpMethod.Post, "/v1/product-images/upload"));
        Assert.Equal("Bearer test-token", upload.AuthorizationHeader);
        Assert.Equal(2, CountOccurrences(upload.Body, "name=\"imageFiles\""));
        Assert.Contains("Content-Type: image/png", upload.Body, StringComparison.Ordinal);
        Assert.Contains("Content-Type: image/jpeg", upload.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("filename*", upload.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_RejectsAResponseWithoutImages()
    {
        var handler = new MockHttpMessageHandler();
        handler.WhenJson(HttpMethod.Post, "/v1/oauth2/token",
            """{ "access_token": "t", "expires_in": 10800 }""");
        handler.WhenJson(HttpMethod.Post, "/v1/product-images/upload", """{ "result": "ok" }""");

        using var client = new NaverCommerceClient(
            new HttpClient(handler) { BaseAddress = new Uri(NaverCommerceClient.DefaultBaseAddress) },
            new NaverSignatureGenerator(),
            new StubCredentialProvider(),
            new FakeClock(),
            NullLogger<NaverCommerceClient>.Instance,
            new BackoffPolicy(2, TimeSpan.Zero, TimeSpan.Zero, 0));

        WriteImage("1.png", FakePng());

        StoreSyncException exception = await Assert.ThrowsAsync<StoreSyncException>(() =>
            client.UploadProductImagesAsync([CreateStore().Load("1.png")], CancellationToken.None));
        Assert.Equal(SyncErrorCode.UnexpectedApiResponse, exception.Code);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
