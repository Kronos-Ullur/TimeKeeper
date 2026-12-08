using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Core.Services;

/// <summary>Journée ramenée à la durée cible : total avant et après, nombre de saisies corrigées.</summary>
public sealed record DayBalance(DateOnly Date, TimeSpan Before, TimeSpan After, int Changed)
{
    public string Describe() =>
        $"Journée du {Date:dd/MM} ramenée de {DurationParser.Format(Before)} à {DurationParser.Format(After)} " +
        $"({Changed} saisie(s) ajustée(s) au prorata des projets).";
}

/// <summary>
/// Répartition de fin de journée : si le total du jour diffère de la durée cible (8 h par défaut), chaque saisie est
/// mise à l'échelle pour que le jour fasse exactement la cible. Chaque projet garde donc son pourcentage de la journée
/// (et, dans un projet, chaque ticket garde sa part). Les saisies déjà envoyées sont corrigées dans l'outil distant
/// par la synchronisation.
/// </summary>
public sealed class DayBalanceService(
    ITimeEntryRepository store, TimeEntryService entries, TimerService timer, ISettingsStore settings,
    IRuntimeStateStore runtime, IClock clock)
{
    /// <summary>Nombre de jours passés rattrapés au plus (Kronos fermé plusieurs jours).</summary>
    public const int CatchUpDays = 7;

    /// <summary>
    /// Nouvelles durées (à la minute) des saisies pour que leur total fasse <paramref name="target"/>, proportionnellement
    /// à leur durée actuelle. Méthode du plus fort reste : le total tombe juste malgré les arrondis. Chaque saisie garde
    /// au moins une minute. Null si la répartition est impossible (aucun temps, ou plus de saisies que de minutes).
    /// </summary>
    public static IReadOnlyDictionary<Guid, TimeSpan>? Distribute(IReadOnlyList<TimeEntry> dayEntries, TimeSpan target)
    {
        var items = dayEntries.Where(e => e.Duration > TimeSpan.Zero).ToList();
        var total = items.Sum(e => e.Duration.TotalMinutes);
        var targetMinutes = (long)Math.Round(target.TotalMinutes);
        if (items.Count == 0 || total <= 0 || targetMinutes < items.Count) return null;

        var exact = items.Select(e => e.Duration.TotalMinutes * targetMinutes / total).ToArray();
        var minutes = exact.Select(x => Math.Max(1L, (long)Math.Floor(x))).ToArray();
        var diff = targetMinutes - minutes.Sum();

        // Minutes manquantes : aux plus forts restes. Minutes en trop (planchers à 1 min) : aux plus grosses saisies.
        while (diff != 0)
        {
            var order = Enumerable.Range(0, items.Count);
            if (diff > 0)
            {
                foreach (var i in order.OrderByDescending(i => exact[i] - minutes[i]).ThenByDescending(i => exact[i]))
                {
                    if (diff == 0) break;
                    minutes[i]++;
                    diff--;
                }
            }
            else
            {
                foreach (var i in order.Where(i => minutes[i] > 1).OrderBy(i => exact[i] - minutes[i]).ThenByDescending(i => minutes[i]))
                {
                    if (diff == 0) break;
                    minutes[i]--;
                    diff++;
                }
            }
        }

        return items.Select((e, i) => (e.Id, Duration: TimeSpan.FromMinutes(minutes[i])))
            .ToDictionary(x => x.Id, x => x.Duration);
    }

    public static TimeSpan Target(KronosSettings s) => TimeSpan.FromMinutes(Math.Round(s.DailyTargetHours * 60));

    public async Task<TimeSpan> GetTargetAsync() => Target(await settings.GetSettingsAsync());

    /// <summary>Ramène le jour à la durée cible. Null s'il n'y a rien à faire (aucune saisie, ou déjà juste).</summary>
    public async Task<DayBalance?> BalanceAsync(DateOnly day)
    {
        var target = Target(await settings.GetSettingsAsync());
        var list = await store.GetEntriesAsync(day, day);
        var before = ReportService.Sum(list);
        if (list.Count == 0 || before == target) return null;

        var durations = Distribute(list, target);
        if (durations is null) return null;

        var changed = 0;
        foreach (var entry in list)
        {
            if (!durations.TryGetValue(entry.Id, out var duration) || duration == entry.Duration) continue;
            entry.Duration = duration;
            await entries.UpdateAsync(entry,
                $"Répartition de la journée sur {DurationParser.Format(target)} (total saisi : {DurationParser.Format(before)})");
            changed++;
        }
        return new DayBalance(day, before, target, changed);
    }

    /// <summary>
    /// Répartition automatique : chaque jour ouvré terminé (heure de fin passée, chronomètre arrêté) est ramené une
    /// fois à la durée cible. Les jours manqués pendant que Kronos était fermé sont rattrapés au démarrage.
    /// </summary>
    public async Task<IReadOnlyList<DayBalance>> RunEndOfDayAsync()
    {
        var s = await settings.GetSettingsAsync();
        if (!s.AutoBalanceDay) return [];

        var now = clock.Now;
        var today = DateOnly.FromDateTime(now);
        // Première exécution : rien de rétroactif avant aujourd'hui, mais le point de départ est retenu pour rattraper
        // les jours suivants même si Kronos est fermé avant la fin de journée.
        if (await runtime.GetLastBalancedDayAsync() is not { } last)
        {
            last = today.AddDays(-1);
            await runtime.SetLastBalancedDayAsync(last);
        }
        var first = last.AddDays(1);
        if (first < today.AddDays(-CatchUpDays)) first = today.AddDays(-CatchUpDays);

        var done = new List<DayBalance>();
        for (var day = first; day <= today; day = day.AddDays(1))
        {
            if (!IsOver(day, s, now)) break; // jour en cours : on attend la fin de journée
            if (s.IsWorkingDay(day) && await BalanceAsync(day) is { } balance) done.Add(balance);
            await runtime.SetLastBalancedDayAsync(day);
        }
        return done;
    }

    /// <summary>Le jour est-il terminé : heure de fin passée et aucun chronomètre lancé ce jour-là (ou avant) qui tourne.</summary>
    private bool IsOver(DateOnly day, KronosSettings s, DateTime now)
    {
        if (timer.Current is { } running && DateOnly.FromDateTime(running.StartedAt) <= day) return false;
        return now >= day.ToDateTime(s.WorkDayEnd);
    }
}
