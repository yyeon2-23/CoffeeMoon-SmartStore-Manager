using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using CoffeeMoon.StoreSync.App.Services;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Configuration;
using CoffeeMoon.StoreSync.Core.DetailContent;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Html;
using CoffeeMoon.StoreSync.Core.Naver;
using CoffeeMoon.StoreSync.Core.Notion;
using CoffeeMoon.StoreSync.Infrastructure.Naver;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.App.Windows;

/// <summary>
/// Five-step first-run wizard.
///
/// The steps are ordered so nothing risky can be reached before its safeguards exist: credentials
/// and schema first, then the IP check, and only then a single low-risk product with dry-run still
/// enabled by default.
/// </summary>
public partial class SetupWizardWindow : Window
{
    private static readonly string[] StepTitles =
    [
        "Notion 연결",
        "Notion 속성 연결",
        "네이버 커머스 API 연결",
        "API 호출 IP 확인",
        "안전한 상세페이지 영역 설정",
    ];

    private readonly SyncWorker _worker;
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretStore _secretStore;
    private readonly INotionClient _notion;
    private readonly INaverCommerceClient _naver;
    private readonly IPublicIpProvider _publicIpProvider;
    private readonly ITemplateStore _templates;
    private readonly IBackupStore _backups;
    private readonly IClock _clock;
    private readonly ILogger<SetupWizardWindow> _logger;

    private readonly ObservableCollection<MappingRow> _mappingRows = [];

    private NotionSchema? _schema;
    private string? _detailContent;
    private string? _detailProductNo;

    /// <summary>Initializes the wizard.</summary>
    public SetupWizardWindow(
        SyncWorker worker,
        ISettingsStore settingsStore,
        ISecretStore secretStore,
        INotionClient notion,
        INaverCommerceClient naver,
        IPublicIpProvider publicIpProvider,
        ITemplateStore templates,
        IBackupStore backups,
        IClock clock,
        ILogger<SetupWizardWindow> logger)
    {
        _worker = worker;
        _settingsStore = settingsStore;
        _secretStore = secretStore;
        _notion = notion;
        _naver = naver;
        _publicIpProvider = publicIpProvider;
        _templates = templates;
        _backups = backups;
        _clock = clock;
        _logger = logger;

        InitializeComponent();

        MappingGrid.ItemsSource = _mappingRows;
        Steps.SelectionChanged += (_, _) => UpdateStepChrome();

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppSettings settings = _settingsStore.Load();
        DatabaseBox.Text = settings.NotionDatabaseId ?? settings.NotionDataSourceId ?? string.Empty;

        StoredCredentials credentials = _secretStore.Load();
        ClientIdBox.Text = credentials.NaverClientId ?? string.Empty;
        AccountIdBox.Text = credentials.NaverSellerAccountId ?? string.Empty;

        DryRunCheck.IsChecked = settings.DryRunEnabled;
        EnableSyncCheck.IsChecked = true;
        StartupCheck.IsChecked = settings.StartWithWindows;

        UpdateStepChrome();
        _ = RefreshPublicIpAsync();
    }

