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

public sealed class MeetingService(IKronosStore store, TimeEntryService entries, ICalendarReader? calendar)
{
    public event EventHandler? MeetingsChanged;

    /// <summary>Enrichit (calendrier Outlook) et enregistre une réunion détectée.</summary>
    public async Task<DetectedMeeting> RecordAsync(DetectedMeeting meeting)
    {
        var evt = SafeFind(meeting.Start, meeting.End);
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

    public async Task<TimeEntry> AssignAsync(DetectedMeeting meeting, WorkItem? workItem)
    {
        var entry = await entries.AddAsync(new TimeEntry
        {
            Date = DateOnly.FromDateTime(meeting.Start),
            Start = meeting.Start,
            Duration = TimeSpan.FromMinutes(Math.Max(1, Math.Round(meeting.Duration.TotalMinutes))),
            Comment = string.IsNullOrWhiteSpace(meeting.Participants)
                ? $"Réunion : {meeting.Title}"
                : $"Réunion : {meeting.Title} — avec {meeting.Participants}",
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

    private CalendarEvent? SafeFind(DateTime start, DateTime end)
    {
        try { return calendar?.FindOverlapping(start, end); }
        catch { return null; } // Outlook absent ou indisponible : on garde le titre Teams.
    }
}
