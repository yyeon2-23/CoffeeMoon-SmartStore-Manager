using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;

namespace CoffeeMoon.StoreSync.Core.Abstractions;

/// <summary>Reads and writes the non-secret settings file.</summary>
public interface ISettingsStore
{
    /// <summary>Loads settings, returning defaults when no file exists yet.</summary>
    AppSettings Load();

    /// <summary>Persists settings atomically.</summary>
    void Save(AppSettings settings);
}

/// <summary>
/// Encrypted credential storage. The implementation must bind the ciphertext to the current
/// Windows user so a copied file is useless on another account or machine.
/// </summary>
public interface ISecretStore
{
    /// <summary>Loads stored credentials, returning an empty record when none exist.</summary>
    StoredCredentials Load();

    /// <summary>Encrypts and stores credentials.</summary>
    void Save(StoredCredentials credentials);

    /// <summary>Deletes all stored credentials.</summary>
    void Clear();

    /// <summary>True when a credential file exists.</summary>
    bool Exists { get; }
}

/// <summary>Per-product managed-region templates.</summary>
public interface ITemplateStore
{
    /// <summary>Loads the template for a product, or null when none is configured.</summary>
    ManagedRegionTemplate? Load(string originProductNo);

    /// <summary>Saves or replaces a template.</summary>
    void Save(ManagedRegionTemplate regionTemplate);

    /// <summary>Deletes a template.</summary>
    void Delete(string originProductNo);

    /// <summary>Origin product numbers that have a template.</summary>
    IReadOnlyList<string> ListProducts();
}

/// <summary>A stored pre-update snapshot of a product.</summary>
/// <param name="OriginProductNo">Product the backup belongs to.</param>
/// <param name="FilePath">Full path of the backup file.</param>
/// <param name="CreatedAt">When the backup was written.</param>
/// <param name="SizeBytes">File size.</param>
public readonly record struct ProductBackup(
    string OriginProductNo,
    string FilePath,
    DateTimeOffset CreatedAt,
    long SizeBytes);

/// <summary>
/// Timestamped local backups of the full product payload.
/// A backup is written before every real update, so a bad publish can always be reverted from
/// the exact payload the store had beforehand.
/// </summary>
public interface IBackupStore
{
    /// <summary>Writes a backup of a read response and returns its path.</summary>
    string Save(string originProductNo, string readResponseJson, DateTimeOffset timestamp);

    /// <summary>Lists backups for a product, newest first.</summary>
    IReadOnlyList<ProductBackup> List(string originProductNo);

    /// <summary>Lists every product that has at least one backup.</summary>
    IReadOnlyList<string> ListProducts();

    /// <summary>Reads a backup file.</summary>
    string Read(string filePath);

    /// <summary>Deletes the oldest backups beyond the retention count and returns how many went.</summary>
    int Prune(string originProductNo, int keepCount);
}

/// <summary>Discovers the public IPv4 address Naver will see.</summary>
public interface IPublicIpProvider
{
    /// <summary>
    /// Returns the current public IPv4 address, or null when it cannot be determined.
    /// Implementations must never report a private, loopback or CGNAT-range address, because
    /// registering one of those with Naver would silently never work.
    /// </summary>
    Task<string?> GetPublicIpv4Async(CancellationToken cancellationToken);
}

/// <summary>Manages the per-user Windows startup entry.</summary>
public interface IStartupRegistrar
{
    /// <summary>True when the startup entry currently points at this executable.</summary>
    bool IsRegistered();

    /// <summary>Creates or updates the startup entry.</summary>
    void Register();

    /// <summary>Removes the startup entry.</summary>
    void Unregister();

    /// <summary>The command line the startup entry holds, for display in settings.</summary>
    string? GetRegisteredCommand();
}

/// <summary>Shows Windows notifications from the notification area.</summary>
public interface INotificationService
{
    /// <summary>Shows an informational notification.</summary>
    void ShowInformation(string title, string message);

    /// <summary>Shows a warning or error notification.</summary>
    void ShowWarning(string title, string message);
}

/// <summary>Abstracts the clock so time-dependent behaviour is testable.</summary>
public interface IClock
{
    /// <summary>Current instant.</summary>
    DateTimeOffset UtcNow { get; }
}

/// <summary>Default clock backed by the system time.</summary>
public sealed class SystemClock : IClock
{
    /// <summary>Shared instance.</summary>
    public static SystemClock Instance { get; } = new();

    /// <inheritdoc />
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
