using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Core.Services;

/// <summary>
/// Machine à états alimentée périodiquement par <see cref="IMeetingDetector"/> : produit une réunion
/// détectée à la fin de chaque appel suffisamment long.
/// </summary>
public sealed class MeetingTracker(IClock clock)
{
    private DateTime? _start;
    private readonly Dictionary<string, int> _titles = new(StringComparer.OrdinalIgnoreCase);

    public bool InCall => _start is not null;
    public DateTime? CallStart => _start;

    public DetectedMeeting? Update(CallSnapshot snapshot, TimeSpan minimumDuration)
    {
        if (snapshot.InCall)
        {
            _start ??= snapshot.StartedAt is { } s && s <= clock.Now ? s : clock.Now;
            if (!string.IsNullOrWhiteSpace(snapshot.Title))
                _titles[snapshot.Title] = _titles.GetValueOrDefault(snapshot.Title) + 1;
            return null;
        }

        if (_start is null) return null;

        var meeting = new DetectedMeeting
        {
            Start = _start.Value,
            End = clock.Now,
            Title = _titles.Count == 0 ? "Appel Teams" : _titles.MaxBy(kv => kv.Value).Key,
        };
        _start = null;
        _titles.Clear();
        return meeting.Duration >= minimumDuration ? meeting : null;
    }
}

