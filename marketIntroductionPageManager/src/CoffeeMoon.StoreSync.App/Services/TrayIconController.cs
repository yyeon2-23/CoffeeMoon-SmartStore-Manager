using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows;
using CoffeeMoon.StoreSync.Core.Abstractions;
using Microsoft.Extensions.Logging;
using WinForms = System.Windows.Forms;

namespace CoffeeMoon.StoreSync.App.Services;

/// <summary>The state shown by the notification-area icon.</summary>
public enum TrayState
{
    /// <summary>Waiting for the next poll.</summary>
    Idle,

    /// <summary>A cycle is running.</summary>
    Syncing,

    /// <summary>Polling is paused by the operator.</summary>
    Paused,

    /// <summary>Configuration is incomplete.</summary>
    ConfigurationError,

    /// <summary>An API call is failing.</summary>
    ApiError,

    /// <summary>The caller IP is not registered with Naver.</summary>
    IpError,
}

/// <summary>
/// Owns the notification-area icon, its Korean context menu and the balloon notifications.
///
/// A Windows Forms NotifyIcon is used rather than a packaged toast: it needs no app identity
/// registration, works from an unpackaged self-contained build, and its balloon tips surface as
/// ordinary Windows notifications.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly ILogger<TrayIconController> _logger;
    private readonly IServiceProvider _services;
    private WinForms.NotifyIcon? _notifyIcon;
    private Icon? _icon;
    private TrayState _state = TrayState.Idle;
    private string _detail = string.Empty;

    /// <summary>Initializes the controller.</summary>
    public TrayIconController(IServiceProvider services, ILogger<TrayIconController> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Raised when the operator picks a menu command.</summary>
    public event EventHandler<TrayCommand>? CommandInvoked;

    /// <summary>Creates the icon and menu.</summary>
    public void Initialize()
    {
        _icon = LoadIcon();

        var menu = new WinForms.ContextMenuStrip
        {
            // Korean menu text at a readable size on a high-DPI display.
            Font = new Font("Malgun Gothic", 9f),
        };

        menu.Items.Add(CreateItem("상태 보기", TrayCommand.ShowStatus));
        menu.Items.Add(CreateItem("지금 동기화", TrayCommand.SyncNow));
        menu.Items.Add(CreateItem("일시 정지", TrayCommand.TogglePause));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(CreateItem("설정", TrayCommand.ShowSettings));
        menu.Items.Add(CreateItem("처리 기록", TrayCommand.ShowHistory));
        menu.Items.Add(CreateItem("로그 폴더 열기", TrayCommand.OpenLogFolder));
        menu.Items.Add(CreateItem("상세페이지 이미지 폴더 열기", TrayCommand.OpenImageFolder));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(CreateItem("종료", TrayCommand.Exit));

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Visible = true,
            ContextMenuStrip = menu,
            Text = BuildTooltip(),
        };

        _notifyIcon.DoubleClick += (_, _) => Raise(TrayCommand.ShowStatus);

        _logger.LogInformation("알림 영역 아이콘을 표시했습니다.");
    }

    /// <summary>Updates the icon state and tooltip.</summary>
    public void SetState(TrayState state, string? detail = null)
    {
        _state = state;
        _detail = detail ?? string.Empty;

        if (_notifyIcon is not null)
        {
            _notifyIcon.Text = BuildTooltip();
        }
    }

    /// <summary>Updates the pause menu item text to reflect the current mode.</summary>
    public void SetPaused(bool paused)
    {
        if (_notifyIcon?.ContextMenuStrip is null)
        {
            return;
        }

        foreach (WinForms.ToolStripItem item in _notifyIcon.ContextMenuStrip.Items)
        {
            if (item.Tag is TrayCommand.TogglePause)
            {
                item.Text = paused ? "동기화 다시 시작" : "일시 정지";
            }
        }
    }

    /// <summary>Shows an informational balloon notification.</summary>
    public void ShowInformation(string title, string message) =>
        ShowBalloon(title, message, WinForms.ToolTipIcon.Info);

    /// <summary>Shows a warning balloon notification.</summary>
    public void ShowWarning(string title, string message) =>
        ShowBalloon(title, message, WinForms.ToolTipIcon.Warning);

    private void ShowBalloon(string title, string message, WinForms.ToolTipIcon icon)
    {
        if (_notifyIcon is null)
        {
            return;
        }

        // Windows truncates long balloon text; trim explicitly so the message stays readable.
        _notifyIcon.BalloonTipTitle = Truncate(title, 60);
        _notifyIcon.BalloonTipText = Truncate(message, 240);
        _notifyIcon.BalloonTipIcon = icon;
        _notifyIcon.ShowBalloonTip(10000);
    }

    private static string Truncate(string value, int limit) =>
        value.Length <= limit ? value : string.Concat(value.AsSpan(0, limit - 3), "...");

    private WinForms.ToolStripMenuItem CreateItem(string text, TrayCommand command)
    {
        var item = new WinForms.ToolStripMenuItem(text) { Tag = command };
        item.Click += (_, _) => Raise(command);
        return item;
    }

    private void Raise(TrayCommand command)
    {
        // Menu clicks arrive on the WinForms message loop, which is the WPF UI thread here, but
        // marshalling explicitly keeps this safe if that ever changes.
        Application.Current?.Dispatcher.Invoke(() => CommandInvoked?.Invoke(this, command));
    }

    private string BuildTooltip()
    {
        string state = _state switch
        {
            TrayState.Idle => "대기 중",
            TrayState.Syncing => "동기화 중",
            TrayState.Paused => "일시 정지",
            TrayState.ConfigurationError => "설정 필요",
            TrayState.ApiError => "연결 오류",
            TrayState.IpError => "네이버 API 허용 IP 오류",
            _ => "대기 중",
        };

        string tooltip = $"커피문 상세페이지 동기화 - {state}";
        if (_detail.Length > 0)
        {
            tooltip += $"\n{_detail}";
        }

        // The Windows tooltip field is limited to 127 characters.
        return tooltip.Length <= 127 ? tooltip : tooltip[..127];
    }

    private Icon LoadIcon()
    {
        // The icon is embedded so a portable copy of the folder cannot lose it.
        Assembly assembly = typeof(TrayIconController).Assembly;
        Uri uri = new("pack://application:,,,/Assets/app.ico", UriKind.Absolute);

        try
        {
            System.Windows.Resources.StreamResourceInfo info = Application.GetResourceStream(uri)
                ?? throw new FileNotFoundException("Embedded icon not found.");

            using Stream stream = info.Stream;
            return new Icon(stream);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            _logger.LogWarning(exception, "내장 아이콘을 불러오지 못해 기본 아이콘을 사용합니다.");

            string? path = assembly.Location;
            return (string.IsNullOrEmpty(path) ? null : Icon.ExtractAssociatedIcon(path))
                ?? SystemIcons.Application;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_notifyIcon is not null)
        {
            // Hide before disposing, otherwise a ghost icon can remain until the user hovers it.
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _icon?.Dispose();
        _icon = null;
    }
}

