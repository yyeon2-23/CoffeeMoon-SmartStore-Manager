namespace CoffeeMoon.StoreSync.Infrastructure.Storage;

/// <summary>
/// Every file location the application uses, all under the current user's LocalAppData.
/// Nothing is written to Program Files or a machine-wide location, which is what keeps daily
/// operation working without an administrator account.
/// </summary>
public sealed class AppPaths
{
    /// <summary>Vendor folder name.</summary>
    public const string VendorFolder = "CoffeeMoon";

    /// <summary>Application folder name.</summary>
    public const string ApplicationFolder = "StoreSync";

    /// <summary>Creates paths rooted at the current user's LocalAppData directory.</summary>
    public AppPaths()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            VendorFolder,
            ApplicationFolder))
    {
    }

    /// <summary>Creates paths rooted at an explicit directory. Used by tests.</summary>
    public AppPaths(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = rootDirectory;
    }

    /// <summary>Application data root.</summary>
    public string RootDirectory { get; }

    /// <summary>Rolling log directory.</summary>
    public string LogDirectory => Path.Combine(RootDirectory, "logs");

    /// <summary>Pre-update product backups.</summary>
    public string BackupDirectory => Path.Combine(RootDirectory, "backups");

    /// <summary>Managed-region templates.</summary>
    public string TemplateDirectory => Path.Combine(RootDirectory, "templates");

    /// <summary>SQLite operation journal.</summary>
    public string DatabaseFile => Path.Combine(RootDirectory, "store-sync.db");

    /// <summary>Non-secret settings file.</summary>
    public string SettingsFile => Path.Combine(RootDirectory, "settings.json");

    /// <summary>DPAPI-protected credential file.</summary>
    public string CredentialFile => Path.Combine(RootDirectory, "credentials.dat");

    /// <summary>Record of detail images already uploaded to Naver, keyed by file hash.</summary>
    public string ImageUploadRecordFile => Path.Combine(RootDirectory, "image-uploads.json");

    /// <summary>
    /// Default folder for detail images referenced from the copy:
    /// <c>문서\CoffeeMoon\상세페이지 이미지</c>. Kept under Documents so it is easy to find.
    /// </summary>
    public static string DefaultDetailImageFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        VendorFolder,
        "상세페이지 이미지");

    /// <summary>Log file name pattern passed to the rolling file sink.</summary>
    public string LogFilePattern => Path.Combine(LogDirectory, "store-sync-.log");

    /// <summary>SQLite connection string for the journal.</summary>
    public string DatabaseConnectionString => $"Data Source={DatabaseFile}";

    /// <summary>Creates every directory the application writes to.</summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(BackupDirectory);
        Directory.CreateDirectory(TemplateDirectory);
    }

    /// <summary>Backup subdirectory for one product.</summary>
    public string GetProductBackupDirectory(string originProductNo) =>
        Path.Combine(BackupDirectory, SanitizeFileNameComponent(originProductNo));

    /// <summary>Template file for one product.</summary>
    public string GetTemplateFile(string originProductNo) =>
        Path.Combine(TemplateDirectory, SanitizeFileNameComponent(originProductNo) + ".json");

    /// <summary>
    /// Reduces an identifier to characters that are always legal in a Windows file name.
    /// Product numbers are digits, but an operator can paste anything into Notion, so this must
    /// never let a stray separator escape the intended directory.
    /// </summary>
    public static string SanitizeFileNameComponent(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        Span<char> buffer = stackalloc char[Math.Min(value.Length, 64)];
        int written = 0;

        foreach (char c in value)
        {
            if (written == buffer.Length)
            {
                break;
            }

            buffer[written++] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }

        return written == 0 ? "unknown" : new string(buffer[..written]);
    }
}
