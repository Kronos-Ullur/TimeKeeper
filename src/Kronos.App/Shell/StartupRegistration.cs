using Microsoft.Win32;

namespace Kronos.App.Shell;

/// <summary>Lancement automatique à l'ouverture de session (HKCU\…\Run), en arrière-plan.</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Kronos";
    public const string BackgroundArgument = "--background";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe)
            key.SetValue(ValueName, $"\"{exe}\" {BackgroundArgument}");
        else if (!enabled)
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