/// <summary>Commands available from the tray menu.</summary>
public enum TrayCommand
{
    /// <summary>Show the status window.</summary>
    ShowStatus,

    /// <summary>Run a cycle immediately.</summary>
    SyncNow,

    /// <summary>Pause or resume polling.</summary>
    TogglePause,

    /// <summary>Open the settings window.</summary>
    ShowSettings,

    /// <summary>Open the processing history.</summary>
    ShowHistory,

    /// <summary>Open the log folder in Explorer.</summary>
    OpenLogFolder,

    /// <summary>Open the detail image folder in Explorer, creating it when missing.</summary>
    OpenImageFolder,

    /// <summary>Exit the application.</summary>
    Exit,
}

/// <summary>Routes notification requests to the tray icon.</summary>
public sealed class TrayNotificationService : INotificationService
{
    private readonly IServiceProvider _services;

    /// <summary>Initializes the service.</summary>
    public TrayNotificationService(IServiceProvider services) =>
        _services = services ?? throw new ArgumentNullException(nameof(services));

    /// <inheritdoc />
    public void ShowInformation(string title, string message) =>
        Resolve()?.ShowInformation(title, message);

    /// <inheritdoc />
    public void ShowWarning(string title, string message) =>
        Resolve()?.ShowWarning(title, message);

    // Resolved lazily to avoid a circular dependency: the tray controller needs the provider.
    private TrayIconController? Resolve() =>
        _services.GetService(typeof(TrayIconController)) as TrayIconController;
}
