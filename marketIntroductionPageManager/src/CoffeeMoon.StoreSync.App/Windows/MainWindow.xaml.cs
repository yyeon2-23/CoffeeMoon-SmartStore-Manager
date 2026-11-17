using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CoffeeMoon.StoreSync.App.Services;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Images;
using CoffeeMoon.StoreSync.Core.Naver;
using CoffeeMoon.StoreSync.Core.Notion;
using CoffeeMoon.StoreSync.Core.Sync;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using CoffeeMoon.StoreSync.Infrastructure.Security;
using CoffeeMoon.StoreSync.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.App.Windows;

/// <summary>
/// The single operator-facing window, one tab per section.
///
/// Closing hides rather than disposes: the application keeps running in the notification area, and
/// re-opening should show the same state the operator left behind.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>Tag of the status tab.</summary>
    public const string StatusTab = "status";

    /// <summary>Tag of the connection settings tab.</summary>
    public const string ConnectionTab = "connection";

    /// <summary>Tag of the history tab.</summary>
    public const string HistoryTab = "history";

    private readonly SyncWorker _worker;
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretStore _secretStore;
    private readonly INotionClient _notion;
    private readonly INaverCommerceClient _naver;
    private readonly ITemplateStore _templates;
    private readonly IBackupStore _backups;
    private readonly IClock _clock;
    private readonly AppPaths _paths;
    private readonly IDetailImageStore _images;
    private readonly ILogger<MainWindow> _logger;

    private readonly ObservableCollection<MappingRow> _mappingRows = [];
    private readonly ObservableCollection<PublishQueueItem> _queue = [];
    private readonly ObservableCollection<OperationRecord> _history = [];
    private readonly ObservableCollection<ProductBackup> _backupList = [];

    private NotionSchema? _schema;
    private string? _loadedDetailContent;
    private string? _loadedDetailProductNo;

    /// <summary>Initializes the window.</summary>
    public MainWindow(
        SyncWorker worker,
        ISettingsStore settingsStore,
        ISecretStore secretStore,
        INotionClient notion,
        INaverCommerceClient naver,
        ITemplateStore templates,
        IBackupStore backups,
        IClock clock,
        AppPaths paths,
        IDetailImageStore images,
        ILogger<MainWindow> logger)
    {
        _worker = worker;
        _settingsStore = settingsStore;
        _secretStore = secretStore;
        _notion = notion;
        _naver = naver;
        _templates = templates;
        _backups = backups;
        _clock = clock;
        _paths = paths;
        _images = images;
        _logger = logger;

        InitializeComponent();

        MappingGrid.ItemsSource = _mappingRows;
        QueueGrid.ItemsSource = _queue;
        HistoryGrid.ItemsSource = _history;
        BackupGrid.ItemsSource = _backupList;

        StatusBarVersion.Text = "버전 "
            + (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");

        _worker.StatusChanged += OnWorkerStatusChanged;
        _worker.ItemProcessed += OnWorkerItemProcessed;

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>Selects a tab by its tag.</summary>
    public void SelectTab(string tag)
    {
        foreach (object item in Tabs.Items)
        {
            if (item is TabItem tab && string.Equals(tab.Tag as string, tag, StringComparison.Ordinal))
            {
                Tabs.SelectedItem = tab;
                return;
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadSettingsIntoUi();
        ApplyStatus(_worker.Status);
        RefreshHistory();
        RefreshTemplateList();
        RefreshBackupProducts();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _worker.StatusChanged -= OnWorkerStatusChanged;
        _worker.ItemProcessed -= OnWorkerItemProcessed;
    }

    private void LoadSettingsIntoUi()
    {
        AppSettings settings = _settingsStore.Load();

        NotionDatabaseBox.Text = settings.NotionDatabaseId ?? settings.NotionDataSourceId ?? string.Empty;
        SyncEnabledCheck.IsChecked = settings.SyncEnabled;
        DryRunCheck.IsChecked = settings.DryRunEnabled;
        StartupCheck.IsChecked = settings.StartWithWindows;
        IntervalBox.Text = settings.PollingIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        StartupDelayBox.Text = settings.StartupDelaySeconds.ToString(CultureInfo.InvariantCulture);
        BackupKeepBox.Text = settings.MaxBackupsPerProduct.ToString(CultureInfo.InvariantCulture);
        LogRetentionBox.Text = settings.LogRetentionDays.ToString(CultureInfo.InvariantCulture);

        StoredCredentials credentials = _secretStore.Load();
        NaverClientIdBox.Text = credentials.NaverClientId ?? string.Empty;
        NaverAccountIdBox.Text = credentials.NaverSellerAccountId ?? string.Empty;
        NotionTokenStatus.Text = credentials.HasNotionToken ? "저장됨" : "미설정";
        NaverSecretStatus.Text = string.IsNullOrWhiteSpace(credentials.NaverClientSecret) ? "미설정" : "저장됨";

        StoredCredentialsText.Text = DescribeStoredCredentials(credentials);

        try
        {
            var registrar = new Infrastructure.Windows.StartupRegistrar(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Windows.StartupRegistrar>.Instance);

            StartupCommandText.Text = registrar.GetRegisteredCommand() ?? "(등록되지 않음)";
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException)
        {
            StartupCommandText.Text = "(확인할 수 없음)";
        }
    }

    private static string DescribeStoredCredentials(StoredCredentials credentials)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Notion 토큰            : {StoredCredentials.Mask(credentials.NotionToken)}");
        builder.AppendLine($"네이버 애플리케이션 ID : {StoredCredentials.Mask(credentials.NaverClientId)}");
        builder.AppendLine($"네이버 시크릿          : {StoredCredentials.Mask(credentials.NaverClientSecret)}");
        builder.Append($"판매자 계정 ID         : {StoredCredentials.Mask(credentials.NaverSellerAccountId)}");
        return builder.ToString();
    }

    // ---------- status ----------

    private void OnWorkerStatusChanged(object? sender, SyncStatusSnapshot snapshot) =>
        Dispatcher.Invoke(() => ApplyStatus(snapshot));

    private void OnWorkerItemProcessed(object? sender, PublishOutcome outcome) =>
        Dispatcher.Invoke(RefreshHistory);

    private void ApplyStatus(SyncStatusSnapshot snapshot)
    {
        AppSettings settings = _settingsStore.Load();

        RunStateText.Text = snapshot switch
        {
            { IsPaused: true } => "일시 정지",
            { IsSyncing: true } => "동기화 중",
            { IsRunning: true } => settings.SyncEnabled ? "대기 중" : "자동 동기화 꺼짐",
            _ => "중지됨",
        };

        LastCheckText.Text = FormatLocal(snapshot.LastCheckedAt, settings);
        LastPublishText.Text = FormatLocal(snapshot.LastPublishedAt, settings);
        PendingText.Text = snapshot.PendingCount.ToString(CultureInfo.InvariantCulture);
        PublicIpText.Text = snapshot.PublicIpv4 ?? "확인되지 않음";
        NotionStateText.Text = snapshot.NotionState;
        NaverStateText.Text = snapshot.NaverState;
        DryRunText.Text = snapshot.DryRun ? "켜짐 (실제 반영하지 않음)" : "꺼짐 (실제 반영함)";
        PauseButton.Content = snapshot.IsPaused ? "동기화 다시 시작" : "일시 정지";

        StatusBarText.Text = snapshot.LastError ?? "준비";

        if (snapshot.HaltedByIpError)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertTitle.Text = "네이버 API 허용 IP 오류로 반영이 중단되었습니다.";
            AlertMessage.Text =
                $"네이버 커머스 API 센터의 허용 IP 목록에 현재 공용 IPv4 주소({snapshot.PublicIpv4 ?? "확인되지 않음"})를 등록한 뒤, "
                + "아래 버튼으로 연결 테스트를 성공해야 반영이 다시 시작됩니다. "
                + "대기 중인 Notion 요청은 그대로 남아 있습니다.";
            AlertActionButton.Visibility = Visibility.Visible;
        }
        else if (snapshot.LastError is not null)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertTitle.Text = "최근 오류가 있었습니다.";
            AlertMessage.Text = snapshot.LastError;
            AlertActionButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            AlertBanner.Visibility = Visibility.Collapsed;
        }
    }

    private static string FormatLocal(DateTimeOffset? value, AppSettings settings) =>
        value is null
            ? "없음"
            : TimeZoneInfo.ConvertTime(value.Value, settings.ResolveTimeZone())
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private async void OnRefreshIpClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("공용 IP 확인", async () =>
        {
            await _worker.RefreshPublicIpAsync().ConfigureAwait(true);
            ApplyStatus(_worker.Status);
        }).ConfigureAwait(true);

    private void OnSyncNowClick(object sender, RoutedEventArgs e) => _worker.TriggerNow();

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        _worker.SetPaused(!_worker.IsPaused);
        ApplyStatus(_worker.Status);
    }

    private void OnOpenLogFolderClick(object sender, RoutedEventArgs e) => OpenFolder(_paths.LogDirectory);

    // ---------- connection ----------

    private async void OnTestNotionClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("Notion 연결 테스트", async () =>
        {
            SaveNotionTokenIfEntered();

            NotionConnectionTestResult result = await _notion
                .TestConnectionAsync(CancellationToken.None).ConfigureAwait(true);

            NotionResultText.Text = result.KoreanMessage;
            NotionTokenStatus.Text = result.Succeeded ? "저장됨 / 정상" : "확인 실패";
        }).ConfigureAwait(true);

    private void OnSaveNotionTokenClick(object sender, RoutedEventArgs e)
    {
        SaveNotionTokenIfEntered();
        LoadSettingsIntoUi();
        NotionResultText.Text = "Notion 토큰을 암호화하여 저장했습니다.";
    }

    private void SaveNotionTokenIfEntered()
    {
        string token = NotionTokenBox.Password;
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        StoredCredentials current = _secretStore.Load();
        _secretStore.Save(current with { NotionToken = token.Trim() });

        // Clear the input so the token does not sit in a UI element longer than necessary.
        NotionTokenBox.Clear();
    }

    private async void OnResolveDataSourceClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("데이터 소스 확인", async () =>
        {
            SaveNotionTokenIfEntered();

            string input = NotionDatabaseBox.Text.Trim();
            if (input.Length == 0)
            {
                NotionResultText.Text = "Notion 데이터베이스 주소 또는 ID를 입력해 주세요.";
                return;
            }

            IReadOnlyList<(string DataSourceId, string Name)> sources = await _notion
                .ResolveDataSourcesAsync(input, CancellationToken.None).ConfigureAwait(true);

            DataSourceCombo.ItemsSource = sources
                .Select(source => new { Id = source.DataSourceId, Name = $"{source.Name} ({source.DataSourceId})" })
                .ToList();

            DataSourceCombo.DisplayMemberPath = "Name";
            DataSourceCombo.SelectedIndex = 0;

            AppSettings settings = _settingsStore.Load();
            _settingsStore.Save(settings with
            {
                NotionDatabaseId = input,
                NotionDataSourceId = sources[0].DataSourceId,
            });

            NotionResultText.Text = sources.Count == 1
                ? $"데이터 소스를 확인했습니다: {sources[0].Name}"
                : $"데이터 소스 {sources.Count}개를 찾았습니다. 목록에서 사용할 데이터 소스를 선택한 뒤 속성을 읽어 주세요.";

            await ReloadSchemaAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);

    private async void OnTestNaverClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("네이버 연결 테스트", async () =>
        {
            SaveNaverCredentialsIfEntered();

            _naver.InvalidateToken();
            NaverConnectionTestResult result = await _naver
                .TestConnectionAsync(CancellationToken.None).ConfigureAwait(true);

            NaverResultText.Text = result.KoreanMessage;

            AppSettings settings = _settingsStore.Load();

            if (result.Succeeded)
            {
                // A successful manual test is the only way to clear the IP halt, as designed.
                if (settings.PublishingHaltedByIpError)
                {
                    _settingsStore.Save(settings with { PublishingHaltedByIpError = false });
                    NaverResultText.Text += " 허용 IP 오류 상태를 해제했습니다. 반영이 다시 시작됩니다.";
                    _worker.TriggerNow();
                }
            }
            else if (result.IsIpNotAllowed)
            {
                _settingsStore.Save(settings with { PublishingHaltedByIpError = true });
            }

            await _worker.RefreshPublicIpAsync().ConfigureAwait(true);
            ApplyStatus(_worker.Status);
        }).ConfigureAwait(true);

    private void OnSaveNaverClick(object sender, RoutedEventArgs e)
    {
        SaveNaverCredentialsIfEntered();
        LoadSettingsIntoUi();
        NaverResultText.Text = "네이버 인증 정보를 암호화하여 저장했습니다.";
    }

    private void SaveNaverCredentialsIfEntered()
    {
        StoredCredentials current = _secretStore.Load();

        string clientId = NaverClientIdBox.Text.Trim();
        string secret = NaverClientSecretBox.Password;
        string accountId = NaverAccountIdBox.Text.Trim();

        // Validate format before storing so a mistyped value is caught here rather than as an
        // opaque authentication failure during a publish.
        if (clientId.Length > 0
            && !NaverSignatureGenerator.LooksLikeValidClientId(clientId, out string idMessage))
        {
            NaverClientIdStatus.Text = idMessage;
            return;
        }

        if (secret.Length > 0
            && !NaverSignatureGenerator.LooksLikeValidClientSecret(secret, out string secretMessage))
        {
            NaverSecretStatus.Text = secretMessage;
            return;
        }

        _secretStore.Save(current with
        {
            NaverClientId = clientId.Length > 0 ? clientId : current.NaverClientId,
            NaverClientSecret = secret.Length > 0 ? secret : current.NaverClientSecret,
            NaverSellerAccountId = accountId.Length > 0 ? accountId : null,
        });

        NaverClientSecretBox.Clear();
        NaverClientIdStatus.Text = "확인됨";
        NaverSecretStatus.Text = "저장됨";
    }

    private void OnDeleteCredentialsClick(object sender, RoutedEventArgs e)
    {
        MessageBoxResult answer = MessageBox.Show(
            "저장된 Notion 토큰과 네이버 인증 정보를 모두 삭제합니다. 계속하시겠습니까?",
            "인증 정보 삭제",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _secretStore.Clear();
        LoadSettingsIntoUi();
        NotionResultText.Text = "저장된 인증 정보를 삭제했습니다.";
    }

    // ---------- property mapping ----------

    private async void OnReloadSchemaClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("속성 읽기", ReloadSchemaAsync).ConfigureAwait(true);

    private async Task ReloadSchemaAsync()
    {
        AppSettings settings = _settingsStore.Load();

        string? dataSourceId = GetSelectedDataSourceId() ?? settings.NotionDataSourceId;
        if (string.IsNullOrWhiteSpace(dataSourceId))
        {
            SchemaReportText.Text = "먼저 '연결 설정' 탭에서 데이터 소스를 확인해 주세요.";
            return;
        }

        _schema = await _notion.GetSchemaAsync(dataSourceId, CancellationToken.None).ConfigureAwait(true);

        var options = new List<PropertyOption> { new(null, "(연결하지 않음)") };
        options.AddRange(_schema.Properties
            .OrderBy(static property => property.Name, StringComparer.Ordinal)
            .Select(property => new PropertyOption(
                property.Name,
                $"{property.Name} — {NotionPropertyRoles.DescribeType(property.Type)}")));

        PropertyColumn.ItemsSource = options;

        _mappingRows.Clear();
        foreach (NotionPropertyRole role in NotionPropertyRoles.All)
        {
            var row = new MappingRow(role)
            {
                SelectedPropertyName = settings.PropertyMapping.GetName(role),
            };

            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MappingRow.SelectedPropertyName))
                {
                    UpdateMappingValidation();
                }
            };

            _mappingRows.Add(row);
        }

        UpdateMappingValidation();
    }

    private string? GetSelectedDataSourceId()
    {
        if (DataSourceCombo.SelectedItem is null)
        {
            return null;
        }

        return DataSourceCombo.SelectedItem.GetType().GetProperty("Id")?
            .GetValue(DataSourceCombo.SelectedItem) as string;
    }

    private void OnSuggestMappingClick(object sender, RoutedEventArgs e)
    {
        if (_schema is null)
        {
            SchemaReportText.Text = "먼저 '속성 다시 읽기'를 실행해 주세요.";
            return;
        }

        NotionPropertyMapping suggested = _schema.SuggestMapping();
        foreach (MappingRow row in _mappingRows)
        {
            row.SelectedPropertyName = suggested.GetName(row.Role);
        }

        UpdateMappingValidation();
    }

    private void UpdateMappingValidation()
    {
        if (_schema is null)
        {
            return;
        }

        NotionPropertyMapping mapping = BuildMappingFromRows();
        SchemaValidationReport report = NotionSchemaValidator.Validate(_schema, mapping);

        foreach (MappingRow row in _mappingRows)
        {
            NotionPropertyDefinition? definition = _schema.Find(row.SelectedPropertyName);

            row.CurrentTypeLabel = definition is null
                ? "-"
                : NotionPropertyRoles.DescribeType(definition.Type);

            SchemaIssue[] issues = report.Issues.Where(issue => issue.Role == row.Role).ToArray();

            row.ValidationLabel = issues.Length == 0
                ? "정상"
                : string.Join(" / ", issues.Select(static issue =>
                    (issue.Severity == SchemaIssueSeverity.Blocking ? "[필수] " : "[경고] ") + issue.KoreanMessage));
        }

        var builder = new StringBuilder();
        builder.AppendLine(report.ToKoreanSummary());

        foreach (SchemaIssue issue in report.Issues)
        {
            builder.AppendLine(
                (issue.Severity == SchemaIssueSeverity.Blocking ? "  [필수] " : "  [경고] ") + issue.KoreanMessage);
        }

        SchemaReportText.Text = builder.ToString().TrimEnd();
        SchemaStateText.Text = report.ToKoreanSummary();
    }

    private NotionPropertyMapping BuildMappingFromRows()
    {
        AppSettings settings = _settingsStore.Load();
        NotionPropertyMapping mapping = settings.PropertyMapping;

        foreach (MappingRow row in _mappingRows)
        {
            mapping = mapping.WithProperty(row.Role, row.SelectedPropertyName);
        }

        return mapping;
    }

    private void OnSaveMappingClick(object sender, RoutedEventArgs e)
    {
        if (_schema is null)
        {
            SchemaReportText.Text = "먼저 '속성 다시 읽기'를 실행해 주세요.";
            return;
        }

        NotionPropertyMapping mapping = BuildMappingFromRows();
        SchemaValidationReport report = NotionSchemaValidator.Validate(_schema, mapping);

        AppSettings settings = _settingsStore.Load();
        _settingsStore.Save(settings with
        {
            PropertyMapping = mapping,
            NotionDataSourceId = _schema.DataSourceId,
            // Setup counts as complete only once the schema actually supports publishing.
            SetupCompleted = settings.SetupCompleted || report.CanPublish,
        });

        UpdateMappingValidation();

        SchemaReportText.Text = report.CanPublish
            ? "속성 연결을 저장했습니다. " + report.ToKoreanSummary()
            : "속성 연결을 저장했지만 필수 문제가 남아 있어 반영은 시작되지 않습니다.\n" + SchemaReportText.Text;
    }

    // ---------- sync settings ----------

    private void OnSaveSyncSettingsClick(object sender, RoutedEventArgs e)
    {
        AppSettings settings = _settingsStore.Load();

        settings = settings with
        {
            SyncEnabled = SyncEnabledCheck.IsChecked == true,
            DryRunEnabled = DryRunCheck.IsChecked == true,
            StartWithWindows = StartupCheck.IsChecked == true,
            PollingIntervalSeconds = ParseInt(IntervalBox.Text, settings.PollingIntervalSeconds, 15, 3600),
            StartupDelaySeconds = ParseInt(StartupDelayBox.Text, settings.StartupDelaySeconds, 0, 600),
            MaxBackupsPerProduct = ParseInt(BackupKeepBox.Text, settings.MaxBackupsPerProduct, 1, 500),
            LogRetentionDays = ParseInt(LogRetentionBox.Text, settings.LogRetentionDays, 1, 365),
        };

        _settingsStore.Save(settings);

        try
        {
            var registrar = new Infrastructure.Windows.StartupRegistrar(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Infrastructure.Windows.StartupRegistrar>.Instance);

            if (settings.StartWithWindows)
            {
                registrar.Register();
            }
            else
            {
                registrar.Unregister();
            }

            StartupCommandText.Text = registrar.GetRegisteredCommand() ?? "(등록되지 않음)";
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(exception, "자동 실행 설정을 변경하지 못했습니다.");
            SyncSettingsResultText.Text = "설정은 저장했지만 자동 실행 등록을 변경하지 못했습니다.";
            return;
        }

        LoadSettingsIntoUi();
        ApplyStatus(_worker.Status);
        SyncSettingsResultText.Text = "설정을 저장했습니다.";
    }

    private static int ParseInt(string text, int fallback, int min, int max) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? Math.Clamp(value, min, max)
            : fallback;

    // ---------- queue ----------

    private async void OnRefreshQueueClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("대기 작업 조회", async () =>
        {
            AppSettings settings = _settingsStore.Load();
            if (string.IsNullOrWhiteSpace(settings.NotionDataSourceId))
            {
                StatusBarText.Text = "먼저 데이터 소스를 설정해 주세요.";
                return;
            }

            _schema ??= await _notion.GetSchemaAsync(settings.NotionDataSourceId, CancellationToken.None)
                .ConfigureAwait(true);

            IReadOnlyList<PublishQueueItem> items = await _notion
                .GetQueueAsync(_schema, settings.PropertyMapping, CancellationToken.None)
                .ConfigureAwait(true);

            _queue.Clear();
            foreach (PublishQueueItem item in items)
            {
                _queue.Add(item);
            }

            StatusBarText.Text = $"대기 작업 {items.Count}건을 조회했습니다.";
        }).ConfigureAwait(true);

    private async void OnPreviewSelectedClick(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is not PublishQueueItem item)
        {
            MessageBox.Show("먼저 목록에서 항목을 선택해 주세요.", "선택 필요",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunGuardedAsync("차이 미리보기", async () =>
        {
            AppSettings settings = _settingsStore.Load();

            ProductNumber originProductNo;
            if (item.TryGetOriginProductNo(out ProductNumber direct, out _))
            {
                originProductNo = direct;
            }
            else if (item.TryGetChannelProductNo(out ProductNumber channel, out _))
            {
                JsonObject channelResponse = await _naver
                    .GetChannelProductAsync(channel, CancellationToken.None).ConfigureAwait(true);

                if (!OriginProductPayload.TryResolveOriginProductNo(channelResponse, out originProductNo))
                {
                    MessageBox.Show("채널 상품 번호에서 원상품 번호를 확인할 수 없습니다.", "확인 실패",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            else
            {
                MessageBox.Show("이 항목에는 사용할 수 있는 상품 번호가 없습니다.", "확인 실패",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            JsonObject readResponse = await _naver
                .GetOriginProductAsync(originProductNo, CancellationToken.None).ConfigureAwait(true);

            JsonObject baseline = OriginProductPayload.BuildUpdateRequest(readResponse);
            string? currentDetail = OriginProductPayload.ReadDetailContent(baseline);
            // Preview never uploads: images not sent yet appear as placeholders on Naver's host.
            CopyImagePlan imagePlan = CopyImageResolver.Prepare(item.CopyText, _images);
            string renderedCopy = Core.Html.PlainTextToHtmlRenderer.Render(
                item.CopyText, CopyImageResolver.MapWithoutUpload(imagePlan, _images));

            string proposedDetail;
            DetailContentMode mode = settings.GetMode(originProductNo.Value);

            if (mode == DetailContentMode.FullDetailContent)
            {
                proposedDetail = renderedCopy;
            }
            else
            {
                ManagedRegionTemplate? regionTemplate = _templates.Load(originProductNo.Value);
                if (regionTemplate is null)
                {
                    MessageBox.Show(
                        "이 상품의 상세페이지 관리 영역이 설정되지 않았습니다.\n'상세페이지 영역 설정' 탭에서 먼저 영역을 지정해 주세요.",
                        "영역 설정 필요", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                StaticRegionValidationResult validation =
                    DetailContentComposer.ValidateStaticRegions(regionTemplate, currentDetail);

                if (!validation.IsValid)
                {
                    MessageBox.Show(validation.KoreanMessage, "고정 영역 확인 실패",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                proposedDetail = DetailContentComposer.Compose(regionTemplate, renderedCopy);
            }

            var window = new DiffPreviewWindow(
                item.DisplayName,
                originProductNo.Value,
                currentDetail ?? string.Empty,
                proposedDetail,
                baseline,
                OriginProductPayload.WithDetailContent(baseline, proposedDetail))
            {
                Owner = this,
            };

            window.ShowDialog();
        }).ConfigureAwait(true);
    }

    // ---------- history ----------

    private void OnRefreshHistoryClick(object sender, RoutedEventArgs e) => RefreshHistory();

    private void RefreshHistory()
    {
        _history.Clear();
        foreach (OperationRecord record in _worker.GetHistory(300))
        {
            _history.Add(record);
        }
    }

    // ---------- managed region ----------

    private async void OnLoadDetailContentClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync("상세페이지 조회", async () =>
        {
            if (!ProductNumber.TryParse(RegionProductBox.Text, out ProductNumber originProductNo, out string? error))
            {
                RegionResultText.Text = error;
                return;
            }

            JsonObject readResponse = await _naver
                .GetOriginProductAsync(originProductNo, CancellationToken.None).ConfigureAwait(true);

            JsonObject baseline = OriginProductPayload.BuildUpdateRequest(readResponse);
            _loadedDetailContent = OriginProductPayload.ReadDetailContent(baseline) ?? string.Empty;
            _loadedDetailProductNo = originProductNo.Value;

            DetailContentBox.Text = _loadedDetailContent;

            // Reading is always safe, and having the payload on disk before any edit is the
            // backup requirement for the first test.
            string backupPath = _backups.Save(originProductNo.Value, readResponse.ToJsonString(), _clock.UtcNow);

            ManagedRegionTemplate? existing = _templates.Load(originProductNo.Value);
            if (existing is not null)
            {
                StartAnchorBox.Text = existing.StartAnchor;
                EndAnchorBox.Text = existing.EndAnchor;
            }

            RegionResultText.Text =
                $"상세페이지 {_loadedDetailContent.Length:N0}자를 불러왔습니다. 원본을 백업했습니다: {backupPath}";

            RefreshBackupProducts();
        }).ConfigureAwait(true);

    private void OnSaveRegionClick(object sender, RoutedEventArgs e)
    {
        if (_loadedDetailContent is null || _loadedDetailProductNo is null)
        {
            RegionResultText.Text = "먼저 '상세페이지 불러오기'를 실행해 주세요.";
            return;
        }

        DetailContentMode mode = GetSelectedMode();
        AppSettings settings = _settingsStore.Load();

        if (mode == DetailContentMode.FullDetailContent)
        {
            const string confirmation = "상세페이지 전체 교체";

            string prompt =
                $"상품 {_loadedDetailProductNo}의 상세페이지 전체가 Notion 원고로 대체됩니다.\n"
                + "현재 상세페이지의 이미지, 고정 안내, 배송 정보는 모두 사라집니다.\n\n"
                + $"계속하려면 아래 확인창에 '{confirmation}'를 정확히 입력해 주세요.";

            var dialog = new ConfirmationWindow(
                "상세페이지 전체 교체 확인", prompt, confirmation)
            { Owner = this };

            if (dialog.ShowDialog() != true)
            {
                RegionResultText.Text = "전체 교체 설정을 취소했습니다.";
                return;
            }

            settings = settings
                .WithMode(_loadedDetailProductNo, DetailContentMode.FullDetailContent)
                .WithFullReplacementConfirmation(_loadedDetailProductNo, true);

            _settingsStore.Save(settings);
            RegionResultText.Text = $"상품 {_loadedDetailProductNo}를 전체 교체 모드로 설정했습니다.";
            RefreshTemplateList();
            return;
        }

        TemplateCreationResult result = DetailContentComposer.CreateTemplate(
            _loadedDetailProductNo,
            _loadedDetailContent,
            StartAnchorBox.Text,
            EndAnchorBox.Text,
            _clock.UtcNow);

        if (!result.Succeeded || result.Template is null)
        {
            RegionResultText.Text = result.KoreanMessage;
            return;
        }

        _templates.Save(result.Template);

        settings = settings
            .WithMode(_loadedDetailProductNo, DetailContentMode.ManagedRegion)
            .WithFullReplacementConfirmation(_loadedDetailProductNo, false);

        _settingsStore.Save(settings);

        RegionResultText.Text =
            $"관리 영역을 저장했습니다. 유지되는 앞부분 {result.Template.PrefixHtml.Length:N0}자, "
            + $"뒷부분 {result.Template.SuffixHtml.Length:N0}자.";

        RefreshTemplateList();
    }

    private DetailContentMode GetSelectedMode() =>
        ModeCombo.SelectedItem is ComboBoxItem { Tag: string tag }
            && Enum.TryParse(tag, out DetailContentMode mode)
                ? mode
                : DetailContentMode.ManagedRegion;

    private void OnPreviewRegionClick(object sender, RoutedEventArgs e)
    {
        if (_loadedDetailContent is null || _loadedDetailProductNo is null)
        {
            RegionResultText.Text = "먼저 '상세페이지 불러오기'를 실행해 주세요.";
            return;
        }

        TemplateCreationResult result = DetailContentComposer.CreateTemplate(
            _loadedDetailProductNo, _loadedDetailContent,
            StartAnchorBox.Text, EndAnchorBox.Text, _clock.UtcNow);

        if (!result.Succeeded || result.Template is null)
        {
            RegionResultText.Text = result.KoreanMessage;
            return;
        }

        string sample = Core.Html.PlainTextToHtmlRenderer.Render(
            "여기에 Notion의 최종 원고가 들어갑니다.\n\n줄바꿈과 문단이 그대로 유지됩니다.");

        string composed = DetailContentComposer.Compose(result.Template, sample);

        var window = new DiffPreviewWindow(
            $"영역 확인 - 상품 {_loadedDetailProductNo}",
            _loadedDetailProductNo,
            _loadedDetailContent,
            composed,
            null,
            null)
        {
            Owner = this,
        };

        window.ShowDialog();
    }

    private void OnDeleteRegionClick(object sender, RoutedEventArgs e)
    {
        if (!ProductNumber.TryParse(RegionProductBox.Text, out ProductNumber originProductNo, out string? error))
        {
            RegionResultText.Text = error;
            return;
        }

        _templates.Delete(originProductNo.Value);
        RegionResultText.Text = $"상품 {originProductNo.Value}의 영역 설정을 삭제했습니다.";
        RefreshTemplateList();
    }

    private void RefreshTemplateList()
    {
        TemplateList.Items.Clear();
        AppSettings settings = _settingsStore.Load();

        foreach (string product in _templates.ListProducts())
        {
            TemplateList.Items.Add($"{product} — 관리 영역 교체");
        }

        foreach (KeyValuePair<string, DetailContentMode> pair in settings.ProductModes)
        {
            if (pair.Value == DetailContentMode.FullDetailContent)
            {
                TemplateList.Items.Add($"{pair.Key} — 전체 교체 (확인 완료)");
            }
        }

        if (TemplateList.Items.Count == 0)
        {
            TemplateList.Items.Add("(설정된 상품이 없습니다)");
        }
    }

    // ---------- backups ----------

    private void OnRefreshBackupsClick(object sender, RoutedEventArgs e) => RefreshBackupProducts();

    private void RefreshBackupProducts()
    {
        object? previous = BackupProductCombo.SelectedItem;

        BackupProductCombo.ItemsSource = _backups.ListProducts();
        if (BackupProductCombo.Items.Count > 0)
        {
            BackupProductCombo.SelectedItem = previous ?? BackupProductCombo.Items[0];
        }

        RefreshBackupList();
    }

    private void OnBackupProductChanged(object sender, SelectionChangedEventArgs e) => RefreshBackupList();

    private void RefreshBackupList()
    {
        _backupList.Clear();

        if (BackupProductCombo.SelectedItem is not string product)
        {
            return;
        }

        foreach (ProductBackup backup in _backups.List(product))
        {
            _backupList.Add(backup);
        }
    }

    private async void OnRestorePreviewClick(object sender, RoutedEventArgs e)
    {
        if (BackupGrid.SelectedItem is not ProductBackup backup)
        {
            MessageBox.Show("먼저 복원할 백업을 선택해 주세요.", "선택 필요",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunGuardedAsync("복원 미리보기", async () =>
        {
            string json = _backups.Read(backup.FilePath);
            JsonObject? saved = JsonNode.Parse(json) as JsonObject;

            if (saved is null)
            {
                MessageBox.Show("백업 파일을 읽을 수 없습니다.", "복원 실패",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!ProductNumber.TryParse(backup.OriginProductNo, out ProductNumber originProductNo, out string? error))
            {
                MessageBox.Show(error, "복원 실패", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            JsonObject liveResponse = await _naver
                .GetOriginProductAsync(originProductNo, CancellationToken.None).ConfigureAwait(true);

            JsonObject liveBaseline = OriginProductPayload.BuildUpdateRequest(liveResponse);
            string savedDetail = OriginProductPayload.ReadDetailContent(
                OriginProductPayload.BuildUpdateRequest(saved)) ?? string.Empty;

            JsonObject restoreRequest = OriginProductPayload.WithDetailContent(liveBaseline, savedDetail);

            var window = new DiffPreviewWindow(
                $"복원 미리보기 - 상품 {originProductNo.Value}",
                originProductNo.Value,
                OriginProductPayload.ReadDetailContent(liveBaseline) ?? string.Empty,
                savedDetail,
                liveBaseline,
                restoreRequest)
            {
                Owner = this,
                // Restoration is the one place the preview window may send a request, and only
                // after the operator confirms in that window.
                RestoreTarget = originProductNo,
                RestoreClient = _naver,
            };

            window.ShowDialog();
        }).ConfigureAwait(true);
    }

    private void OnOpenBackupFolderClick(object sender, RoutedEventArgs e) => OpenFolder(_paths.BackupDirectory);

    // ---------- helpers ----------

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException)
        {
            _logger.LogError(exception, "폴더를 열지 못했습니다. {Path}", path);
            MessageBox.Show($"폴더를 열 수 없습니다:\n{path}", "오류",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Runs an action with the cursor busy and every failure reported in Korean, so a UI click can
    /// never terminate the process through an unobserved exception.
    /// </summary>
    private async Task RunGuardedAsync(string operationName, Func<Task> action)
    {
        Cursor previous = Cursor;
        Cursor = System.Windows.Input.Cursors.Wait;
        IsEnabled = false;

        try
        {
            StatusBarText.Text = $"{operationName} 중...";
            await action().ConfigureAwait(true);

            if (StatusBarText.Text.EndsWith("중...", StringComparison.Ordinal))
            {
                StatusBarText.Text = $"{operationName} 완료";
            }
        }
        catch (StoreSyncException exception)
        {
            _logger.LogWarning(exception, "{Operation} 실패", operationName);
            StatusBarText.Text = $"{operationName} 실패";

            MessageBox.Show(exception.ToNotionErrorMessage(), $"{operationName} 실패",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "{Operation} 중 예상하지 못한 오류", operationName);
            StatusBarText.Text = $"{operationName} 실패";

            MessageBox.Show(
                $"예상하지 못한 오류가 발생했습니다.\n\n{exception.Message}\n\n자세한 내용은 로그 폴더를 확인해 주세요.",
                $"{operationName} 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
            Cursor = previous;
        }
    }
}
