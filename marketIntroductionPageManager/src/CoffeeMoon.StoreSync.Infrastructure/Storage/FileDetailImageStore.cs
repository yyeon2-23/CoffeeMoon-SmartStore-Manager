using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Images;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>
/// Reads detail images from one folder on this PC and remembers which ones were uploaded.
///
/// The copy comes from Notion, which other people may be able to edit, so a path in the copy is
/// treated as untrusted: it must be relative, stay inside the folder after resolution, name a
/// regular JPEG, PNG or GIF file whose bytes match that format, and fit the upload size limit.
/// </summary>
public sealed class FileDetailImageStore : IDetailImageStore
{
    /// <summary>Largest single image accepted. Naver limits one request to 10MB in total.</summary>
    public const long MaxFileBytes = 9_000_000;

    private static readonly string[] AllowedExtensions = [".jpg", ".jpeg", ".png", ".gif"];

    private static readonly JsonSerializerOptions RecordOptions = new() { WriteIndented = true };

    private readonly AppPaths _paths;
    private readonly ISettingsStore _settingsStore;
    private readonly IClock _clock;
    private readonly ILogger<FileDetailImageStore> _logger;
    private readonly string? _defaultFolderOverride;
    private readonly Lock _gate = new();

    private Dictionary<string, string>? _uploaded;

    /// <summary>Initializes the store.</summary>
    /// <param name="paths">Application data paths; the upload record lives there.</param>
    /// <param name="settingsStore">Settings holding an optional custom image folder.</param>
    /// <param name="clock">Clock for upload timestamps.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="defaultFolderOverride">Default folder to use instead of Documents (tests).</param>
    public FileDetailImageStore(
        AppPaths paths,
        ISettingsStore settingsStore,
        IClock clock,
        ILogger<FileDetailImageStore> logger,
        string? defaultFolderOverride = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _defaultFolderOverride = defaultFolderOverride;
    }

    /// <inheritdoc />
    public string RootDirectory
    {
        get
        {
            string? configured = _settingsStore.Load().DetailImageFolder;
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
            {
                return Path.GetFullPath(configured);
            }

            return Path.GetFullPath(_defaultFolderOverride ?? AppPaths.DefaultDetailImageFolder);
        }
    }

    /// <summary>Creates the image folder if it does not exist yet and returns its path.</summary>
    public string EnsureRootDirectory()
    {
        string root = RootDirectory;
        Directory.CreateDirectory(root);
        return root;
    }

    /// <inheritdoc />
    public DetailImageFile Load(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw Invalid("이미지 줄에 파일 이름이 비어 있습니다.");
        }

        string relative = source.Trim().Replace('\\', '/');
        string[] segments = relative.Split('/');

        if (relative.StartsWith('/')
            || relative.Contains(':', StringComparison.Ordinal)
            || Path.IsPathRooted(relative)
            || segments.Any(static segment => segment.Length == 0 || segment is "." or ".."))
        {
            throw Invalid($"이미지는 상세페이지 이미지 폴더 안의 파일 이름으로만 지정할 수 있습니다: {source}");
        }

        string root = RootDirectory;
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        string fullPath = Path.GetFullPath(Path.Combine([root, .. segments]));
        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid($"이미지 경로가 상세페이지 이미지 폴더를 벗어납니다: {source}");
        }

        string extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
        {
            throw Invalid($"JPG, PNG, GIF 파일만 넣을 수 있습니다: {source}");
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw Invalid($"이미지 파일을 찾을 수 없습니다: {source} (폴더: {root})");
        }

        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
        {
            throw Invalid($"바로 가기나 링크 파일은 넣을 수 없습니다: {source}");
        }

        if (info.Length == 0 || info.Length > MaxFileBytes)
        {
            throw Invalid($"이미지 파일 크기는 0보다 크고 9MB 이하여야 합니다: {source}");
        }

        byte[] content = File.ReadAllBytes(fullPath);
        string contentType = DetectContentType(content)
            ?? throw Invalid($"이미지 파일 형식을 확인할 수 없습니다: {source}");

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        return new DetailImageFile(source, info.Name, contentType, content, sha256);
    }

    /// <inheritdoc />
    public string? FindUploadedUrl(string sha256)
    {
        lock (_gate)
        {
            return LoadRecord().TryGetValue(sha256, out string? url) ? url : null;
        }
    }

    /// <inheritdoc />
    public void RecordUploadedUrl(string sha256, string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        lock (_gate)
        {
            Dictionary<string, string> record = LoadRecord();
            record[sha256] = url;

            var images = new JsonObject();
            foreach (KeyValuePair<string, string> pair in record.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                images[pair.Key] = pair.Value;
            }

            var document = new JsonObject
            {
                ["version"] = 1,
                ["updatedAt"] = _clock.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["images"] = images,
            };

            AtomicFile.WriteAllText(_paths.ImageUploadRecordFile, document.ToJsonString(RecordOptions));
        }
    }

    /// <summary>Identifies JPEG, PNG and GIF by their signatures; anything else returns null.</summary>
    public static string? DetectContentType(ReadOnlySpan<byte> content)
    {
        if (content.Length >= 3 && content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (content.Length >= 8 && content[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (content.Length >= 6 && (content[..6].SequenceEqual("GIF87a"u8) || content[..6].SequenceEqual("GIF89a"u8)))
        {
            return "image/gif";
        }

        return null;
    }

    private Dictionary<string, string> LoadRecord()
    {
        if (_uploaded is not null)
        {
            return _uploaded;
        }

        var record = new Dictionary<string, string>(StringComparer.Ordinal);
        string file = _paths.ImageUploadRecordFile;

        if (File.Exists(file))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file))?["images"] is JsonObject images)
                {
                    foreach (KeyValuePair<string, JsonNode?> pair in images)
                    {
                        if (pair.Value is JsonValue value && value.TryGetValue(out string? url)
                            && !string.IsNullOrWhiteSpace(url))
                        {
                            record[pair.Key] = url;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                // A damaged record only costs a re-upload; it must not block publishing.
                _logger.LogWarning(exception, "이미지 업로드 기록을 읽지 못했습니다. 필요한 이미지는 다시 올립니다.");
            }
        }

        _uploaded = record;
        return record;
    }

    private static StoreSyncException Invalid(string detail) =>
        new(SyncErrorCode.DetailImageInvalid, detail: detail);
}
