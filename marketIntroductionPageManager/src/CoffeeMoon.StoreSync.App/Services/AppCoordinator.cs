using System.Diagnostics;
using System.IO;
using System.Windows;
using CoffeeMoon.StoreSync.App.Windows;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.App.Services;

/// <summary>
/// Connects tray commands to windows and keeps the tray state in step with the worker.
/// Windows are reused rather than recreated so the operator never ends up with several settings
/// windows disagreeing about the same file.
/// </summary>
public sealed class AppCoordinator
{
    private readonly IServiceProvider _services;
    private readonly TrayIconController _tray;
    private readonly SyncWorker _worker;
    private readonly ISettingsStore _settingsStore;
    private readonly IStartupRegistrar _startupRegistrar;
    private readonly AppPaths _paths;
    private readonly FileDetailImageStore _images;
    private readonly ILogger<AppCoordinator> _logger;

    private MainWindow? _mainWindow;
    private SetupWizardWindow? _wizardWindow;

    /// <summary>Initializes the coordinator and subscribes to tray and worker events.</summary>
    public AppCoordinator(
        IServiceProvider services,
        TrayIconController tray,
        SyncWorker worker,
        ISettingsStore settingsStore,
        IStartupRegistrar startupRegistrar,
        AppPaths paths,
        FileDetailImageStore images,
        ILogger<AppCoordinator> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _tray = tray ?? throw new ArgumentNullException(nameof(tray));
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _startupRegistrar = startupRegistrar ?? throw new ArgumentNullException(nameof(startupRegistrar));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _images = images ?? throw new ArgumentNullException(nameof(images));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _tray.CommandInvoked += OnTrayCommand;
        _worker.StatusChanged += OnStatusChanged;
    }

    /// <summary>
    /// Brings the Windows startup entry in line with the saved setting.
    /// Run on every launch because the executable path changes when the application is reinstalled
    /// to a different folder, which would otherwise leave a stale entry that silently fails.
    /// </summary>
    public void ApplyStartupRegistration()
    {
        AppSettings settings = _settingsStore.Load();

        try
        {
            if (settings.StartWithWindows)
            {
                if (!_startupRegistrar.IsRegistered())
                {
                    _startupRegistrar.Register();
                }
            }
            else if (_startupRegistrar.IsRegistered())
            {
                _startupRegistrar.Unregister();
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(exception, "Windows 시작 시 자동 실행 설정을 적용하지 못했습니다.");
        }
    }

    /// <summary>Opens the first-run wizard.</summary>
    public void ShowSetupWizard()
    {
        if (_wizardWindow is not null)
        {
            _wizardWindow.Activate();
            return;
        }

        _wizardWindow = _services.GetRequiredService<SetupWizardWindow>();
        _wizardWindow.Closed += (_, _) =>
        {
            _wizardWindow = null;
            ApplyStartupRegistration();
            _worker.TriggerNow();
        };

        _wizardWindow.Show();
    }

    /// <summary>Opens the main window on a specific tab.</summary>
    public void ShowMainWindow(string? tabName = null)
    {
        if (_mainWindow is null)
        {
            _mainWindow = _services.GetRequiredService<MainWindow>();
            _mainWindow.Closed += (_, _) => _mainWindow = null;
            _mainWindow.Show();
        }
        else
        {
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }

            _mainWindow.Show();
            _mainWindow.Activate();
        }

        if (tabName is not null)
        {
            _mainWindow.SelectTab(tabName);
        }
    }

    private void OnTrayCommand(object? sender, TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.ShowStatus:
                ShowMainWindow(MainWindow.StatusTab);
                break;

            case TrayCommand.SyncNow:
                RunManualSync();
                break;

            case TrayCommand.TogglePause:
                _worker.SetPaused(!_worker.IsPaused);
                _tray.SetPaused(_worker.IsPaused);
                break;

            case TrayCommand.ShowSettings:
                ShowMainWindow(MainWindow.ConnectionTab);
                break;

            case TrayCommand.ShowHistory:
                ShowMainWindow(MainWindow.HistoryTab);
                break;

            case TrayCommand.OpenLogFolder:
                OpenLogFolder();
                break;

            case TrayCommand.OpenImageFolder:
                OpenImageFolder();
                break;

            case TrayCommand.Exit:
                Application.Current.Shutdown();
                break;

            default:
                break;
        }
    }

    private void RunManualSync()
    {
        AppSettings settings = _settingsStore.Load();

        if (!settings.SetupCompleted)
        {
            _tray.ShowWarning("설정이 필요합니다", "먼저 설정 창에서 Notion과 네이버 연결을 완료해 주세요.");
            ShowSetupWizard();
            return;
        }

        if (settings.PublishingHaltedByIpError)
        {
            _tray.ShowWarning(
                "허용 IP 오류로 중단된 상태입니다",
                "설정 창의 '네이버 연결 테스트'를 먼저 성공해야 반영이 다시 시작됩니다.");

            ShowMainWindow(MainWindow.ConnectionTab);
            return;
        }

        _worker.TriggerNow();
    }

    private void OpenImageFolder()
    {
        try
        {
            string folder = _images.EnsureRootDirectory();

            // UseShellExecute is required to hand a folder path to Explorer.
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true,
            })?.Dispose();
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(exception, "상세페이지 이미지 폴더를 열지 못했습니다.");
        }
    }

    private void OpenLogFolder()
    {
        try
        {
            _paths.EnsureDirectories();

            // UseShellExecute is required to hand a folder path to Explorer.
            Process.Start(new ProcessStartInfo
            {
                FileName = _paths.LogDirectory,
                UseShellExecute = true,
            })?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException)
        {
            _logger.LogError(exception, "로그 폴더를 열지 못했습니다.");
            _tray.ShowWarning("폴더를 열 수 없습니다", _paths.LogDirectory);
        }
    }

    private void OnStatusChanged(object? sender, SyncStatusSnapshot snapshot)
    {
        string detail = snapshot.HaltedByIpError
            ? "네이버 API 센터에 현재 공용 IP를 등록해 주세요."
            : snapshot.LastError
                ?? (snapshot.DryRun ? "시험 실행 모드" : $"대기 항목 {snapshot.PendingCount}개");

        Application.Current?.Dispatcher.Invoke(() =>
        {
            _tray.SetState(snapshot.ToTrayState(), detail);
            _tray.SetPaused(snapshot.IsPaused);
        });
    }
}
