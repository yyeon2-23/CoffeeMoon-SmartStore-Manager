using System.ComponentModel;
using CoffeeMoon.StoreSync.Core.Notion;

namespace CoffeeMoon.StoreSync.App.Windows;

/// <summary>A selectable Notion property in the mapping grid.</summary>
/// <param name="Name">Property name, or null for "not connected".</param>
/// <param name="Label">Text shown in the drop-down.</param>
public sealed record PropertyOption(string? Name, string Label);

/// <summary>One row of the property-mapping grid.</summary>
public sealed class MappingRow : INotifyPropertyChanged
{
    private string? _selectedPropertyName;
    private string _currentTypeLabel = string.Empty;
    private string _validationLabel = string.Empty;

    /// <summary>Initializes a row for a role.</summary>
    public MappingRow(NotionPropertyRole role)
    {
        Role = role;
        NotionPropertyRoleInfo info = NotionPropertyRoles.Describe(role);

        RoleLabel = info.IsAlwaysRequired
            ? $"{info.DefaultKoreanName} (필수)"
            : info.DefaultKoreanName;

        AcceptedTypes = string.Join(" / ", info.AcceptedTypes.Select(NotionPropertyRoles.DescribeType));
    }

    /// <summary>The role this row configures.</summary>
    public NotionPropertyRole Role { get; }

    /// <summary>Korean role label including whether it is required.</summary>
    public string RoleLabel { get; }

    /// <summary>Korean list of acceptable Notion property types.</summary>
    public string AcceptedTypes { get; }

    /// <summary>Currently selected Notion property name.</summary>
    public string? SelectedPropertyName
    {
        get => _selectedPropertyName;
        set
        {
            if (string.Equals(_selectedPropertyName, value, StringComparison.Ordinal))
            {
                return;
            }

            _selectedPropertyName = value;
            OnPropertyChanged(nameof(SelectedPropertyName));
        }
    }

    /// <summary>Korean label for the selected property's actual type.</summary>
    public string CurrentTypeLabel
    {
        get => _currentTypeLabel;
        set
        {
            _currentTypeLabel = value;
            OnPropertyChanged(nameof(CurrentTypeLabel));
        }
    }

    /// <summary>Korean validation result for this row.</summary>
    public string ValidationLabel
    {
        get => _validationLabel;
        set
        {
            _validationLabel = value;
            OnPropertyChanged(nameof(ValidationLabel));
        }
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
