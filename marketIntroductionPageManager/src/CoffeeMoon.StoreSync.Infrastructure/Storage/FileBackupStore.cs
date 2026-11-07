using System.Globalization;
using CoffeeMoon.StoreSync.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>
/// Timestamped JSON backups of the complete product read response, one directory per product.
/// Backups are the only way to undo a bad publish, so pruning is bounded by count and never
/// touched by an application update.
/// </summary>
public sealed class FileBackupStore : IBackupStore
{
    private const string FileNameTimestampFormat = "yyyyMMdd-HHmmss-fff";
    private const string FileNamePrefix = "origin-product-";

    private readonly AppPaths _paths;
    private readonly ILogger<FileBackupStore> _logger;

    /// <summary>Initializes the store.</summary>
    public FileBackupStore(AppPaths paths, ILogger<FileBackupStore> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string Save(string originProductNo, string readResponseJson, DateTimeOffset timestamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originProductNo);
        ArgumentNullException.ThrowIfNull(readResponseJson);

        string directory = _paths.GetProductBackupDirectory(originProductNo);
        Directory.CreateDirectory(directory);

        // Local time in the file name so the operator can find a backup by when they published.
        string stamp = timestamp.ToLocalTime().ToString(FileNameTimestampFormat, CultureInfo.InvariantCulture);
        string path = Path.Combine(directory, $"{FileNamePrefix}{stamp}.json");

        // A same-millisecond collision would otherwise overwrite the earlier backup.
        int suffix = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, $"{FileNamePrefix}{stamp}-{suffix}.json");
            suffix++;
        }

        AtomicFile.WriteAllText(path, readResponseJson);
        _logger.LogInformation(
            "상품 {OriginProductNo}의 수정 전 원본을 백업했습니다. (경로: {Path})", originProductNo, path);

        return path;
    }

    /// <inheritdoc />
    public IReadOnlyList<ProductBackup> List(string originProductNo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originProductNo);

        string directory = _paths.GetProductBackupDirectory(originProductNo);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var backups = new List<ProductBackup>();
        foreach (string file in Directory.EnumerateFiles(directory, FileNamePrefix + "*.json"))
        {
            var info = new FileInfo(file);
            backups.Add(new ProductBackup(
                originProductNo,
                file,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                info.Length));
        }

        backups.Sort(static (left, right) => right.CreatedAt.CompareTo(left.CreatedAt));
        return backups;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListProducts()
    {
        if (!Directory.Exists(_paths.BackupDirectory))
        {
            return [];
        }

        var products = new List<string>();
        foreach (string directory in Directory.EnumerateDirectories(_paths.BackupDirectory))
        {
            products.Add(Path.GetFileName(directory));
        }

        products.Sort(StringComparer.Ordinal);
        return products;
    }

    /// <inheritdoc />
    public string Read(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        // Confine reads to the backup directory so a stored path cannot be used to read
        // arbitrary files if it is ever influenced by remote data.
        string fullPath = Path.GetFullPath(filePath);
        string backupRoot = Path.GetFullPath(_paths.BackupDirectory);

        if (!fullPath.StartsWith(backupRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"백업 폴더 밖의 파일은 읽을 수 없습니다: {filePath}");
        }

        return File.ReadAllText(fullPath);
    }

    /// <inheritdoc />
    public int Prune(string originProductNo, int keepCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keepCount, 1);

        IReadOnlyList<ProductBackup> backups = List(originProductNo);
        if (backups.Count <= keepCount)
        {
            return 0;
        }

        int removed = 0;
        for (int i = keepCount; i < backups.Count; i++)
        {
            try
            {
                File.Delete(backups[i].FilePath);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "오래된 백업을 삭제하지 못했습니다. (경로: {Path})", backups[i].FilePath);
            }
        }

        if (removed > 0)
        {
            _logger.LogInformation(
                "상품 {OriginProductNo}의 오래된 백업 {Count}개를 정리했습니다. (최근 {KeepCount}개 유지)",
                originProductNo, removed, keepCount);
        }

        return removed;
    }
}
