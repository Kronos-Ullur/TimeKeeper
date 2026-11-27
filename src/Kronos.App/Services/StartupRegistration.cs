using Microsoft.Win32;

namespace Kronos.App.Services;

/// <summary>Lancement automatique à l'ouverture de session.</summary>
public interface IStartupRegistration
{
    bool IsEnabled();
    void Set(bool enabled);
}

/// <summary>Implémentation Windows (HKCU\…\Run), démarrage en arrière-plan.</summary>
public sealed class StartupRegistration : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Kronos";
    public const string BackgroundArgument = "--background";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe)
            key.SetValue(ValueName, $"\"{exe}\" {BackgroundArgument}");
        else if (!enabled)
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
