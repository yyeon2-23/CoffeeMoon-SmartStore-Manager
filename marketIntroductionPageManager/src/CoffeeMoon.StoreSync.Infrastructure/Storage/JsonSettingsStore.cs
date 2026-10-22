using System.Text.Json;
using System.Text.Json.Serialization;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>Persists <see cref="AppSettings"/> as indented JSON under LocalAppData.</summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        // Korean property names and values must survive the round trip unescaped so the file
        // stays readable if the operator ever opens it.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly AppPaths _paths;
    private readonly ILogger<JsonSettingsStore> _logger;
    private readonly object _gate = new();

    /// <summary>Initializes the store.</summary>
    public JsonSettingsStore(AppPaths paths, ILogger<JsonSettingsStore> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public AppSettings Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_paths.SettingsFile))
            {
                return new AppSettings();
            }

            try
            {
                string json = File.ReadAllText(_paths.SettingsFile);
                AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
                if (settings is null)
                {
                    return new AppSettings();
                }

                // A settings file written by a newer version may omit a mapping; fall back to
                // defaults rather than starting with an empty mapping that fails validation.
                return settings.PropertyMapping is null
                    ? settings with { PropertyMapping = NotionDefaults() }
                    : settings;
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                _logger.LogError(exception,
                    "설정 파일을 읽지 못해 기본 설정으로 시작합니다. (경로: {Path})", _paths.SettingsFile);

                return new AppSettings();
            }
        }
    }

    /// <inheritdoc />
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_gate)
        {
            _paths.EnsureDirectories();

            string json = JsonSerializer.Serialize(settings, SerializerOptions);
            AtomicFile.WriteAllText(_paths.SettingsFile, json);

            _logger.LogDebug("설정을 저장했습니다.");
        }
    }

    private static Core.Notion.NotionPropertyMapping NotionDefaults() =>
        Core.Notion.NotionPropertyMapping.CreateDefault();
}
