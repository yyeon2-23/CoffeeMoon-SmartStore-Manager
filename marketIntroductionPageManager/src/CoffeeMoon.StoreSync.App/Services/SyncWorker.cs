using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Network;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.App.Services;

/// <summary>Snapshot of everything the status dashboard shows.</summary>
public sealed record SyncStatusSnapshot
{
    /// <summary>True while the worker loop is alive.</summary>
    public bool IsRunning { get; init; }

    /// <summary>True while a cycle is executing.</summary>
    public bool IsSyncing { get; init; }

    /// <summary>True when the operator paused polling.</summary>
    public bool IsPaused { get; init; }

    /// <summary>Whether dry-run is enabled.</summary>
    public bool DryRun { get; init; }

    /// <summary>When Notion was last polled.</summary>
    public DateTimeOffset? LastCheckedAt { get; init; }

    /// <summary>When a publish last succeeded.</summary>
    public DateTimeOffset? LastPublishedAt { get; init; }

    /// <summary>Rows waiting in the queue at the last poll.</summary>
    public int PendingCount { get; init; }

    /// <summary>Current public IPv4 address.</summary>
    public string? PublicIpv4 { get; init; }

    /// <summary>Korean description of the Notion connection state.</summary>
    public string NotionState { get; init; } = "확인되지 않음";

    /// <summary>Korean description of the Naver authentication state.</summary>
    public string NaverState { get; init; } = "확인되지 않음";

    /// <summary>Korean description of the last error, when there is one.</summary>
    public string? LastError { get; init; }

    /// <summary>True when publishing is halted by an unregistered IP.</summary>
    public bool HaltedByIpError { get; init; }

    /// <summary>Tray state implied by this snapshot.</summary>
    public TrayState ToTrayState()
    {
        if (HaltedByIpError)
        {
            return TrayState.IpError;
        }

        if (IsPaused)
        {
            return TrayState.Paused;
        }

        if (IsSyncing)
        {
            return TrayState.Syncing;
        }

        if (LastError is not null)
        {
            return TrayState.ApiError;
        }

        return TrayState.Idle;
    }
}

/// <summary>
/// Background polling loop.
///
/// One cycle at a time, one product at a time. The loop waits on a signal rather than sleeping in
/// small increments, so "지금 동기화" is immediate and shutdown does not hold Windows back.
/// </summary>
public sealed class SyncWorker : IDisposable
{
    private readonly SyncOrchestrator _orchestrator;
    private readonly ISettingsStore _settingsStore;
    private readonly IPublicIpProvider _publicIpProvider;
    private readonly IOperationJournal _journal;
    private readonly INotificationService _notifications;
    private readonly IClock _clock;
    private readonly ILogger<SyncWorker> _logger;

    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wakeUp = new(0, 1);
    private readonly SemaphoreSlim _cycleGate = new(1, 1);

    private Task? _loop;
    private SyncStatusSnapshot _status = new();
    private bool _paused;

