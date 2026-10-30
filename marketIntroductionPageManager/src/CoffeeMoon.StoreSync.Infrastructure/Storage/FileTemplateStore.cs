using System.Text.Json;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.DetailContent;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>Stores one managed-region template per product as a JSON file.</summary>
public sealed class FileTemplateStore : ITemplateStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly AppPaths _paths;
    private readonly ILogger<FileTemplateStore> _logger;

    /// <summary>Initializes the store.</summary>
    public FileTemplateStore(AppPaths paths, ILogger<FileTemplateStore> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public ManagedRegionTemplate? Load(string originProductNo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originProductNo);

        string path = _paths.GetTemplateFile(originProductNo);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(path);
            ManagedRegionTemplate? regionTemplate =
                JsonSerializer.Deserialize<ManagedRegionTemplate>(json, SerializerOptions);

            if (regionTemplate is null)
            {
                return null;
            }

            // A template whose stored hashes no longer match its own HTML cannot be trusted to
            // decide what is safe to overwrite, so it is rejected rather than repaired.
            if (!regionTemplate.HashesAreSelfConsistent())
            {
                _logger.LogError(
                    "상품 {OriginProductNo}의 상세페이지 영역 파일이 손상되었습니다. 영역을 다시 설정해야 합니다.",
                    originProductNo);

                return null;
            }

            return regionTemplate;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception,
                "상품 {OriginProductNo}의 상세페이지 영역 파일을 읽지 못했습니다.", originProductNo);

            return null;
        }
    }

    /// <inheritdoc />
    public void Save(ManagedRegionTemplate regionTemplate)
    {
        ArgumentNullException.ThrowIfNull(regionTemplate);

        _paths.EnsureDirectories();
        string json = JsonSerializer.Serialize(regionTemplate, SerializerOptions);
        AtomicFile.WriteAllText(_paths.GetTemplateFile(regionTemplate.OriginProductNo), json);

        _logger.LogInformation(
            "상품 {OriginProductNo}의 상세페이지 관리 영역을 저장했습니다. (고정 앞부분 {PrefixLength}자, 고정 뒷부분 {SuffixLength}자)",
            regionTemplate.OriginProductNo,
            regionTemplate.PrefixHtml.Length,
            regionTemplate.SuffixHtml.Length);
    }

    /// <inheritdoc />
    public void Delete(string originProductNo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originProductNo);

        string path = _paths.GetTemplateFile(originProductNo);
        if (File.Exists(path))
        {
            File.Delete(path);
            _logger.LogInformation("상품 {OriginProductNo}의 상세페이지 영역 설정을 삭제했습니다.", originProductNo);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListProducts()
    {
        if (!Directory.Exists(_paths.TemplateDirectory))
        {
            return [];
        }

        var products = new List<string>();
        foreach (string file in Directory.EnumerateFiles(_paths.TemplateDirectory, "*.json"))
        {
            // Read the product number from the file rather than the file name, because the file
            // name is a sanitized form and may not round-trip.
            try
            {
                ManagedRegionTemplate? regionTemplate =
                    JsonSerializer.Deserialize<ManagedRegionTemplate>(File.ReadAllText(file), SerializerOptions);

                if (regionTemplate is not null)
                {
                    products.Add(regionTemplate.OriginProductNo);
                }
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                _logger.LogWarning(exception, "영역 설정 파일을 건너뛰었습니다. (경로: {Path})", file);
            }
        }

        products.Sort(StringComparer.Ordinal);
        return products;
    }
}
