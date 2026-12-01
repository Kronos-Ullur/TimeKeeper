using System.Diagnostics;
using System.Globalization;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.Cli;

/// <summary>Analyse de « kronos-cli ai log … » : produit une déclaration de temps ou une erreur lisible.</summary>
public static class AiLogCommand
{
    public const string Usage = """
        Kronos — déclarer le temps passé par un agent d'IA sur un ticket.

        kronos-cli ai log --duration <durée> [options]
        kronos-cli ai log --start <heure> --end <heure> [options]

          --duration   1h30, 45m, 1.5, 2:15                (ou --start / --end)
          --start      14:00 ou 2026-11-27T14:00            (défaut : maintenant - durée)
          --end        16:10 ou 2026-11-27T16:10
          --tool       nom de l'agent                       (défaut : IA)
          --ticket     référence du ticket (ABC-123, 4512)  (défaut : déduite de la branche git)
          --branch     branche git                          (défaut : branche du dossier --cwd)
          --cwd        dossier de travail                   (défaut : dossier courant)
          --summary    description du travail (commentaire du worklog)
          --session    identifiant de session : une nouvelle déclaration la met à jour

        La session apparaît dans Kronos, onglet « Sessions IA », pour validation avant imputation.

        Exemple :
          kronos-cli ai log --tool "GitHub Copilot" --duration 40m --summary "Refonte du formulaire de connexion"
        """;

    private static readonly string[] Known = ["duration", "start", "end", "tool", "ticket", "branch", "cwd", "summary", "session"];

    public static AiWorkReport Parse(IReadOnlyList<string> args, DateTime now, Func<string, string?>? gitBranch = null)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal)) throw new CliException($"Argument inattendu : {name}");
            if (!Known.Contains(name[2..], StringComparer.OrdinalIgnoreCase)) throw new CliException($"Option inconnue : {name}");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CliException($"Valeur manquante pour {name}");
            options[name[2..]] = args[++i];
        }

        string? Get(string key) => options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        DateTime? start = Get("start") is { } s ? ParseTime(s, now, "--start") : null;
        DateTime? end = Get("end") is { } e ? ParseTime(e, now, "--end") : null;
        TimeSpan duration;

        if (Get("duration") is { } d)
        {
            if (!DurationParser.TryParse(d, out duration) || duration <= TimeSpan.Zero)
                throw new CliException($"Durée invalide : {d} (ex. 1h30, 45m, 1.5)");
        }
        else if (start is { } from && end is { } to)
        {
            if (to < from) to = to.AddDays(1); // ex. 23:30 → 00:15
            duration = to - from;
        }
        else
        {
            throw new CliException("Indiquez --duration, ou --start et --end.");
        }
        if (duration > TimeSpan.FromHours(24)) throw new CliException("Durée supérieure à 24 h : vérifiez la saisie.");

        var cwd = Get("cwd") ?? Environment.CurrentDirectory;
        var branch = Get("branch") ?? (gitBranch ?? GitBranch)(cwd);

        return new AiWorkReport(
            Tool: Get("tool") ?? "IA",
            Start: start ?? (end ?? now) - duration,
            Duration: duration,
            Ticket: Get("ticket"),
            Branch: branch,
            Folder: cwd,
            Summary: Get("summary"),
            SessionId: Get("session"));
    }

    private static DateTime ParseTime(string text, DateTime now, string option)
    {
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var time))
            return DateOnly.FromDateTime(now).ToDateTime(time);
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ||
            DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out at))
            return DateTime.SpecifyKind(at, DateTimeKind.Unspecified);
        throw new CliException($"Heure invalide pour {option} : {text} (ex. 14:00 ou 2026-11-27T14:00)");
    }

    /// <summary>Branche git courante du dossier, ou null hors dépôt / sans git.</summary>
    public static string? GitBranch(string folder)
    {
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", ["-C", folder, "rev-parse", "--abbrev-ref", "HEAD"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (git is null) return null;
            var output = git.StandardOutput.ReadToEnd().Trim();
            if (!git.WaitForExit(3000) || git.ExitCode != 0) return null;
            return output is "" or "HEAD" ? null : output;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}

public sealed class CliException(string message) : Exception(message);
