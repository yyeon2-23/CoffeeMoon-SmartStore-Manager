using System.Net;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using CoffeeMoon.StoreSync.Infrastructure.Network;
using CoffeeMoon.StoreSync.Infrastructure.Notion;
using CoffeeMoon.StoreSync.Infrastructure.Security;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using CoffeeMoon.StoreSync.Infrastructure.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure;

/// <summary>Reads credentials from the secret store on each request.</summary>
internal sealed class SecretStoreCredentialProvider : INotionCredentialProvider, INaverCredentialProvider
{
    private readonly ISecretStore _secretStore;
    private readonly ISettingsStore _settingsStore;

    public SecretStoreCredentialProvider(ISecretStore secretStore, ISettingsStore settingsStore)
    {
        _secretStore = secretStore;
        _settingsStore = settingsStore;
    }

    // Credentials are read per call rather than cached, so replacing them in Settings takes
    // effect on the next request without restarting the application.
    public string? GetToken() => _secretStore.Load().NotionToken;

    public string GetApiVersion() => _settingsStore.Load().NotionApiVersion;

    public (string ClientId, string ClientSecret, string? SellerAccountId) GetCredentials()
    {
        StoredCredentials credentials = _secretStore.Load();
        return (
            credentials.NaverClientId ?? string.Empty,
            credentials.NaverClientSecret ?? string.Empty,
            credentials.NaverSellerAccountId);
    }
}

/// <summary>Service registration for the infrastructure layer.</summary>
public static class DependencyInjection
{
    /// <summary>Registers every infrastructure service and the orchestrator.</summary>
    public static IServiceCollection AddStoreSyncInfrastructure(
        this IServiceCollection services,
        AppPaths? paths = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        AppPaths resolvedPaths = paths ?? new AppPaths();
        resolvedPaths.EnsureDirectories();

        services.AddSingleton(resolvedPaths);
        services.AddSingleton<IClock>(SystemClock.Instance);

        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton<ISecretStore, FileSecretStore>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<ITemplateStore, FileTemplateStore>();
        services.AddSingleton<IBackupStore, FileBackupStore>();
        services.AddSingleton(provider => new FileDetailImageStore(
            provider.GetRequiredService<AppPaths>(),
            provider.GetRequiredService<ISettingsStore>(),
            provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<ILogger<FileDetailImageStore>>()));
        services.AddSingleton<IDetailImageStore>(provider => provider.GetRequiredService<FileDetailImageStore>());
        services.AddSingleton<IStartupRegistrar, StartupRegistrar>();

        services.AddSingleton<SqliteOperationJournal>();
        services.AddSingleton<IOperationJournal>(provider =>
            provider.GetRequiredService<SqliteOperationJournal>());

        services.AddSingleton<SecretStoreCredentialProvider>();
        services.AddSingleton<INotionCredentialProvider>(provider =>
            provider.GetRequiredService<SecretStoreCredentialProvider>());
        services.AddSingleton<INaverCredentialProvider>(provider =>
            provider.GetRequiredService<SecretStoreCredentialProvider>());

        services.AddSingleton<INaverSignatureGenerator, NaverSignatureGenerator>();

        // Explicit timeouts on every client: a hung request must not stall the poll loop.
        services.AddHttpClient<INotionClient, NotionClient>(client =>
        {
            client.BaseAddress = new Uri(NotionClient.DefaultBaseAddress);
            client.Timeout = TimeSpan.FromSeconds(60);
        }).ConfigurePrimaryHttpMessageHandler(CreateHandler);

        services.AddHttpClient<INaverCommerceClient, NaverCommerceClient>(client =>
        {
            client.BaseAddress = new Uri(NaverCommerceClient.DefaultBaseAddress);
            client.Timeout = TimeSpan.FromSeconds(60);
        }).ConfigurePrimaryHttpMessageHandler(CreateHandler);

        services.AddHttpClient<IPublicIpProvider, PublicIpProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(CreateHandler);

        services.AddSingleton<SyncOrchestrator>();

        return services;
    }

    /// <summary>
    /// Builds the HTTP handler used by every client.
    /// TLS certificate validation is left at the platform default on purpose: there is no
    /// override, no pinning bypass and no way to disable it from configuration.
    /// </summary>
    private static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false,
    };
}
