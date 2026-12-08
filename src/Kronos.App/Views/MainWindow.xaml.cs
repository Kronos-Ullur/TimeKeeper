using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Kronos.App.Views;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();
}

public static class Converters
{
    public static IValueConverter PositiveToVisible { get; } = new Lambda(v => v is int i && i > 0 ? Visibility.Visible : Visibility.Collapsed);
    public static IValueConverter NotNullToVisible { get; } = new Lambda(v => v is not null ? Visibility.Visible : Visibility.Collapsed);
    public static IValueConverter NotEmptyToVisible { get; } = new Lambda(v => v is string s && s.Length > 0 ? Visibility.Visible : Visibility.Collapsed);
    public static IValueConverter EmptyToVisible { get; } = new Lambda(v => v is string { Length: > 0 } ? Visibility.Collapsed : Visibility.Visible);
    public static IValueConverter InverseBoolToVisible { get; } = new Lambda(v => v is true ? Visibility.Collapsed : Visibility.Visible);
    public static IValueConverter Not { get; } = new Lambda(v => v is not true);

    private sealed class Lambda(Func<object?, object> convert) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}

/// <summary>PasswordBox ne se lie pas nativement : propriété attachée pour la liaison bidirectionnelle.</summary>
/// <remarks>
/// La valeur par défaut est null (et non "") : sinon une liaison initiale sur une chaîne vide ne déclenche pas
/// OnPasswordChanged, l'abonnement à PasswordChanged n'a jamais lieu et la saisie n'atteint pas le ViewModel.
/// </remarks>
public static class PasswordBinding
{
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.RegisterAttached(
        "Password", typeof(string), typeof(PasswordBinding),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPasswordChanged));

    public static string? GetPassword(DependencyObject d) => (string?)d.GetValue(PasswordProperty);
    public static void SetPassword(DependencyObject d, string? value) => d.SetValue(PasswordProperty, value);

    private static void OnPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box) return;
        box.PasswordChanged -= Changed;
        if (box.Password != (string?)e.NewValue) box.Password = (string?)e.NewValue ?? "";
        box.PasswordChanged += Changed;
    }

    private static void Changed(object sender, RoutedEventArgs e)
    {
        var box = (PasswordBox)sender;
        SetPassword(box, box.Password);
    }
}