    private void UpdateStepChrome()
    {
        int index = Math.Clamp(Steps.SelectedIndex, 0, StepTitles.Length - 1);

        StepTitleText.Text = StepTitles[index];
        StepNumberText.Text = $"{index + 1} / {StepTitles.Length} 단계";

        BackButton.IsEnabled = index > 0;
        NextButton.Content = index == StepTitles.Length - 1 ? "설정 완료" : "다음";

        FooterText.Text = index switch
        {
            0 => "Notion 통합을 데이터베이스에 연결(공유)해야 조회할 수 있습니다.",
            1 => "필수 속성의 형식이 맞지 않으면 반영은 시작되지 않습니다.",
            2 => "이 단계의 테스트는 상품을 변경하지 않습니다.",
            3 => "표시된 공용 IPv4 주소를 네이버 API 센터에 등록해 주세요.",
            _ => "시험 실행 모드를 켠 상태로 먼저 확인하는 것을 권장합니다.",
        };
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (Steps.SelectedIndex > 0)
        {
            Steps.SelectedIndex--;
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (Steps.SelectedIndex < StepTitles.Length - 1)
        {
            Steps.SelectedIndex++;
            return;
        }

        CompleteSetup();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ---------- step 1 ----------

    private async void OnTestTokenClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync(async () =>
        {
            SaveTokenIfEntered();

            NotionConnectionTestResult result = await _notion
                .TestConnectionAsync(CancellationToken.None).ConfigureAwait(true);

            Step1Result.Text = result.KoreanMessage;
        }).ConfigureAwait(true);

    private void SaveTokenIfEntered()
    {
        string token = TokenBox.Password;
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        StoredCredentials current = _secretStore.Load();
        _secretStore.Save(current with { NotionToken = token.Trim() });
        TokenBox.Clear();
    }

    private async void OnResolveClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync(async () =>
        {
            SaveTokenIfEntered();

            string input = DatabaseBox.Text.Trim();
            if (input.Length == 0)
            {
                Step1Result.Text = "데이터베이스 주소 또는 ID를 입력해 주세요.";
                return;
            }

            IReadOnlyList<(string DataSourceId, string Name)> sources = await _notion
                .ResolveDataSourcesAsync(input, CancellationToken.None).ConfigureAwait(true);

            DataSourceCombo.ItemsSource = sources
                .Select(source => new { Id = source.DataSourceId, Name = $"{source.Name} ({source.DataSourceId})" })
                .ToList();

            DataSourceCombo.SelectedIndex = 0;

            AppSettings settings = _settingsStore.Load();
            _settingsStore.Save(settings with
            {
                NotionDatabaseId = input,
                NotionDataSourceId = sources[0].DataSourceId,
            });

            Step1Result.Text = $"데이터 소스 {sources.Count}개를 확인했습니다. 다음 단계에서 속성을 연결해 주세요.";
        }).ConfigureAwait(true);

    // ---------- step 2 ----------

    private async void OnLoadPropertiesClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync(async () =>
        {
            AppSettings settings = _settingsStore.Load();
            string? dataSourceId = GetSelectedDataSourceId() ?? settings.NotionDataSourceId;

            if (string.IsNullOrWhiteSpace(dataSourceId))
            {
                Step2Result.Text = "1단계에서 데이터 소스를 먼저 확인해 주세요.";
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

            // Start from the existing mapping when there is one, otherwise from the schema's own
            // suggestions so the common case needs no manual selection at all.
            NotionPropertyMapping starting = settings.SetupCompleted
                ? settings.PropertyMapping
                : _schema.SuggestMapping();

            _mappingRows.Clear();
            foreach (NotionPropertyRole role in NotionPropertyRoles.All)
            {
                var row = new MappingRow(role) { SelectedPropertyName = starting.GetName(role) };
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MappingRow.SelectedPropertyName))
                    {
                        ValidateMapping();
                    }
                };

                _mappingRows.Add(row);
            }

            ValidateMapping();
        }).ConfigureAwait(true);

    private void OnSuggestClick(object sender, RoutedEventArgs e)
    {
        if (_schema is null)
        {
            Step2Result.Text = "먼저 '속성 읽기'를 실행해 주세요.";
            return;
        }

        NotionPropertyMapping suggested = _schema.SuggestMapping();
        foreach (MappingRow row in _mappingRows)
        {
            row.SelectedPropertyName = suggested.GetName(row.Role);
        }

        ValidateMapping();
    }

    private string? GetSelectedDataSourceId() =>
        DataSourceCombo.SelectedItem?.GetType().GetProperty("Id")?
            .GetValue(DataSourceCombo.SelectedItem) as string;

    private void ValidateMapping()
    {
        if (_schema is null)
        {
            return;
        }

        NotionPropertyMapping mapping = BuildMapping();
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

        Step2Result.Text = builder.ToString().TrimEnd();

        // Persist as we go so a wizard closed midway does not lose the work done so far.
        AppSettings settings = _settingsStore.Load();
        _settingsStore.Save(settings with
        {
            PropertyMapping = mapping,
            NotionDataSourceId = _schema.DataSourceId,
        });
    }

    private NotionPropertyMapping BuildMapping()
    {
        NotionPropertyMapping mapping = _settingsStore.Load().PropertyMapping;
        foreach (MappingRow row in _mappingRows)
        {
            mapping = mapping.WithProperty(row.Role, row.SelectedPropertyName);
        }

        return mapping;
    }

    // ---------- step 3 ----------

