using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Kronos.App.Services;

/// <summary>Boîtes de dialogue, abstraites pour que les ViewModels restent testables sans fenêtre.</summary>
public interface IDialogService
{
    bool Confirm(string message, bool warning = false);

    /// <summary>true = Oui, false = Non, null = Annuler.</summary>
    bool? AskYesNoCancel(string message, string title);

    /// <summary>Chemin choisi, ou null si l'utilisateur annule.</summary>
    string? AskSaveFile(string defaultFileName, string filter);

    void ShowError(string message);
}

/// <summary>Exécute une action sur le thread de l'interface (les événements des services peuvent venir d'ailleurs).</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Chemins des données locales.</summary>
public sealed record AppPaths(string DataFolder)
{
    public string Database => Path.Combine(DataFolder, "kronos.db");
    public string ErrorLog => Path.Combine(DataFolder, "errors.log");

    public static AppPaths Default { get; } =
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kronos"));
}

public sealed class WpfDialogService : IDialogService
{
    private const string Title = "Kronos";

    public bool Confirm(string message, bool warning = false) =>
        MessageBox.Show(message, Title, MessageBoxButton.YesNo, warning ? MessageBoxImage.Warning : MessageBoxImage.Question)
        == MessageBoxResult.Yes;

    public bool? AskYesNoCancel(string message, string title) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };

    public string? AskSaveFile(string defaultFileName, string filter)
    {
        var dialog = new SaveFileDialog { FileName = defaultFileName, Filter = filter };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public void ShowError(string message) => MessageBox.Show(message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
}

public sealed class WpfUiDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.InvokeAsync(action);
    }
}