/// <summary>Extrait un intitulé d'appel des titres de fenêtres Teams (best effort, dépend de la version).</summary>
public static class TeamsTitleParser
{
    private static readonly HashSet<string> NavigationSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chat", "Conversation", "Conversations", "Activité", "Activity", "Calendrier", "Calendar",
        "Teams", "Équipes", "Equipes", "Appels", "Calls", "Fichiers", "Files", "OneDrive",
        "Applications", "Apps", "Communautés", "Communities", "Copilot", "Paramètres", "Settings",
    };

    private const string Suffix = "Microsoft Teams";

    public static string? ExtractCallTitle(IEnumerable<string> windowTitles)
    {
        string? chatFallback = null;
        foreach (var raw in windowTitles)
        {
            var parts = raw.Split(" | ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => !p.Equals(Suffix, StringComparison.OrdinalIgnoreCase) &&
                            !p.Equals("Microsoft Teams (work or school)", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (parts.Length == 0) continue;

            if (NavigationSections.Contains(parts[0]))
            {
                if (parts.Length > 1 && (parts[0].StartsWith("Chat", StringComparison.OrdinalIgnoreCase) ||
                                         parts[0].StartsWith("Conversation", StringComparison.OrdinalIgnoreCase)))
                    chatFallback ??= parts[1];
                continue;
            }
            return string.Join(" – ", parts);
        }
        return chatFallback;
    }
}

public sealed class MeetingService(
    IMeetingRepository store, TimeEntryService entries, ICalendarReader? calendar, ISettingsStore? settings = null)
{
    public event EventHandler? MeetingsChanged;

    /// <summary>Enrichit (calendrier Outlook) et enregistre une réunion détectée.</summary>
    public async Task<DetectedMeeting> RecordAsync(DetectedMeeting meeting, CancellationToken ct = default)
    {
        var evt = await SafeFindAsync(meeting.Start, meeting.End, ct);
        if (evt is not null)
        {
            if (meeting.Title is "Appel Teams" or "") meeting.Title = evt.Subject;
            else if (!meeting.Title.Contains(evt.Subject, StringComparison.OrdinalIgnoreCase))
                meeting.Title = $"{evt.Subject} ({meeting.Title})";
            meeting.Participants = string.Join(", ", evt.Attendees);
        }
        await store.SaveMeetingAsync(meeting);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
        return meeting;
    }

    /// <summary>Temps de reprise par défaut (paramètres), appliqué aux réunions qui n'en ont pas encore.</summary>
    public async Task<TimeSpan> DefaultRefocusAsync() =>
        settings is null ? TimeSpan.Zero : TimeSpan.FromMinutes(Math.Max(0, (await settings.GetSettingsAsync()).RefocusMinutes));

    /// <summary>Temps de reprise de cette réunion : le sien s'il a été fixé, sinon celui des paramètres.</summary>
    public async Task<TimeSpan> RefocusOfAsync(DetectedMeeting meeting) => meeting.Refocus ?? await DefaultRefocusAsync();

    /// <summary>Temps imputé : durée de l'appel + temps de reprise, à la seconde près (1 minute au minimum).</summary>
    public static TimeSpan ImputedDuration(TimeSpan call, TimeSpan refocus)
    {
        var total = TimeSpan.FromSeconds(Math.Round(call.TotalSeconds + refocus.TotalSeconds));
        return total < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : total;
    }

    public async Task<TimeEntry> AssignAsync(DetectedMeeting meeting, WorkItem? workItem)
    {
        meeting.Refocus = await RefocusOfAsync(meeting);
        var entry = await entries.AddAsync(new TimeEntry
        {
            Date = DateOnly.FromDateTime(meeting.Start),
            Start = meeting.Start,
            Duration = ImputedDuration(meeting.Duration, meeting.Refocus.Value),
            Comment = Comment(meeting),
            Source = EntrySource.Meeting,
            WorkItemLabel = workItem?.Display ?? meeting.Title,
            Project = workItem?.Project ?? "Réunions",
        }, workItem);

        meeting.Status = MeetingStatus.Assigned;
        meeting.TimeEntryId = entry.Id;
        await store.SaveMeetingAsync(meeting);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    public async Task IgnoreAsync(DetectedMeeting meeting)
    {
        meeting.Status = MeetingStatus.Ignored;
        await store.SaveMeetingAsync(meeting);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Saisie de temps créée par l'imputation (null si non imputée ou saisie supprimée depuis).</summary>
    public Task<TimeEntry?> GetEntryAsync(DetectedMeeting meeting) =>
        meeting.TimeEntryId is { } id ? entries.GetAsync(id) : Task.FromResult<TimeEntry?>(null);

    /// <summary>Corrige le titre et la durée (détection imprécise, réunion terminée en retard…).</summary>
    /// <param name="refocus">Temps de reprise propre à cette réunion (null : inchangé).</param>
    public async Task UpdateAsync(DetectedMeeting meeting, string title, TimeSpan duration, TimeSpan? refocus = null)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentException("La durée doit être positive.", nameof(duration));
        if (refocus < TimeSpan.Zero) throw new ArgumentException("Le temps de reprise ne peut pas être négatif.", nameof(refocus));
        if (!string.IsNullOrWhiteSpace(title)) meeting.Title = title.Trim();
        meeting.End = meeting.Start + duration;
        if (refocus is not null) meeting.Refocus = refocus;
        await store.SaveMeetingAsync(meeting);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Change le ticket et/ou la durée d'une réunion déjà imputée. La saisie est corrigée (et la correction
    /// répercutée dans l'outil distant) ; si elle a été supprimée entre-temps, une nouvelle imputation est faite.
    /// </summary>
    public async Task<TimeEntry> ReassignAsync(
        DetectedMeeting meeting, WorkItem? workItem, string title, TimeSpan duration, TimeSpan? refocus = null)
    {
        var entry = await GetEntryAsync(meeting);
        await UpdateAsync(meeting, title, duration, refocus);
        if (entry is null) return await AssignAsync(meeting, workItem);

        var imputed = ImputedDuration(duration, await RefocusOfAsync(meeting));
        var updated = await entries.ModifyAsync(entry.Id, entry.Date, imputed, Comment(meeting), workItem);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    /// <summary>Annule l'imputation : la saisie est supprimée (et retirée de l'outil distant), la réunion redevient à imputer.</summary>
    public async Task UnassignAsync(DetectedMeeting meeting)
    {
        if (meeting.TimeEntryId is { } id) await entries.DeleteAsync(id);
        meeting.TimeEntryId = null;
        meeting.Status = MeetingStatus.New;
        await store.SaveMeetingAsync(meeting);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Remet une réunion ignorée dans la liste à imputer.</summary>
    public async Task RestoreAsync(DetectedMeeting meeting)
    {
        meeting.Status = MeetingStatus.New;
        await store.SaveMeetingAsync(meeting);
        MeetingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string Comment(DetectedMeeting meeting) =>
        string.IsNullOrWhiteSpace(meeting.Participants)
            ? $"Réunion : {meeting.Title}"
            : $"Réunion : {meeting.Title} — avec {meeting.Participants}";

    /// <summary>
    /// Intègre l'historique d'appels fiable (Graph) : complète la réunion détectée en direct qui correspond
    /// (durée exacte, participants) ou crée celles qui ont été manquées (Kronos fermé, poste en veille…).
    /// Renvoie le nombre de nouvelles réunions à imputer.
    /// </summary>
    public async Task<int> ReconcileAsync(IReadOnlyList<CallRecordInfo> calls, CancellationToken ct = default)
    {
        if (calls.Count == 0) return 0;
        var from = DateOnly.FromDateTime(calls.Min(c => c.Start)).AddDays(-1);
        var to = DateOnly.FromDateTime(calls.Max(c => c.End)).AddDays(1);
        var known = (await store.GetMeetingsAsync(from, to)).ToList();
        int added = 0;

        foreach (var call in calls.OrderBy(c => c.Start))
        {
            if (known.Any(m => m.ExternalId == call.Id)) continue;

            var match = known
                .Where(m => m.ExternalId is null && Overlap(m.Start, m.End, call.Start, call.End) >= 0.5)
                .OrderByDescending(m => Overlap(m.Start, m.End, call.Start, call.End))
                .FirstOrDefault();

            if (match is not null)
            {
                match.ExternalId = call.Id;
                if (match.Status == MeetingStatus.New)
                {
                    // Durée de l'appel côté Teams, plus fiable que l'échantillonnage local.
                    match.Start = call.Start;
                    match.End = call.End;
                }
                if (!string.IsNullOrWhiteSpace(call.Title) && match.Title is "Appel Teams" or "") match.Title = call.Title;
                if (call.Participants.Count > 0) match.Participants = string.Join(", ", call.Participants);
                await store.SaveMeetingAsync(match);
                continue;
            }

            var meeting = new DetectedMeeting
            {
                Start = call.Start,
                End = call.End,
                Title = string.IsNullOrWhiteSpace(call.Title) ? "Appel Teams" : call.Title,
                Participants = string.Join(", ", call.Participants),
                ExternalId = call.Id,
                Source = MeetingSource.GraphHistory,
            };
            if (meeting.Title == "Appel Teams" && await SafeFindAsync(call.Start, call.End, ct) is { } evt)
                meeting.Title = evt.Subject;
            await store.SaveMeetingAsync(meeting);
            known.Add(meeting);
            added++;
        }

        MeetingsChanged?.Invoke(this, EventArgs.Empty);
        return added;
    }

    /// <summary>Part de la plus courte des deux périodes couverte par leur intersection (0 à 1).</summary>
    public static double Overlap(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd)
    {
        var start = aStart > bStart ? aStart : bStart;
        var end = aEnd < bEnd ? aEnd : bEnd;
        var shortest = Math.Min((aEnd - aStart).TotalSeconds, (bEnd - bStart).TotalSeconds);
        return end <= start || shortest <= 0 ? 0 : (end - start).TotalSeconds / shortest;
    }

    private async Task<CalendarEvent?> SafeFindAsync(DateTime start, DateTime end, CancellationToken ct)
    {
        if (calendar is null) return null;
        try { return await calendar.FindOverlappingAsync(start, end, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // calendrier indisponible : on garde le titre détecté.
        }
    }
}
