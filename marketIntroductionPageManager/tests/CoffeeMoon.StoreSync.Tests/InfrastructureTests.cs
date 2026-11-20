using System.Threading;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Http;
using CoffeeMoon.StoreSync.Infrastructure.Network;
using CoffeeMoon.StoreSync.Infrastructure.Security;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using CoffeeMoon.StoreSync.Infrastructure.Windows;
using CoffeeMoon.StoreSync.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CoffeeMoon.StoreSync.Tests;

/// <summary>
/// Storage, secret handling, redaction, startup registration and single-instance behaviour.
/// Every test that touches disk uses its own temporary directory so nothing reads or writes the
/// operator's real application data.
/// </summary>
public sealed class InfrastructureTests : IDisposable
{
    private readonly string _root;
    private readonly AppPaths _paths;

    /// <summary>Creates an isolated application data directory for this test class.</summary>
    public InfrastructureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "storesync-tests", Guid.NewGuid().ToString("N"));
        _paths = new AppPaths(_root);
        _paths.EnsureDirectories();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // A locked SQLite file must not fail the test run.
        }
    }

    // ---------- operation journal ----------

    private SqliteOperationJournal CreateJournal()
    {
        var journal = new SqliteOperationJournal(_paths, NullLogger<SqliteOperationJournal>.Instance);
        journal.Initialize();
        return journal;
    }

    [Fact]
    public void Journal_BeginOperation_CreatesAClaimedRecord()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        OperationRecord record = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);

        Assert.True(record.Id > 0);
        Assert.Equal(OperationState.Claimed, record.State);
        Assert.Equal(1, record.Attempt);
        Assert.Equal("hash-a", record.CopyHash);
        Assert.False(record.WasDryRun);
    }

    [Fact]
    public void Journal_BeginOperation_ReusesAnUnfinishedOperationForTheSameCopy()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        OperationRecord first = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);
        OperationRecord second = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);

        // The same in-flight work must not be duplicated into two operations.
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void Journal_BeginOperation_AfterFailure_StartsANewAttempt()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        OperationRecord first = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);
        journal.Fail(first.Id, SyncErrorCode.NetworkError, "일시 오류", now);

        OperationRecord second = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, second.Attempt);
    }

    [Fact]
    public void Journal_GetLastPublishedHash_ReturnsOnlyRealCompletedPublishes()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        // A dry run is not live in the store and must not suppress a later real publish.
        OperationRecord dryRun = journal.BeginOperation("page-1", "상품 A", "1000", "hash-dry", true, now);
        journal.Complete(dryRun.Id, PublishOutcomeKind.DryRun, now);
        Assert.Null(journal.GetLastPublishedHash("page-1"));

        // A failure does not count either.
        OperationRecord failed = journal.BeginOperation("page-1", "상품 A", "1000", "hash-failed", false, now);
        journal.Fail(failed.Id, SyncErrorCode.BadRequest, "실패", now);
        Assert.Null(journal.GetLastPublishedHash("page-1"));

        // A completed real publish does.
        OperationRecord published = journal.BeginOperation("page-1", "상품 A", "1000", "hash-live", false, now);
        journal.MarkPutSent(published.Id, "1000", "detail-hash", now);
        journal.MarkVerified(published.Id, now);
        journal.Complete(published.Id, PublishOutcomeKind.Published, now);

        Assert.Equal("hash-live", journal.GetLastPublishedHash("page-1"));
    }

    [Fact]
    public void Journal_GetLastPublishedHash_IsScopedToThePage()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        OperationRecord record = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);
        journal.Complete(record.Id, PublishOutcomeKind.Published, now);

        Assert.Equal("hash-a", journal.GetLastPublishedHash("page-1"));
        Assert.Null(journal.GetLastPublishedHash("page-2"));
    }

    [Fact]
    public void Journal_UnfinishedOperations_SurviveAReopen()
    {
        var now = DateTimeOffset.UtcNow;
        long claimedId;
        long sentId;

        using (SqliteOperationJournal journal = CreateJournal())
        {
            claimedId = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now).Id;

            sentId = journal.BeginOperation("page-2", "상품 B", "2000", "hash-b", false, now).Id;
            journal.MarkPutSent(sentId, "2000", "detail-hash-b", now);

            OperationRecord done = journal.BeginOperation("page-3", "상품 C", "3000", "hash-c", false, now);
            journal.Complete(done.Id, PublishOutcomeKind.Published, now);
        }

        // A fresh instance simulates the application restarting.
        using SqliteOperationJournal reopened = CreateJournal();
        IReadOnlyList<OperationRecord> unfinished = reopened.GetUnfinishedOperations();

        Assert.Equal(2, unfinished.Count);
        Assert.Contains(unfinished, record => record.Id == claimedId && record.State == OperationState.Claimed);

        OperationRecord sent = Assert.Single(unfinished, record => record.Id == sentId);
        Assert.Equal(OperationState.PutSent, sent.State);
        // The expected content hash must have survived, or recovery cannot verify.
        Assert.Equal("detail-hash-b", sent.ExpectedDetailHash);
    }

    [Fact]
    public void Journal_History_IsNewestFirstAndRecordsErrors()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        OperationRecord first = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, now);
        journal.Complete(first.Id, PublishOutcomeKind.Published, now);

        OperationRecord second = journal.BeginOperation("page-2", "상품 B", "2000", "hash-b", false, now);
        journal.Fail(second.Id, SyncErrorCode.IpNotAllowed, "허용 IP 오류 [GW.IP_NOT_ALLOWED]", now);

        IReadOnlyList<OperationRecord> history = journal.GetHistory(10);

        Assert.Equal(2, history.Count);
        Assert.Equal("page-2", history[0].PageId);
        Assert.Equal(SyncErrorCode.IpNotAllowed, history[0].ErrorCode);
        Assert.Contains("GW.IP_NOT_ALLOWED", history[0].ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Journal_PruneHistory_KeepsUnfinishedWork()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var old = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

        OperationRecord completed = journal.BeginOperation("page-1", "상품 A", "1000", "hash-a", false, old);
        journal.Complete(completed.Id, PublishOutcomeKind.Published, old);

        OperationRecord stillRunning = journal.BeginOperation("page-2", "상품 B", "2000", "hash-b", false, old);

        int removed = journal.PruneHistory(new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal(1, removed);
        Assert.Contains(journal.GetUnfinishedOperations(), record => record.Id == stillRunning.Id);
    }

    [Fact]
    public void Journal_StoresKoreanTextWithoutCorruption()
    {
        using SqliteOperationJournal journal = CreateJournal();
        var now = DateTimeOffset.UtcNow;

        const string productName = "커피문 원목 트레이 🎁";
        OperationRecord record = journal.BeginOperation("page-1", productName, "1000", "hash-a", false, now);
        journal.Fail(record.Id, SyncErrorCode.EmptyCopy, "최종 원고가 비어 있습니다.", now);

        OperationRecord stored = journal.GetHistory(1)[0];
        Assert.Equal(productName, stored.ProductName);
        Assert.Equal("최종 원고가 비어 있습니다.", stored.ErrorMessage);
    }

    // ---------- settings store ----------

    [Fact]
    public void SettingsStore_RoundTripsIncludingKoreanMappingAndEnums()
    {
        var store = new JsonSettingsStore(_paths, NullLogger<JsonSettingsStore>.Instance);

        AppSettings saved = new AppSettings
        {
            NotionDataSourceId = "11111111-2222-3333-4444-555555555555",
            DryRunEnabled = false,
            SyncEnabled = true,
            SetupCompleted = true,
            PollingIntervalSeconds = 90,
        }
        .WithMode("1000", Core.DetailContent.DetailContentMode.FullDetailContent)
        .WithFullReplacementConfirmation("1000", true);

        store.Save(saved);
        AppSettings loaded = store.Load();

        Assert.Equal(saved.NotionDataSourceId, loaded.NotionDataSourceId);
        Assert.False(loaded.DryRunEnabled);
        Assert.True(loaded.SyncEnabled);
        Assert.Equal(90, loaded.PollingIntervalSeconds);
        Assert.Equal(Core.DetailContent.DetailContentMode.FullDetailContent, loaded.GetMode("1000"));
        Assert.True(loaded.IsFullReplacementConfirmed("1000"));
        Assert.Equal("최종 원고", loaded.PropertyMapping.GetName(Core.Notion.NotionPropertyRole.FinalCopy));
    }

    [Fact]
    public void SettingsStore_MissingFile_ReturnsSafeDefaults()
    {
        var store = new JsonSettingsStore(_paths, NullLogger<JsonSettingsStore>.Instance);

        AppSettings settings = store.Load();

        // Dry-run on and sync off is the only safe default for a fresh install.
        Assert.True(settings.DryRunEnabled);
        Assert.False(settings.SyncEnabled);
        Assert.False(settings.SetupCompleted);
        Assert.Equal(60, settings.PollingIntervalSeconds);
        Assert.True(settings.StartWithWindows);
        Assert.Equal(20, settings.StartupDelaySeconds);
    }

    [Fact]
    public void SettingsStore_CorruptFile_FallsBackToDefaults()
    {
        File.WriteAllText(_paths.SettingsFile, "{ this is not valid json ");

        var store = new JsonSettingsStore(_paths, NullLogger<JsonSettingsStore>.Instance);

        Assert.True(store.Load().DryRunEnabled);
    }

    [Fact]
    public void SettingsFile_NeverContainsCredentials()
    {
        var store = new JsonSettingsStore(_paths, NullLogger<JsonSettingsStore>.Instance);
        store.Save(new AppSettings { NotionDataSourceId = "abc", SetupCompleted = true });

        string json = File.ReadAllText(_paths.SettingsFile);

        Assert.DoesNotContain("Token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ClientId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$2a$", json, StringComparison.Ordinal);
    }

    [Fact]
    public void EffectivePollingInterval_IsClamped()
    {
        Assert.Equal(TimeSpan.FromSeconds(15),
            new AppSettings { PollingIntervalSeconds = 1 }.EffectivePollingInterval);
        Assert.Equal(TimeSpan.FromSeconds(3600),
            new AppSettings { PollingIntervalSeconds = 99999 }.EffectivePollingInterval);
        Assert.Equal(TimeSpan.FromSeconds(60),
            new AppSettings { PollingIntervalSeconds = 60 }.EffectivePollingInterval);
    }

    // ---------- secret store ----------

    [Fact]
    public void SecretStore_RoundTripsThroughTheProtector()
    {
        var store = new FileSecretStore(
            _paths, new ReversibleTestProtector(), NullLogger<FileSecretStore>.Instance);

        var credentials = new StoredCredentials
        {
            NotionToken = "ntn_exampletokenvalue0000000000000000",
            NaverClientId = "exampleClientId",
            NaverClientSecret = "$2a$04$abcdefghijklmnopqrstuv",
            NaverSellerAccountId = "seller_1",
        };

        store.Save(credentials);
        StoredCredentials loaded = store.Load();

        Assert.Equal(credentials.NotionToken, loaded.NotionToken);
        Assert.Equal(credentials.NaverClientSecret, loaded.NaverClientSecret);
        Assert.True(loaded.IsComplete);
    }

    [Fact]
    public void SecretStore_FileOnDiskDoesNotContainThePlaintextSecret()
    {
        var store = new FileSecretStore(
            _paths, new ReversibleTestProtector(), NullLogger<FileSecretStore>.Instance);

        const string token = "ntn_exampletokenvalue0000000000000000";
        store.Save(new StoredCredentials { NotionToken = token });

        byte[] bytes = File.ReadAllBytes(_paths.CredentialFile);
        string asText = System.Text.Encoding.UTF8.GetString(bytes);

        Assert.DoesNotContain(token, asText, StringComparison.Ordinal);
    }

    [Fact]
    public void SecretStore_Clear_RemovesTheFile()
    {
        var store = new FileSecretStore(
            _paths, new ReversibleTestProtector(), NullLogger<FileSecretStore>.Instance);

        store.Save(new StoredCredentials { NotionToken = "ntn_abc0000000000000000000000000000" });
        Assert.True(store.Exists);

        store.Clear();

        Assert.False(store.Exists);
        Assert.False(File.Exists(_paths.CredentialFile));
        Assert.False(store.Load().HasNotionToken);
    }

    [Fact]
    public void SecretStore_UndecryptableFile_ReturnsEmptyRatherThanThrowing()
    {
        File.WriteAllBytes(_paths.CredentialFile, [1, 2, 3, 4, 5]);

        var store = new FileSecretStore(
            _paths, new ThrowingProtector(), NullLogger<FileSecretStore>.Instance);

        // A blob from another Windows account cannot be decrypted; the operator is asked to
        // re-enter credentials rather than the application crashing at startup.
        Assert.False(store.Load().HasNotionToken);
    }

    [Fact]
    public void StoredCredentials_ToStringNeverRevealsValues()
    {
        var credentials = new StoredCredentials
        {
            NotionToken = "ntn_verysecrettokenvalue000000000000",
            NaverClientSecret = "$2a$04$abcdefghijklmnopqrstuv",
        };

        string text = credentials.ToString();

        Assert.DoesNotContain("verysecret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("$2a$", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "(미설정)")]
    [InlineData("", "(미설정)")]
    [InlineData("short", "*****")]
    public void Mask_HidesShortValuesEntirely(string? value, string expected) =>
        Assert.Equal(expected, StoredCredentials.Mask(value));

    [Fact]
    public void Mask_LongValue_RevealsOnlyTheEdges()
    {
        string masked = StoredCredentials.Mask("ntn_abcdefghijklmnopqrstuvwxyz");

        Assert.StartsWith("ntn_", masked, StringComparison.Ordinal);
        Assert.EndsWith("wxyz", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("ghijkl", masked, StringComparison.Ordinal);
    }

    private sealed class ThrowingProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext;

        public byte[] Unprotect(byte[] ciphertext) =>
            throw new System.Security.Cryptography.CryptographicException("wrong user");
    }

    // ---------- redaction ----------

    [Theory]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig")]
    [InlineData("{\"access_token\":\"abc123def456ghi789\"}")]
    [InlineData("client_secret_sign=JDJhJDA0JGFiY2RlZmdoaWprbG1u")]
    [InlineData("token=ntn_supersecretvalue0000000000")]
    public void Redact_RemovesCredentialShapedText(string text)
    {
        string redacted = SecretRedactor.Redact(text);

        Assert.Contains(SecretRedactor.Placeholder, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_RemovesNotionTokensAndBcryptSecrets()
    {
        string redacted = SecretRedactor.Redact(
            "요청 실패: ntn_abcdefghijklmnopqrstuvwxyz012345 그리고 $2a$04$abcdefghijklmnopqrstuvXYZ");

        Assert.DoesNotContain("ntn_abcdefghij", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("$2a$04$", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_WithKnownSecrets_RemovesEvenUnrecognizableShapes()
    {
        const string secret = "an-arbitrary-value-with-no-pattern";

        string redacted = SecretRedactor.Redact($"응답 본문에 {secret} 이(가) 포함되어 있습니다.", secret);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_LeavesOrdinaryKoreanTextIntact()
    {
        const string message = "상품 1000의 상세페이지를 반영했습니다.";

        Assert.Equal(message, SecretRedactor.Redact(message));
    }

    [Fact]
    public void RedactAndTruncate_BoundsTheLength()
    {
        string redacted = SecretRedactor.RedactAndTruncate(new string('x', 5000), 100);

        Assert.True(redacted.Length < 130);
        Assert.EndsWith("...[생략]", redacted, StringComparison.Ordinal);
    }

    // ---------- public IP validation ----------

    [Theory]
    [InlineData("203.0.113.10", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.10", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.10.10", false)]
    [InlineData("100.100.50.1", false)]
    [InlineData("100.63.0.1", true)]
    [InlineData("224.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("not-an-ip", false)]
    [InlineData("", false)]
    public void IsPublicIpv4_RejectsNonRoutableAddresses(string text, bool expected) =>
        Assert.Equal(expected, PublicIpProvider.IsPublicIpv4(text, out _));

    [Fact]
    public void IsPublicIpv4_RejectsTheTailscaleCgnatRange()
    {
        // A 100.64.0.0/10 address is what a mesh VPN reports; registering it with Naver would
        // never authorize this PC's real traffic.
        Assert.False(PublicIpProvider.IsPublicIpv4("100.101.102.103", out _));
        Assert.False(PublicIpProvider.IsPublicIpv4("100.64.0.1", out _));
        Assert.False(PublicIpProvider.IsPublicIpv4("100.127.255.254", out _));
    }

    // ---------- startup registration ----------

    [Fact]
    public void BuildCommand_QuotesThePathAndAddsTheStartupSwitch()
    {
        string command = StartupRegistrar.BuildCommand(@"C:\Program Files\Coffee Moon\StoreSync\app.exe");

        Assert.Equal(
            "\"C:\\Program Files\\Coffee Moon\\StoreSync\\app.exe\" --startup",
            command);
    }

    [Fact]
    public void ExtractExecutablePath_HandlesQuotedAndUnquotedCommands()
    {
        Assert.Equal(@"C:\Program Files\App\a.exe",
            StartupRegistrar.ExtractExecutablePath("\"C:\\Program Files\\App\\a.exe\" --startup"));

        Assert.Equal(@"C:\App\a.exe",
            StartupRegistrar.ExtractExecutablePath(@"C:\App\a.exe --startup"));

        Assert.Equal(@"C:\App\a.exe",
            StartupRegistrar.ExtractExecutablePath(@"C:\App\a.exe"));

        Assert.Null(StartupRegistrar.ExtractExecutablePath(null));
        Assert.Null(StartupRegistrar.ExtractExecutablePath("   "));
    }

    [Fact]
    public void StartupRegistrar_RegistersAndUnregistersUnderTheCurrentUser()
    {
        string executable = Path.Combine(_root, "CoffeeMoon.StoreSync.exe");
        File.WriteAllText(executable, "stub");

        var registrar = new StartupRegistrar(NullLogger<StartupRegistrar>.Instance, executable);

        // Leave no trace even if an assertion fails partway through.
        try
        {
            registrar.Register();

            Assert.True(registrar.IsRegistered());

            string? command = registrar.GetRegisteredCommand();
            Assert.NotNull(command);
            Assert.Contains(StartupRegistrar.StartupSwitch, command, StringComparison.Ordinal);
            Assert.StartsWith("\"", command, StringComparison.Ordinal);
        }
        finally
        {
            registrar.Unregister();
        }

        Assert.False(registrar.IsRegistered());
        Assert.Null(registrar.GetRegisteredCommand());
    }

    [Fact]
    public void StartupRegistrar_IsNotRegistered_WhenTheEntryPointsElsewhere()
    {
        string mine = Path.Combine(_root, "mine.exe");
        string other = Path.Combine(_root, "other.exe");
        File.WriteAllText(mine, "stub");
        File.WriteAllText(other, "stub");

        var otherRegistrar = new StartupRegistrar(NullLogger<StartupRegistrar>.Instance, other);
        var myRegistrar = new StartupRegistrar(NullLogger<StartupRegistrar>.Instance, mine);

        try
        {
            otherRegistrar.Register();

            // An entry that points at a different install must be treated as not ours, so the
            // path is refreshed rather than silently left stale.
            Assert.False(myRegistrar.IsRegistered());
            Assert.True(otherRegistrar.IsRegistered());
        }
        finally
        {
            otherRegistrar.Unregister();
        }
    }

    [Fact]
    public void StartupRegistrar_Unregister_IsIdempotent()
    {
        var registrar = new StartupRegistrar(
            NullLogger<StartupRegistrar>.Instance, Path.Combine(_root, "none.exe"));

        registrar.Unregister();
        registrar.Unregister();

        Assert.False(registrar.IsRegistered());
    }

    // ---------- single instance ----------

    [Fact]
    public void SingleInstanceMutex_SecondAcquisitionIsRefused()
    {
        string name = @"Local\CoffeeMoon.StoreSync.Test." + Guid.NewGuid().ToString("N");

        using var first = new Mutex(initiallyOwned: true, name, out bool firstCreated);
        Assert.True(firstCreated);

        using var second = new Mutex(initiallyOwned: true, name, out bool secondCreated);
        Assert.False(secondCreated);
    }

    [Fact]
    public void SingleInstanceMutex_IsReacquirableAfterRelease()
    {
        string name = @"Local\CoffeeMoon.StoreSync.Test." + Guid.NewGuid().ToString("N");

        using (var first = new Mutex(initiallyOwned: true, name, out bool created))
        {
            Assert.True(created);
            first.ReleaseMutex();
        }

        using var second = new Mutex(initiallyOwned: true, name, out bool recreated);
        Assert.True(recreated);
    }

    // ---------- backups ----------

    [Fact]
    public void BackupStore_SavesListsAndPrunes()
    {
        var store = new FileBackupStore(_paths, NullLogger<FileBackupStore>.Instance);
        var now = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);

        for (int i = 0; i < 25; i++)
        {
            store.Save("1000", $"{{\"originProduct\":{{\"detailContent\":\"v{i}\"}}}}", now.AddSeconds(i));
        }

        Assert.Equal(25, store.List("1000").Count);
        Assert.Contains("1000", store.ListProducts());

        int removed = store.Prune("1000", 20);

        Assert.Equal(5, removed);
        Assert.Equal(20, store.List("1000").Count);
    }

    [Fact]
    public void BackupStore_ReadRejectsPathsOutsideTheBackupFolder()
    {
        var store = new FileBackupStore(_paths, NullLogger<FileBackupStore>.Instance);

        Assert.Throws<UnauthorizedAccessException>(
            () => store.Read(Path.Combine(_root, "settings.json")));
    }

    [Fact]
    public void BackupStore_RoundTripsTheStoredPayload()
    {
        var store = new FileBackupStore(_paths, NullLogger<FileBackupStore>.Instance);
        const string payload = """{"originProduct":{"detailContent":"<p>백업 내용</p>","salePrice":19000}}""";

        string path = store.Save("1000", payload, DateTimeOffset.UtcNow);

        Assert.Equal(payload, store.Read(path));
    }

    [Fact]
    public void AppPaths_AllPathsLiveUnderTheRoot()
    {
        Assert.StartsWith(_root, _paths.LogDirectory, StringComparison.Ordinal);
        Assert.StartsWith(_root, _paths.BackupDirectory, StringComparison.Ordinal);
        Assert.StartsWith(_root, _paths.TemplateDirectory, StringComparison.Ordinal);
        Assert.StartsWith(_root, _paths.DatabaseFile, StringComparison.Ordinal);
        Assert.StartsWith(_root, _paths.SettingsFile, StringComparison.Ordinal);
        Assert.StartsWith(_root, _paths.CredentialFile, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPaths_DefaultRootIsUnderLocalAppData()
    {
        var defaults = new AppPaths();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.StartsWith(localAppData, defaults.RootDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CoffeeMoon", defaults.RootDirectory, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1000", "1000")]
    [InlineData("../../etc/passwd", "______etc_passwd")]
    [InlineData(@"a\b", "a_b")]
    public void SanitizeFileNameComponent_RemovesPathSeparators(string input, string expected) =>
        Assert.Equal(expected, AppPaths.SanitizeFileNameComponent(input));

    // ---------- template store ----------

    [Fact]
    public void TemplateStore_RoundTripsAndRejectsCorruption()
    {
        var store = new FileTemplateStore(_paths, NullLogger<FileTemplateStore>.Instance);

        Core.DetailContent.ManagedRegionTemplate regionTemplate =
            Core.DetailContent.DetailContentComposer.CreateTemplate(
                "1000",
                "<div>앞</div><!--S--><p>본문</p><!--E--><div>뒤</div>",
                "<!--S-->",
                "<!--E-->",
                DateTimeOffset.UnixEpoch).Template!;

        store.Save(regionTemplate);

        Core.DetailContent.ManagedRegionTemplate? loaded = store.Load("1000");
        Assert.NotNull(loaded);
        Assert.Equal(regionTemplate.PrefixHtml, loaded.PrefixHtml);
        Assert.Equal(regionTemplate.SuffixHtml, loaded.SuffixHtml);
        Assert.Contains("1000", store.ListProducts());

        // Tamper with the stored HTML so it no longer matches its recorded hash.
        string file = _paths.GetTemplateFile("1000");
        File.WriteAllText(file, File.ReadAllText(file).Replace("앞", "변경됨", StringComparison.Ordinal));

        Assert.Null(store.Load("1000"));
    }

    [Fact]
    public void TemplateStore_Delete_RemovesTheTemplate()
    {
        var store = new FileTemplateStore(_paths, NullLogger<FileTemplateStore>.Instance);

        store.Save(Core.DetailContent.DetailContentComposer.CreateTemplate(
            "1000", "<a><!--S--><p>x</p><!--E--></a>", "<!--S-->", "<!--E-->",
            DateTimeOffset.UnixEpoch).Template!);

        store.Delete("1000");

        Assert.Null(store.Load("1000"));
        Assert.Empty(store.ListProducts());
    }

    // ---------- atomic writes ----------

    [Fact]
    public void AtomicFile_ReplacesContentAndLeavesNoTemporaryFile()
    {
        string path = Path.Combine(_root, "atomic.txt");

        AtomicFile.WriteAllText(path, "첫 번째 내용");
        AtomicFile.WriteAllText(path, "두 번째 내용");

        Assert.Equal("두 번째 내용", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void AtomicFile_WritesUtf8WithoutAByteOrderMark()
    {
        string path = Path.Combine(_root, "nobom.txt");

        AtomicFile.WriteAllText(path, "한글");

        byte[] bytes = File.ReadAllBytes(path);
        Assert.NotEqual(0xEF, bytes[0]);
    }
}
