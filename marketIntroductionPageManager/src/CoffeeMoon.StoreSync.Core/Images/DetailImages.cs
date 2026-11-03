using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Html;

namespace CoffeeMoon.StoreSync.Core.Images;

/// <summary>A local image file referenced by the copy, read and checked before any upload.</summary>
/// <param name="Source">The path exactly as written in the copy.</param>
/// <param name="FileName">File name for display and for the upload request.</param>
/// <param name="ContentType">MIME type detected from the file's own bytes.</param>
/// <param name="Content">File contents.</param>
/// <param name="Sha256">Lowercase hex SHA-256 of <paramref name="Content"/>.</param>
public sealed record DetailImageFile(
    string Source,
    string FileName,
    string ContentType,
    byte[] Content,
    string Sha256)
{
    /// <summary>File extension that matches <see cref="ContentType"/>, including the dot.</summary>
    public string Extension => ContentType switch
    {
        "image/png" => ".png",
        "image/gif" => ".gif",
        _ => ".jpg",
    };
}

/// <summary>
/// The folder on this PC that copy image lines may point into, plus a record of what was already
/// uploaded so an unchanged image is never sent twice.
/// </summary>
public interface IDetailImageStore
{
    /// <summary>Folder that relative image paths in the copy are resolved against.</summary>
    string RootDirectory { get; }

    /// <summary>
    /// Reads and validates an image named by the copy. Throws <see cref="StoreSyncException"/>
    /// with <see cref="SyncErrorCode.DetailImageInvalid"/> when the path leaves the folder, the
    /// file is missing, too large, or not a JPEG, PNG or GIF.
    /// </summary>
    DetailImageFile Load(string source);

    /// <summary>Returns the Naver URL an identical file was uploaded to, if any.</summary>
    string? FindUploadedUrl(string sha256);

    /// <summary>Remembers the Naver URL a file was uploaded to.</summary>
    void RecordUploadedUrl(string sha256, string url);
}

/// <summary>The image lines of one copy and the local files they need.</summary>
public sealed class CopyImagePlan
{
    /// <summary>A plan for copy without image lines.</summary>
    public static CopyImagePlan Empty { get; } = new([], []);

    internal CopyImagePlan(IReadOnlyList<CopyImageLine> lines, IReadOnlyList<DetailImageFile> localFiles)
    {
        Lines = lines;
        LocalFiles = localFiles;
    }

    /// <summary>Every image line in the copy, in order.</summary>
    public IReadOnlyList<CopyImageLine> Lines { get; }

    /// <summary>Distinct local files referenced by the copy, in first-use order.</summary>
    public IReadOnlyList<DetailImageFile> LocalFiles { get; }

    /// <summary>True when at least one image line points at a file on this PC.</summary>
    public bool HasLocalImages => LocalFiles.Count > 0;

    /// <summary>
    /// Text the publish hash is computed from. Copy without local images hashes exactly as
    /// before; with local images the file hashes are appended, so replacing an image file under
    /// the same name is detected as a change.
    /// </summary>
    public string ToHashInput(string normalizedCopy)
    {
        ArgumentNullException.ThrowIfNull(normalizedCopy);

        return HasLocalImages
            ? normalizedCopy + "\n\n#images " + string.Join(',', LocalFiles.Select(static file => file.Sha256))
            : normalizedCopy;
    }
}

/// <summary>Turns copy image lines into Naver image URLs.</summary>
public static class CopyImageResolver
{
    /// <summary>Most image lines one copy may contain.</summary>
    public const int MaxImagesPerCopy = 60;

    /// <summary>Most files in one upload request (Naver limit).</summary>
    public const int MaxFilesPerUpload = 10;

    /// <summary>Most bytes in one upload request; Naver requires the whole request to stay under 10MB.</summary>
    public const long MaxBytesPerUpload = 9_500_000;

    /// <summary>Path segment used for placeholder URLs while nothing has been uploaded yet.</summary>
    public const string PendingPathSegment = "storesync-pending";

