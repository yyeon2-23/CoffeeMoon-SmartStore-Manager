using System.Text;
using System.Text.Json;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Security;

/// <summary>
/// Credential store backed by an encrypted file.
/// The plaintext JSON exists only inside a byte array that is cleared immediately after use, and
/// it is never written to disk, logged, or included in exception messages.
/// </summary>
public sealed class FileSecretStore : ISecretStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
    };

    private readonly AppPaths _paths;
    private readonly ISecretProtector _protector;
    private readonly ILogger<FileSecretStore> _logger;

    /// <summary>Initializes the store.</summary>
    public FileSecretStore(AppPaths paths, ISecretProtector protector, ILogger<FileSecretStore> logger)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public bool Exists => File.Exists(_paths.CredentialFile);

    /// <inheritdoc />
    public StoredCredentials Load()
    {
        if (!Exists)
        {
            return new StoredCredentials();
        }

        byte[]? plaintext = null;
        try
        {
            byte[] ciphertext = File.ReadAllBytes(_paths.CredentialFile);
            plaintext = _protector.Unprotect(ciphertext);

            return JsonSerializer.Deserialize<StoredCredentials>(plaintext, SerializerOptions)
                ?? new StoredCredentials();
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException
            or JsonException
            or IOException
            or UnauthorizedAccessException)
        {
            // Never include the exception's data in a user-facing message: a DPAPI failure here
            // means a different Windows user or machine, not a problem the operator can debug.
            _logger.LogError(exception,
                "저장된 인증 정보를 복호화하지 못했습니다. 인증 정보를 다시 입력해야 합니다. (경로: {Path})",
                _paths.CredentialFile);

            return new StoredCredentials();
        }
        finally
        {
            if (plaintext is not null)
            {
                Array.Clear(plaintext);
            }
        }
    }

    /// <inheritdoc />
    public void Save(StoredCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        _paths.EnsureDirectories();

        byte[]? plaintext = null;
        try
        {
            plaintext = JsonSerializer.SerializeToUtf8Bytes(credentials, SerializerOptions);
            byte[] ciphertext = _protector.Protect(plaintext);

            AtomicFile.WriteAllBytes(_paths.CredentialFile, ciphertext);
            _logger.LogInformation("인증 정보를 암호화하여 저장했습니다. {Summary}", credentials.ToString());
        }
        finally
        {
            if (plaintext is not null)
            {
                Array.Clear(plaintext);
            }
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (!Exists)
        {
            return;
        }

        try
        {
            // Overwrite before deleting so the ciphertext does not linger in unallocated space.
            long length = new FileInfo(_paths.CredentialFile).Length;
            if (length is > 0 and < 1024 * 1024)
            {
                File.WriteAllBytes(_paths.CredentialFile, new byte[length]);
            }

            File.Delete(_paths.CredentialFile);
            _logger.LogInformation("저장된 인증 정보를 삭제했습니다.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "인증 정보 파일을 삭제하지 못했습니다.");
            throw;
        }
    }

    /// <summary>Reports what is stored without revealing any value, for the settings window.</summary>
    public string DescribeStoredCredentials()
    {
        StoredCredentials credentials = Load();
        var builder = new StringBuilder();

        builder.Append("Notion 토큰: ").Append(StoredCredentials.Mask(credentials.NotionToken)).Append('\n');
        builder.Append("네이버 애플리케이션 ID: ").Append(StoredCredentials.Mask(credentials.NaverClientId)).Append('\n');
        builder.Append("네이버 애플리케이션 시크릿: ").Append(StoredCredentials.Mask(credentials.NaverClientSecret)).Append('\n');
        builder.Append("판매자 계정 ID: ").Append(StoredCredentials.Mask(credentials.NaverSellerAccountId));

        return builder.ToString();
    }
}
