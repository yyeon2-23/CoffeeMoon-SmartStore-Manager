using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using CoffeeMoon.StoreSync.Core.Abstractions;
using CoffeeMoon.StoreSync.Core.Diffing;
using CoffeeMoon.StoreSync.Core.Errors;
using CoffeeMoon.StoreSync.Core.Naver;

namespace CoffeeMoon.StoreSync.App.Windows;

/// <summary>
/// Shows what a publish would change before anything is sent.
///
/// The window is read-only except for restoration, which is the one action it can perform and only
/// after the operator confirms it here.
/// </summary>
public partial class DiffPreviewWindow : Window
{
    private readonly JsonObject? _baseline;
    private readonly JsonObject? _proposed;

    /// <summary>Initializes the preview.</summary>
    /// <param name="title">Window heading.</param>
    /// <param name="originProductNo">Product the preview concerns.</param>
    /// <param name="currentDetail">Detail content currently live.</param>
    /// <param name="proposedDetail">Detail content that would be published.</param>
    /// <param name="baseline">Full request built from the live read, for the structural diff.</param>
    /// <param name="proposed">Full request that would be sent, for the structural diff.</param>
    public DiffPreviewWindow(
        string title,
        string originProductNo,
        string currentDetail,
        string proposedDetail,
        JsonObject? baseline,
        JsonObject? proposed)
    {
        _baseline = baseline;
        _proposed = proposed;

        InitializeComponent();

        HeaderText.Text = $"{title}  (원상품 번호 {originProductNo})";
        CurrentBox.Text = currentDetail;
        ProposedBox.Text = proposedDetail;
        LineDiffBox.Text = BuildLineDiff(currentDetail, proposedDetail);

        ApplyGuardResult();
    }

    /// <summary>Set to enable the restore button for a specific product.</summary>
    public ProductNumber? RestoreTarget { get; init; }

    /// <summary>Client used when restoring. Required together with <see cref="RestoreTarget"/>.</summary>
    public INaverCommerceClient? RestoreClient { get; init; }

    private void ApplyGuardResult()
    {
        if (_baseline is null || _proposed is null)
        {
            GuardText.Text =
                "이 화면은 영역 설정을 확인하기 위한 미리보기입니다. 실제 요청 본문 비교는 반영 시점에 다시 수행됩니다.";
            return;
        }

        DetailContentGuardResult guard = DetailContentChangeGuard.Inspect(_baseline, _proposed);
        DiffGrid.ItemsSource = guard.Differences;

        if (guard.IsNoOp)
        {
            GuardBanner.Background = System.Windows.Media.Brushes.WhiteSmoke;
            GuardText.Text = "변경되는 내용이 없습니다. 현재 상세페이지와 동일합니다.";
        }
        else if (guard.IsAllowed)
        {
            GuardText.Text =
                "안전 검사 통과: 상세페이지 본문(originProduct.detailContent)만 변경됩니다. "
                + "가격, 재고, 옵션, 대표·추가 이미지, 상품명, 카테고리, 안내 문구는 변경되지 않습니다.";
        }
        else
        {
            GuardBanner.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFF, 0xEB, 0xEE));

            GuardText.Text =
                "안전 검사 실패: 상세페이지 외의 항목이 변경될 수 있어 실제 반영은 중단됩니다. "
                + $"변경이 감지된 항목: {guard.DescribeForbiddenChanges()}";

            // Restoration must not proceed when the guard rejects the payload.
            ApplyButton.IsEnabled = false;
        }

        if (RestoreTarget is not null && RestoreClient is not null && guard.IsAllowed && !guard.IsNoOp)
        {
            ApplyButton.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Produces a compact line-oriented comparison.
    /// A full diff algorithm is unnecessary here: the managed region means changes are contiguous,
    /// and the operator needs to see which lines differ rather than a minimal edit script.
    /// </summary>
    public static string BuildLineDiff(string current, string proposed)
    {
        string[] left = SplitLines(current);
        string[] right = SplitLines(proposed);

        int prefix = 0;
        while (prefix < left.Length && prefix < right.Length
            && string.Equals(left[prefix], right[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < left.Length - prefix && suffix < right.Length - prefix
            && string.Equals(left[^(suffix + 1)], right[^(suffix + 1)], StringComparison.Ordinal))
        {
            suffix++;
        }

        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"동일한 앞부분 {prefix}줄, 동일한 뒷부분 {suffix}줄은 생략했습니다.");
        builder.AppendLine();

        int removedCount = left.Length - prefix - suffix;
        int addedCount = right.Length - prefix - suffix;

        if (removedCount <= 0 && addedCount <= 0)
        {
            builder.AppendLine("변경된 줄이 없습니다.");
            return builder.ToString();
        }

        builder.AppendLine(CultureInfo.InvariantCulture, $"--- 삭제되는 {Math.Max(removedCount, 0)}줄 ---");
        for (int i = prefix; i < left.Length - suffix; i++)
        {
            builder.Append("- ").AppendLine(left[i]);
        }

        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"+++ 추가되는 {Math.Max(addedCount, 0)}줄 +++");
        for (int i = prefix; i < right.Length - suffix; i++)
        {
            builder.Append("+ ").AppendLine(right[i]);
        }

        return builder.ToString();
    }

    private static string[] SplitLines(string value) =>
        (value ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            // Break after block tags so a single-line HTML payload is still readable.
            .Replace("><", ">\n<", StringComparison.Ordinal)
            .Split('\n');

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (RestoreTarget is not ProductNumber target || RestoreClient is null || _proposed is null)
        {
            return;
        }

        MessageBoxResult answer = MessageBox.Show(
            $"상품 {target.Value}의 상세페이지를 선택한 백업 내용으로 되돌립니다.\n"
            + "이 작업은 네이버 스토어에 즉시 반영됩니다. 계속하시겠습니까?",
            "복원 실행 확인",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        ApplyButton.IsEnabled = false;

        try
        {
            await RestoreClient.UpdateOriginProductAsync(target, _proposed, CancellationToken.None)
                .ConfigureAwait(true);

            MessageBox.Show("복원 요청을 전송했습니다. 스토어에서 결과를 확인해 주세요.", "복원 완료",
                MessageBoxButton.OK, MessageBoxImage.Information);

            DialogResult = true;
            Close();
        }
        catch (StoreSyncException exception)
        {
            MessageBox.Show(exception.ToNotionErrorMessage(), "복원 실패",
                MessageBoxButton.OK, MessageBoxImage.Error);

            ApplyButton.IsEnabled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
