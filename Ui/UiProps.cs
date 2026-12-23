// Attached UI properties for ComboBox placeholder and empty-list messaging.
using System.Windows;

namespace LocalAgenticHydra.Ui.Helpers;

public static class UiProps
{
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached("Placeholder", typeof(string), typeof(UiProps), new PropertyMetadata(""));

    public static readonly DependencyProperty EmptyTextProperty =
        DependencyProperty.RegisterAttached("EmptyText", typeof(string), typeof(UiProps), new PropertyMetadata("No items available"));

    public static string GetPlaceholder(DependencyObject obj) => (string)obj.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject obj, string value) => obj.SetValue(PlaceholderProperty, value);

    public static string GetEmptyText(DependencyObject obj) => (string)obj.GetValue(EmptyTextProperty);
    public static void SetEmptyText(DependencyObject obj, string value) => obj.SetValue(EmptyTextProperty, value);
}
