using Microsoft.UI.Xaml;

namespace DeskBox.Controls;

/// <summary>
/// Combines a row's live capability (for example, a material supporting tint)
/// with the current settings mode. Changing modes never replaces the binding.
/// </summary>
public static class SettingsDetailVisibility
{
    public static readonly DependencyProperty ApplicableProperty = DependencyProperty.RegisterAttached(
        "Applicable", typeof(bool), typeof(SettingsDetailVisibility), new PropertyMetadata(true, OnApplicableChanged));

    private static readonly DependencyProperty IncludedProperty = DependencyProperty.RegisterAttached(
        "Included", typeof(bool), typeof(SettingsDetailVisibility), new PropertyMetadata(false));

    public static bool GetApplicable(DependencyObject row) => (bool)row.GetValue(ApplicableProperty);
    public static void SetApplicable(DependencyObject row, bool value) => row.SetValue(ApplicableProperty, value);

    internal static void SetIncluded(FrameworkElement row, bool included)
    {
        row.SetValue(IncludedProperty, included);
        Update(row);
    }

    private static void OnApplicableChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        // A binding can fire before the section has been registered.
        if (sender is FrameworkElement row && row.ReadLocalValue(IncludedProperty) != DependencyProperty.UnsetValue)
            Update(row);
    }

    private static void Update(FrameworkElement row) =>
        row.Visibility = (bool)row.GetValue(IncludedProperty) && GetApplicable(row)
            ? Visibility.Visible : Visibility.Collapsed;
}
