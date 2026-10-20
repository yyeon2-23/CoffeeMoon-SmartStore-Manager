using System.IO;
using System.Threading;
using System.Windows;
using CoffeeMoon.StoreSync.App.Services;
using CoffeeMoon.StoreSync.App.Windows;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Infrastructure;
using CoffeeMoon.StoreSync.Infrastructure.Logging;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.App;

/// <summary>
/// Application entry point.
///
/// The application lives in the notification area: no window is shown at startup, and closing the
/// main window only hides it. Shutdown happens exclusively through the tray menu, which is why
/// ShutdownMode is OnExplicitShutdown.
/// </summary>
public partial class App : Application
{
    /// <summary>Mutex name enforcing a single instance for this Windows user.</summary>
    private const string SingleInstanceMutexName = @"Local\CoffeeMoon.StoreSync.SingleInstance";

    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _services;
    private TrayIconController? _tray;
    private SyncWorker? _worker;
    private ILogger<App>? _logger;

    /// <summary>True when Windows started the application after sign-in.</summary>
    public bool StartedByWindows { get; private set; }

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnStartup(e);

        StartedByWindows = e.Args.Contains(
            Infrastructure.Windows.StartupRegistrar.StartupSwitch, StringComparer.OrdinalIgnoreCase);

        // A second instance would poll the same Notion queue and could claim the same row twice.
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "커피문 상세페이지 동기화가 이미 실행 중입니다.\n작업 표시줄 오른쪽 알림 영역에서 아이콘을 확인해 주세요.",
                "이미 실행 중",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            Shutdown();
            return;
        }

        var paths = new AppPaths();
        paths.EnsureDirectories();

        AppSettings bootstrapSettings = LoadSettingsSafely(paths);

        ILoggerFactory loggerFactory = LoggingSetup.CreateLoggerFactory(
            paths, bootstrapSettings.LogRetentionDays);

        var collection = new ServiceCollection();
        collection.AddSingleton(loggerFactory);
        collection.AddLogging();
        collection.AddStoreSyncInfrastructure(paths);
        collection.AddSingleton<INotificationService, TrayNotificationService>();
        collection.AddSingleton<TrayIconController>();
        collection.AddSingleton<SyncWorker>();
        collection.AddSingleton<AppCoordinator>();

        // Windows are transient: the coordinator owns their lifetime and reuses one at a time.
        collection.AddTransient<MainWindow>();
        collection.AddTransient<SetupWizardWindow>();

        _services = collection.BuildServiceProvider();
        _logger = _services.GetRequiredService<ILogger<App>>();

        _logger.LogInformation(
            "커피문 상세페이지 동기화를 시작합니다. (버전 {Version}, Windows 시작 실행 {Startup})",
            typeof(App).Assembly.GetName().Version?.ToString() ?? "0.1.0",
            StartedByWindows);

        // The journal must exist before anything queries history.
        _services.GetRequiredService<IOperationJournal>().Initialize();

        var coordinator = _services.GetRequiredService<AppCoordinator>();
        coordinator.ApplyStartupRegistration();

        _tray = _services.GetRequiredService<TrayIconController>();
        _tray.Initialize();

        _worker = _services.GetRequiredService<SyncWorker>();
        _worker.Start(StartedByWindows);

        // The wizard is the only thing that may open a window unprompted, and only when the
        // application has never been configured and Windows did not launch it silently.
        if (!bootstrapSettings.SetupCompleted && !StartedByWindows)
        {
            coordinator.ShowSetupWizard();
        }
        else if (!bootstrapSettings.SetupCompleted)
        {
            _tray.ShowWarning(
                "설정이 필요합니다",
                "Notion과 네이버 커머스 연결 설정이 완료되지 않았습니다. 알림 영역 아이콘을 눌러 설정해 주세요.");
        }
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        _logger?.LogInformation("애플리케이션을 종료합니다.");

        // Shutdown must not block Windows: the worker is given a short grace period only.
        _worker?.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        _tray?.Dispose();
        _services?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not the owning thread; the handle is closed below regardless.
            }

            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    /// <summary>Loads settings before logging exists, falling back to defaults on any failure.</summary>
    private static AppSettings LoadSettingsSafely(AppPaths paths)
    {
        try
        {
            using ILoggerFactory factory = LoggerFactory.Create(static builder => builder.ClearProviders());
            var store = new JsonSettingsStore(paths, factory.CreateLogger<JsonSettingsStore>());
            return store.Load();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }
}
