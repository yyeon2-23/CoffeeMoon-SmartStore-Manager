using System.Windows;

namespace CoffeeMoon.StoreSync.App.Windows;

/// <summary>
/// Requires the operator to type an exact Korean phrase before a destructive option is enabled.
/// A yes/no box is too easy to click through for an action that replaces an entire detail page.
/// </summary>
public partial class ConfirmationWindow : Window
{
    private readonly string _requiredPhrase;

    /// <summary>Initializes the dialog.</summary>
    /// <param name="title">Heading.</param>
    /// <param name="message">Explanation of the consequences.</param>
    /// <param name="requiredPhrase">Phrase the operator must type exactly.</param>
    public ConfirmationWindow(string title, string message, string requiredPhrase)
    {
        _requiredPhrase = requiredPhrase ?? throw new ArgumentNullException(nameof(requiredPhrase));

        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        PromptText.Text = $"확인 문구를 입력하세요: {requiredPhrase}";
    }

    private void OnInputChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        ConfirmButton.IsEnabled = string.Equals(
            InputBox.Text.Trim(), _requiredPhrase, StringComparison.Ordinal);

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
