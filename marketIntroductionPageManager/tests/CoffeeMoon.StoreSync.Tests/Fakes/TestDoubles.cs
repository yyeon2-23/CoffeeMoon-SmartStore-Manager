using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using CoffeeMoon.StoreSync.Infrastructure.Notion;
using CoffeeMoon.StoreSync.Infrastructure.Security;

namespace CoffeeMoon.StoreSync.Tests.Fakes;

/// <summary>Clock whose value the test controls.</summary>
public sealed class FakeClock : IClock
{
    /// <summary>Initializes the clock at a fixed instant.</summary>
    public FakeClock(DateTimeOffset? start = null) =>
        UtcNow = start ?? new DateTimeOffset(2026, 7, 26, 3, 0, 0, TimeSpan.Zero);

    /// <inheritdoc />
    public DateTimeOffset UtcNow { get; set; }

    /// <summary>Moves the clock forward.</summary>
    public void Advance(TimeSpan amount) => UtcNow += amount;
}

/// <summary>In-memory settings store.</summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private AppSettings _settings;

    /// <summary>Initializes the store.</summary>
    public InMemorySettingsStore(AppSettings? initial = null) => _settings = initial ?? new AppSettings();

    /// <summary>Number of times settings were saved.</summary>
    public int SaveCount { get; private set; }

    /// <inheritdoc />
    public AppSettings Load() => _settings;

    /// <inheritdoc />
    public void Save(AppSettings settings)
    {
        _settings = settings;
        SaveCount++;
    }
}

/// <summary>In-memory credential store, used so tests never touch DPAPI or the file system.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private StoredCredentials _credentials;

    /// <summary>Initializes the store.</summary>
    public InMemorySecretStore(StoredCredentials? initial = null) =>
        _credentials = initial ?? new StoredCredentials();

    /// <inheritdoc />
    public bool Exists { get; private set; }

    /// <inheritdoc />
    public StoredCredentials Load() => _credentials;

    /// <inheritdoc />
    public void Save(StoredCredentials credentials)
    {
        _credentials = credentials;
        Exists = true;
    }

    /// <inheritdoc />
    public void Clear()
    {
        _credentials = new StoredCredentials();
        Exists = false;
    }
}

/// <summary>Reversible in-memory protector, so the secret store can be tested without DPAPI.</summary>
public sealed class ReversibleTestProtector : ISecretProtector
{
    /// <inheritdoc />
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        byte[] result = new byte[plaintext.Length];
        for (int i = 0; i < plaintext.Length; i++)
        {
            result[i] = (byte)(plaintext[i] ^ 0x5A);
        }

        return result;
    }

    /// <inheritdoc />
    public byte[] Unprotect(byte[] ciphertext) => Protect(ciphertext);
}

/// <summary>In-memory template store.</summary>
public sealed class InMemoryTemplateStore : ITemplateStore
{
    private readonly Dictionary<string, ManagedRegionTemplate> _templates = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ManagedRegionTemplate? Load(string originProductNo) =>
        _templates.TryGetValue(originProductNo, out ManagedRegionTemplate? value) ? value : null;

    /// <inheritdoc />
    public void Save(ManagedRegionTemplate regionTemplate)
    {
        ArgumentNullException.ThrowIfNull(regionTemplate);
        _templates[regionTemplate.OriginProductNo] = regionTemplate;
    }

    /// <inheritdoc />
    public void Delete(string originProductNo) => _templates.Remove(originProductNo);

    /// <inheritdoc />
    public IReadOnlyList<string> ListProducts() => [.. _templates.Keys];
}

/// <summary>In-memory backup store that records what was backed up.</summary>
public sealed class InMemoryBackupStore : IBackupStore
{
    private readonly Dictionary<string, List<ProductBackup>> _backups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _contents = new(StringComparer.Ordinal);
    private int _counter;

    /// <summary>Number of backups written.</summary>
    public int SaveCount { get; private set; }

    /// <inheritdoc />
    public string Save(string originProductNo, string readResponseJson, DateTimeOffset timestamp)
    {
        SaveCount++;
        string path = $"memory://{originProductNo}/{++_counter}.json";

        if (!_backups.TryGetValue(originProductNo, out List<ProductBackup>? list))
        {
            list = [];
            _backups[originProductNo] = list;
        }

        list.Insert(0, new ProductBackup(originProductNo, path, timestamp, readResponseJson.Length));
        _contents[path] = readResponseJson;

        return path;
    }

    /// <inheritdoc />
    public IReadOnlyList<ProductBackup> List(string originProductNo) =>
        _backups.TryGetValue(originProductNo, out List<ProductBackup>? list) ? list : [];

    /// <inheritdoc />
    public IReadOnlyList<string> ListProducts() => [.. _backups.Keys];

    /// <inheritdoc />
    public string Read(string filePath) => _contents[filePath];

    /// <inheritdoc />
    public int Prune(string originProductNo, int keepCount)
    {
        if (!_backups.TryGetValue(originProductNo, out List<ProductBackup>? list) || list.Count <= keepCount)
        {
            return 0;
        }

        int removed = list.Count - keepCount;
        list.RemoveRange(keepCount, removed);
        return removed;
    }
}

/// <summary>Records notifications instead of showing them.</summary>
public sealed class RecordingNotificationService : INotificationService
{
    /// <summary>Informational notifications raised.</summary>
    public List<(string Title, string Message)> Information { get; } = [];

    /// <summary>Warning notifications raised.</summary>
    public List<(string Title, string Message)> Warnings { get; } = [];

    /// <inheritdoc />
    public void ShowInformation(string title, string message) => Information.Add((title, message));

    /// <inheritdoc />
    public void ShowWarning(string title, string message) => Warnings.Add((title, message));
}

/// <summary>Returns a fixed public IP.</summary>
public sealed class StubPublicIpProvider : IPublicIpProvider
{
    private readonly string? _ip;

    /// <summary>Initializes the provider.</summary>
    public StubPublicIpProvider(string? ip = "203.0.113.10") => _ip = ip;

    /// <inheritdoc />
    public Task<string?> GetPublicIpv4Async(CancellationToken cancellationToken) => Task.FromResult(_ip);
}

/// <summary>Supplies fixed credentials to the API clients under test.</summary>
public sealed class StubCredentialProvider : INotionCredentialProvider, INaverCredentialProvider
{
    /// <summary>Notion token returned to the client.</summary>
    public string? NotionToken { get; set; } = "ntn_testtokenvalue000000000000000000000";

    /// <summary>Notion API version returned to the client.</summary>
    public string ApiVersion { get; set; } = "2026-03-11";

    /// <summary>Naver client id returned to the client.</summary>
    public string ClientId { get; set; } = "testClientId1234";

    /// <summary>
    /// Naver client secret returned to the client. This is a syntactically valid bcrypt salt used
    /// only by the test suite; it is not a credential for any real account.
    /// </summary>
    public string ClientSecret { get; set; } = "$2a$04$abcdefghijklmnopqrstuv";

    /// <summary>Seller account id returned to the client.</summary>
    public string? SellerAccountId { get; set; }

    /// <inheritdoc />
    public string? GetToken() => NotionToken;

    /// <inheritdoc />
    public string GetApiVersion() => ApiVersion;

    /// <inheritdoc />
    public (string ClientId, string ClientSecret, string? SellerAccountId) GetCredentials() =>
        (ClientId, ClientSecret, SellerAccountId);
}