    private void OnSaveNaverClick(object sender, RoutedEventArgs e)
    {
        string clientId = ClientIdBox.Text.Trim();
        string secret = ClientSecretBox.Password;

        if (clientId.Length > 0
            && !NaverSignatureGenerator.LooksLikeValidClientId(clientId, out string idMessage))
        {
            ClientIdStatus.Text = "형식 오류";
            Step3Result.Text = idMessage;
            return;
        }

        if (secret.Length > 0
            && !NaverSignatureGenerator.LooksLikeValidClientSecret(secret, out string secretMessage))
        {
            SecretStatus.Text = "형식 오류";
            Step3Result.Text = secretMessage;
            return;
        }

        StoredCredentials current = _secretStore.Load();
        string accountId = AccountIdBox.Text.Trim();

        _secretStore.Save(current with
        {
            NaverClientId = clientId.Length > 0 ? clientId : current.NaverClientId,
            NaverClientSecret = secret.Length > 0 ? secret : current.NaverClientSecret,
            NaverSellerAccountId = accountId.Length > 0 ? accountId : null,
        });

        ClientSecretBox.Clear();
        ClientIdStatus.Text = "저장됨";
        SecretStatus.Text = "저장됨";
        Step3Result.Text = "형식 확인 후 암호화하여 저장했습니다. 이제 '토큰 발급 테스트'를 실행해 보세요.";
    }

    private async void OnTestNaverClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync(async () =>
        {
            _naver.InvalidateToken();

            NaverConnectionTestResult result = await _naver
                .TestConnectionAsync(CancellationToken.None).ConfigureAwait(true);

            Step3Result.Text = result.KoreanMessage;

            if (result.IsIpNotAllowed)
            {
                Step3Result.Text += " 4단계에서 공용 IP를 등록해 주세요.";
                Steps.SelectedIndex = 3;
            }
        }).ConfigureAwait(true);

    // ---------- step 4 ----------

    private async Task RefreshPublicIpAsync()
    {
        try
        {
            string? ip = await _publicIpProvider.GetPublicIpv4Async(CancellationToken.None).ConfigureAwait(true);
            PublicIpText.Text = ip ?? "확인 실패";
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            PublicIpText.Text = "확인 실패";
            _logger.LogWarning(exception, "공용 IP를 확인하지 못했습니다.");
        }
    }

    private async void OnRefreshIpClick(object sender, RoutedEventArgs e) =>
        await RefreshPublicIpAsync().ConfigureAwait(true);

    private void OnCopyIpClick(object sender, RoutedEventArgs e)
    {
        string ip = PublicIpText.Text;
        if (ip.Length > 0 && ip != "확인 실패" && ip != "확인 중...")
        {
            Clipboard.SetText(ip);
            Step4Result.Text = "공용 IP 주소를 복사했습니다.";
        }
    }

    private async void OnTestIpClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync(async () =>
        {
            _naver.InvalidateToken();

            NaverConnectionTestResult result = await _naver
                .TestConnectionAsync(CancellationToken.None).ConfigureAwait(true);

            AppSettings settings = _settingsStore.Load();

            if (result.Succeeded)
            {
                _settingsStore.Save(settings with { PublishingHaltedByIpError = false });
                Step4Result.Text = "허용 IP 확인에 성공했습니다. " + result.KoreanMessage;
            }
            else if (result.IsIpNotAllowed)
            {
                _settingsStore.Save(settings with { PublishingHaltedByIpError = true });
                Step4Result.Text =
                    "아직 이 PC의 공용 IP가 등록되지 않았습니다. 네이버 커머스 API 센터에서 위 주소를 등록한 뒤 다시 시도해 주세요.";
            }
            else
            {
                Step4Result.Text = result.KoreanMessage;
            }
        }).ConfigureAwait(true);

    // ---------- step 5 ----------

    private async void OnLoadTestProductClick(object sender, RoutedEventArgs e) =>
        await RunGuardedAsync(async () =>
        {
            if (!ProductNumber.TryParse(TestProductBox.Text, out ProductNumber originProductNo, out string? error))
            {
                Step5Result.Text = error;
                return;
            }

            JsonObject readResponse = await _naver
                .GetOriginProductAsync(originProductNo, CancellationToken.None).ConfigureAwait(true);

            JsonObject baseline = OriginProductPayload.BuildUpdateRequest(readResponse);
            _detailContent = OriginProductPayload.ReadDetailContent(baseline) ?? string.Empty;
            _detailProductNo = originProductNo.Value;

            DetailBox.Text = _detailContent;

            // Back up before any publishing test, as required for the first real attempt.
            string backupPath = _backups.Save(originProductNo.Value, readResponse.ToJsonString(), _clock.UtcNow);

            AppSettings settings = _settingsStore.Load();
            _settingsStore.Save(settings with { TestProductOriginProductNo = originProductNo.Value });

            Step5Result.Text =
                $"상세페이지 {_detailContent.Length:N0}자를 불러오고 원본을 백업했습니다.\n백업 위치: {backupPath}";
        }).ConfigureAwait(true);