    /// <summary>Initializes the worker.</summary>
    public SyncWorker(
        SyncOrchestrator orchestrator,
        ISettingsStore settingsStore,
        IPublicIpProvider publicIpProvider,
        IOperationJournal journal,
        INotificationService notifications,
        IClock clock,
        ILogger<SyncWorker> logger)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _publicIpProvider = publicIpProvider ?? throw new ArgumentNullException(nameof(publicIpProvider));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _orchestrator.PublishingHalted += OnPublishingHalted;
    }

    /// <summary>Raised whenever the status snapshot changes.</summary>
    public event EventHandler<SyncStatusSnapshot>? StatusChanged;

    /// <summary>Raised for each processed item, so open windows can refresh.</summary>
    public event EventHandler<PublishOutcome>? ItemProcessed;

    /// <summary>Current status snapshot.</summary>
    public SyncStatusSnapshot Status => _status;

    /// <summary>True when polling is paused.</summary>
    public bool IsPaused => _paused;

    /// <summary>Starts the loop.</summary>
    /// <param name="delayForStartup">
    /// True when Windows launched the application at sign-in, in which case the first poll is
    /// delayed so the network stack has time to come up.
    /// </param>
    public void Start(bool delayForStartup)
    {
        _orchestrator.ItemProcessed += OnItemProcessed;
        _loop = Task.Run(() => RunLoopAsync(delayForStartup, _shutdown.Token));
        Publish(_status with { IsRunning = true });
    }

    /// <summary>Requests an immediate cycle.</summary>
    public void TriggerNow()
    {
        if (_wakeUp.CurrentCount == 0)
        {
            _wakeUp.Release();
        }
    }

    /// <summary>Pauses or resumes polling.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        _logger.LogInformation("동기화 상태를 변경했습니다: {State}", paused ? "일시 정지" : "실행");

        Publish(_status with { IsPaused = paused });

        if (!paused)
        {
            TriggerNow();
        }
    }

    /// <summary>Signals the loop to stop and waits briefly for it to finish.</summary>
    public async Task StopAsync(TimeSpan graceful)
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);

        if (_loop is null)
        {
            return;
        }

        try
        {
            // Never block Windows shutdown: after the grace period the process exits regardless.
            await _loop.WaitAsync(graceful).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("동기화 작업이 제한 시간 내에 종료되지 않아 그대로 종료합니다.");
        }
    }

    /// <summary>Runs one cycle now and returns its result, used by the manual test buttons.</summary>
    public async Task<SyncCycleResult?> RunOnceAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);

        return await ExecuteCycleAsync(linked.Token).ConfigureAwait(false);
    }

    private async Task RunLoopAsync(bool delayForStartup, CancellationToken cancellationToken)
    {
        try
        {
            if (delayForStartup)
            {
                AppSettings settings = _settingsStore.Load();
                int delaySeconds = Math.Clamp(settings.StartupDelaySeconds, 0, 600);

                _logger.LogInformation(
                    "Windows 로그인 후 시작되었습니다. {Seconds}초 후 첫 확인을 시작합니다.", delaySeconds);

                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
            }

            // Waiting for connectivity avoids a spurious "연결 오류" on a machine that signs in
            // before Wi-Fi has associated.
            if (!await PublicIpProvider.WaitForNetworkAsync(TimeSpan.FromMinutes(2), cancellationToken)
                .ConfigureAwait(false))
            {
                _logger.LogWarning("네트워크 연결을 확인하지 못했습니다. 계속 시도합니다.");
            }

            await RefreshPublicIpAsync(cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                AppSettings settings = _settingsStore.Load();

                if (!_paused && settings.SyncEnabled && settings.SetupCompleted)
                {
                    await ExecuteCycleAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    Publish(_status with
                    {
                        IsSyncing = false,
                        IsPaused = _paused,
                        DryRun = settings.DryRunEnabled,
                        NotionState = settings.SetupCompleted ? _status.NotionState : "설정 필요",
                    });
                }

                TimeSpan interval = settings.EffectivePollingInterval;

                try
                {
                    // Either the interval elapses or "지금 동기화" releases the semaphore.
                    await _wakeUp.WaitAsync(interval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception exception)
        {
            _logger.LogCritical(exception, "동기화 루프가 예상하지 못한 오류로 중단되었습니다.");
            Publish(_status with { IsRunning = false, LastError = "동기화 루프가 중단되었습니다. 프로그램을 다시 시작해 주세요." });
        }
        finally
        {
            Publish(_status with { IsRunning = false, IsSyncing = false });
        }
    }

    private async Task<SyncCycleResult?> ExecuteCycleAsync(CancellationToken cancellationToken)
    {
        // Only one cycle at a time: a manual trigger during a running cycle waits rather than
        // starting a second pass over the same queue.
        if (!await _cycleGate.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("이미 동기화가 진행 중이므로 이번 요청은 건너뜁니다.");
            return null;
        }

        try
        {
            AppSettings settings = _settingsStore.Load();
            Publish(_status with { IsSyncing = true, DryRun = settings.DryRunEnabled, LastError = null });

            SyncCycleResult result = await _orchestrator.RunCycleAsync(cancellationToken).ConfigureAwait(false);

            DateTimeOffset? lastSuccess = result.Outcomes
                .Where(static outcome => outcome.Kind == PublishOutcomeKind.Published)
                .Select(static outcome => (DateTimeOffset?)outcome.CompletedAt)
                .LastOrDefault() ?? _status.LastPublishedAt;

            settings = _settingsStore.Load();

            Publish(_status with
            {
                IsSyncing = false,
                IsPaused = _paused,
                DryRun = settings.DryRunEnabled,
                LastCheckedAt = _clock.UtcNow,
                LastPublishedAt = lastSuccess,
                PendingCount = result.QueueLength,
                NotionState = "정상",
                NaverState = result.HaltedByIpError ? "허용 IP 오류" : "정상",
                HaltedByIpError = result.HaltedByIpError || settings.PublishingHaltedByIpError,
                LastError = null,
            });

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (StoreSyncException exception)
        {
            HandleCycleFailure(exception, exception.Code, exception.ToNotionErrorMessage());
            return null;
        }
        catch (Exception exception)
        {
            HandleCycleFailure(exception, SyncErrorCode.UnknownError,
                "예상하지 못한 오류로 동기화를 완료하지 못했습니다.");
            return null;
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    private void HandleCycleFailure(Exception exception, SyncErrorCode code, string message)
    {
        _logger.LogError(exception, "동기화 주기 실행에 실패했습니다. ({Code})", code);

        AppSettings settings = _settingsStore.Load();

        Publish(_status with
        {
            IsSyncing = false,
            IsPaused = _paused,
            DryRun = settings.DryRunEnabled,
            LastCheckedAt = _clock.UtcNow,
            LastError = message,
            NotionState = code == SyncErrorCode.NotionSchemaInvalid ? "속성 구성 오류" : _status.NotionState,
            NaverState = code == SyncErrorCode.IpNotAllowed ? "허용 IP 오류" : _status.NaverState,
            HaltedByIpError = settings.PublishingHaltedByIpError || code == SyncErrorCode.IpNotAllowed,
        });

        // Only surface a notification for problems the operator has to act on; a transient
        // network blip resolves itself and would otherwise notify every minute.
        if (code.DeservesNotification())
        {
            _notifications.ShowWarning("동기화 오류", message);
        }
    }

    private async Task RefreshPublicIpAsync(CancellationToken cancellationToken)
    {
        string? ip = await _publicIpProvider.GetPublicIpv4Async(cancellationToken).ConfigureAwait(false);
        Publish(_status with { PublicIpv4 = ip });
    }

    /// <summary>Re-reads the public IP address, used by the settings window.</summary>
    public Task RefreshPublicIpAsync() => RefreshPublicIpAsync(_shutdown.Token);

    private void OnItemProcessed(object? sender, PublishOutcome outcome)
    {
        ItemProcessed?.Invoke(this, outcome);

        // A background success is intentionally silent; only failures and manual tests notify.
        if (outcome.Kind == PublishOutcomeKind.Failed && outcome.ErrorCode.DeservesNotification())
        {
            _notifications.ShowWarning("반영 실패", outcome.ToKoreanSummary());
        }
    }

    private void OnPublishingHalted(object? sender, string message)
    {
        _notifications.ShowWarning("네이버 API 허용 IP 오류", message);
        Publish(_status with { HaltedByIpError = true, NaverState = "허용 IP 오류", LastError = message });
    }

    private void Publish(SyncStatusSnapshot snapshot)
    {
        _status = snapshot;
        StatusChanged?.Invoke(this, snapshot);
    }

    /// <summary>Most recent journal entries, for the history window.</summary>
    public IReadOnlyList<OperationRecord> GetHistory(int limit) => _journal.GetHistory(limit);

    /// <inheritdoc />
    public void Dispose()
    {
        _orchestrator.ItemProcessed -= OnItemProcessed;
        _orchestrator.PublishingHalted -= OnPublishingHalted;

        _shutdown.Dispose();
        _wakeUp.Dispose();
        _cycleGate.Dispose();
    }
}