    /// <summary>
    /// Finds the image lines and loads every local file they reference. Runs before anything is
    /// claimed or sent, so a missing or unsafe file fails the row without touching the store.
    /// </summary>
    public static CopyImagePlan Prepare(string? copy, IDetailImageStore? store)
    {
        IReadOnlyList<CopyImageLine> lines = CopyImageSyntax.Extract(copy);
        if (lines.Count == 0)
        {
            return CopyImagePlan.Empty;
        }

        if (lines.Count > MaxImagesPerCopy)
        {
            throw new StoreSyncException(SyncErrorCode.DetailImageInvalid,
                detail: $"이미지 줄이 {lines.Count}개입니다. 한 원고에는 최대 {MaxImagesPerCopy}개까지 넣을 수 있습니다.");
        }

        var files = new List<DetailImageFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (CopyImageLine line in lines)
        {
            if (CopyImageSyntax.IsNaverHostedImageUrl(line.Source))
            {
                continue;
            }

            if (CopyImageSyntax.LooksLikeUrl(line.Source))
            {
                throw new StoreSyncException(SyncErrorCode.DetailImageInvalid,
                    detail: $"외부 이미지 주소는 넣을 수 없습니다: {line.Source}. "
                        + "네이버 이미지 주소(pstatic.net)나 상세페이지 이미지 폴더 안의 파일 이름을 써 주세요.");
            }

            if (store is null)
            {
                throw new StoreSyncException(SyncErrorCode.DetailImageInvalid,
                    detail: "상세페이지 이미지 폴더를 사용할 수 없어 이미지 줄을 처리하지 못했습니다.");
            }

            if (seen.Add(line.Source))
            {
                files.Add(store.Load(line.Source));
            }
        }

        return new CopyImagePlan(lines, files);
    }

    /// <summary>
    /// Maps each local source to the URL it was already uploaded to, or to a placeholder on
    /// Naver's image host when it has not been uploaded yet. Never sends anything; used for dry
    /// runs, previews and the pre-upload safety check.
    /// </summary>
    public static IReadOnlyDictionary<string, string> MapWithoutUpload(CopyImagePlan plan, IDetailImageStore? store)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DetailImageFile file in plan.LocalFiles)
        {
            map[file.Source] = store?.FindUploadedUrl(file.Sha256) ?? PlaceholderUrl(file);
        }

        return map;
    }

    /// <summary>True when some local file has no recorded upload yet.</summary>
    public static bool NeedsUpload(CopyImagePlan plan, IDetailImageStore? store)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.LocalFiles.Any(file => store?.FindUploadedUrl(file.Sha256) is null);
    }

    /// <summary>Placeholder URL for a file that will be uploaded on a real publish.</summary>
    public static string PlaceholderUrl(DetailImageFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return $"https://shop-phinf.pstatic.net/{PendingPathSegment}/{file.Sha256[..16]}{file.Extension}";
    }

    /// <summary>True when a URL is a placeholder produced by <see cref="PlaceholderUrl"/>.</summary>
    public static bool IsPlaceholderUrl(string? url) =>
        url is not null && url.Contains("/" + PendingPathSegment + "/", StringComparison.Ordinal);

    /// <summary>
    /// Uploads every local file that has not been uploaded before, one request at a time, and
    /// returns the complete source-to-URL map. Each URL is recorded as soon as its request
    /// succeeds, so a failure part-way through does not repeat the files already sent.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> UploadAsync(
        CopyImagePlan plan,
        IDetailImageStore store,
        INaverCommerceClient naver,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(naver);

        // Identical files under different names are uploaded once.
        List<DetailImageFile> pending =
        [
            .. plan.LocalFiles
                .Where(file => store.FindUploadedUrl(file.Sha256) is null)
                .DistinctBy(static file => file.Sha256),
        ];

        foreach (List<DetailImageFile> batch in Batch(pending))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<string> urls = await naver
                .UploadProductImagesAsync(batch, cancellationToken)
                .ConfigureAwait(false);

            if (urls.Count != batch.Count)
            {
                throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                    detail: $"이미지 {batch.Count}장을 올렸지만 주소를 {urls.Count}개 받았습니다.");
            }

            for (int i = 0; i < batch.Count; i++)
            {
                if (!CopyImageSyntax.IsNaverHostedImageUrl(urls[i]))
                {
                    throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                        detail: "이미지 업로드 응답의 주소가 네이버 이미지 주소가 아닙니다.");
                }

                store.RecordUploadedUrl(batch[i].Sha256, urls[i]);
            }
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DetailImageFile file in plan.LocalFiles)
        {
            map[file.Source] = store.FindUploadedUrl(file.Sha256)
                ?? throw new StoreSyncException(SyncErrorCode.UnexpectedApiResponse,
                    detail: $"업로드한 이미지의 주소를 확인하지 못했습니다: {file.FileName}");
        }

        return map;
    }

    /// <summary>Splits files into requests of at most 10 files and under the byte limit.</summary>
    public static IEnumerable<List<DetailImageFile>> Batch(IEnumerable<DetailImageFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var current = new List<DetailImageFile>();
        long bytes = 0;

        foreach (DetailImageFile file in files)
        {
            if (file.Content.LongLength > MaxBytesPerUpload)
            {
                throw new StoreSyncException(SyncErrorCode.DetailImageInvalid,
                    detail: $"이미지 파일이 너무 큽니다: {file.FileName}");
            }

            if (current.Count == MaxFilesPerUpload || bytes + file.Content.LongLength > MaxBytesPerUpload)
            {
                yield return current;
                current = [];
                bytes = 0;
            }

            current.Add(file);
            bytes += file.Content.LongLength;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }
}