    private void OnSaveRegionClick(object sender, RoutedEventArgs e)
    {
        if (_detailContent is null || _detailProductNo is null)
        {
            Step5Result.Text = "먼저 '조회 및 백업'을 실행해 주세요.";
            return;
        }

        TemplateCreationResult result = DetailContentComposer.CreateTemplate(
            _detailProductNo, _detailContent, StartAnchorBox.Text, EndAnchorBox.Text, _clock.UtcNow);

        if (!result.Succeeded || result.Template is null)
        {
            Step5Result.Text = result.KoreanMessage;
            return;
        }

        _templates.Save(result.Template);

        AppSettings settings = _settingsStore.Load();
        _settingsStore.Save(settings
            .WithMode(_detailProductNo, DetailContentMode.ManagedRegion)
            .WithFullReplacementConfirmation(_detailProductNo, false));

        Step5Result.Text =
            $"관리 영역을 저장했습니다. 유지되는 앞부분 {result.Template.PrefixHtml.Length:N0}자, "
            + $"뒷부분 {result.Template.SuffixHtml.Length:N0}자. '차이 미리보기'로 결과를 확인해 보세요.";
    }

    private void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        if (_detailContent is null || _detailProductNo is null)
        {
            Step5Result.Text = "먼저 '조회 및 백업'을 실행해 주세요.";
            return;
        }

        ManagedRegionTemplate? regionTemplate = _templates.Load(_detailProductNo);
        if (regionTemplate is null)
        {
            Step5Result.Text = "먼저 '영역 저장'을 실행해 주세요.";
            return;
        }

        string sample = PlainTextToHtmlRenderer.Render(
            "여기에 Notion '최종 원고'의 내용이 들어갑니다.\n\n빈 줄은 문단으로, 줄바꿈은 그대로 유지됩니다.");

        var window = new DiffPreviewWindow(
            $"영역 확인 - 상품 {_detailProductNo}",
            _detailProductNo,
            _detailContent,
            DetailContentComposer.Compose(regionTemplate, sample),
            null,
            null)
        {
            Owner = this,
        };

        window.ShowDialog();
    }

    private void CompleteSetup()
    {
        AppSettings settings = _settingsStore.Load();

        bool schemaOk = _schema is not null
            && NotionSchemaValidator.Validate(_schema, settings.PropertyMapping).CanPublish;

        if (!schemaOk)
        {
            MessageBoxResult answer = MessageBox.Show(
                "Notion 속성 구성에 아직 필수 문제가 있어 자동 반영을 시작할 수 없습니다.\n"
                + "설정만 저장하고 창을 닫을까요? (나중에 '설정' 창에서 이어서 진행할 수 있습니다.)",
                "속성 구성 미완료",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes)
            {
                Steps.SelectedIndex = 1;
                return;
            }
        }

        _settingsStore.Save(settings with
        {
            DryRunEnabled = DryRunCheck.IsChecked == true,
            SyncEnabled = EnableSyncCheck.IsChecked == true,
            StartWithWindows = StartupCheck.IsChecked == true,
            SetupCompleted = schemaOk,
        });

        _logger.LogInformation(
            "처음 설정을 마쳤습니다. (시험 실행 {DryRun}, 자동 동기화 {Sync}, 속성 구성 정상 {SchemaOk})",
            DryRunCheck.IsChecked == true, EnableSyncCheck.IsChecked == true, schemaOk);

        Close();
    }

    private async Task RunGuardedAsync(Func<Task> action)
    {
        IsEnabled = false;
        Cursor previous = Cursor;
        Cursor = System.Windows.Input.Cursors.Wait;

        try
        {
            await action().ConfigureAwait(true);
        }
        catch (StoreSyncException exception)
        {
            _logger.LogWarning(exception, "설정 마법사 작업 실패");
            MessageBox.Show(exception.ToNotionErrorMessage(), "확인 실패",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "설정 마법사에서 예상하지 못한 오류");
            MessageBox.Show(
                $"예상하지 못한 오류가 발생했습니다.\n\n{exception.Message}",
                "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
            Cursor = previous;
        }
    }
}
