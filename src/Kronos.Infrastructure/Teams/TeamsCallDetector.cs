using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Kronos.Core.Abstractions;
using Kronos.Core.Services;
using Microsoft.Win32;

namespace Kronos.Infrastructure.Teams;

/// <summary>
/// Détecte un appel / une réunion Teams sans Microsoft Graph :
///  1. Windows enregistre l'usage du micro par application (CapabilityAccessManager) :
///     LastUsedTimeStop = 0 ⇒ micro en cours d'utilisation, LastUsedTimeStart = début.
///  2. Le titre des fenêtres Teams donne l'interlocuteur ou le nom de la réunion.
/// Rien n'est envoyé hors du poste.
/// </summary>
public interface ILocalCallDetector
{
    CallSnapshot Probe();
    string? ReadCallTitle();
}

/// <summary>Mode dégradé (sans Microsoft Graph).</summary>
public sealed class TeamsCallDetector : ILocalCallDetector, IMeetingDetector
{
    private const string MicrophoneKey =
        @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    private static readonly string[] TeamsProcesses = ["ms-teams", "Teams"];

    public Task<CallSnapshot> ProbeAsync(CancellationToken ct) => Task.FromResult(Probe());

    string? ILocalCallDetector.ReadCallTitle() => ReadCallTitle();

    public CallSnapshot Probe()
    {
        var since = ReadTeamsMicrophoneUsage();
        if (since is null) return new CallSnapshot(false, null, null);
        return new CallSnapshot(true, since == DateTime.MinValue ? null : since, ReadCallTitle());
    }

    /// <summary>Renvoie null si le micro n'est pas utilisé par Teams, sinon l'heure de début (MinValue si inconnue).</summary>
    private static DateTime? ReadTeamsMicrophoneUsage()
    {
        using var root = Registry.CurrentUser.OpenSubKey(MicrophoneKey);
        if (root is null) return null;

        // Nouveau Teams (application empaquetée MSIX)
        foreach (var name in root.GetSubKeyNames().Where(n => n.StartsWith("MSTeams_", StringComparison.OrdinalIgnoreCase)))
        {
            using var key = root.OpenSubKey(name);
            if (InUse(key) is { } start) return start;
        }

        // Teams classique / installations non empaquetées : chemins avec '#' à la place de '\'
        using var nonPackaged = root.OpenSubKey("NonPackaged");
        if (nonPackaged is not null)
        {
            foreach (var name in nonPackaged.GetSubKeyNames().Where(n =>
                         n.EndsWith("#Teams.exe", StringComparison.OrdinalIgnoreCase) ||
                         n.EndsWith("#ms-teams.exe", StringComparison.OrdinalIgnoreCase)))
            {
                using var key = nonPackaged.OpenSubKey(name);
                if (InUse(key) is { } start) return start;
            }
        }
        return null;
    }

    private static DateTime? InUse(RegistryKey? key)
    {
        if (key is null) return null;
        var start = key.GetValue("LastUsedTimeStart") is long s ? s : 0;
        var stop = key.GetValue("LastUsedTimeStop") is long e ? e : -1;
        if (start <= 0 || stop != 0) return null;
        try { return DateTime.FromFileTime(start); }
        catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
    }

    public static string? ReadCallTitle()
    {
        var pids = TeamsProcesses
            .SelectMany(n => { try { return Process.GetProcessesByName(n); } catch { return []; } })
            .Select(p => { using (p) return (uint)p.Id; })
            .ToHashSet();
        if (pids.Count == 0) return null;

        var titles = new List<string>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!pids.Contains(pid)) return true;
            var length = GetWindowTextLength(hwnd);
            if (length == 0) return true;
            var sb = new StringBuilder(length + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            titles.Add(sb.ToString());
            return true;
        }, IntPtr.Zero);

        return TeamsTitleParser.ExtractCallTitle(titles);
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
}
