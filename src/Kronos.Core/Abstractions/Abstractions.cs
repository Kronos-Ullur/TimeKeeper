using Kronos.Core.Models;

namespace Kronos.Core.Abstractions;

public interface IClock
{
    DateTime Now { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime Now => DateTime.Now;
}

/// <summary>Stockage local (source de vérité, fonctionne hors ligne).</summary>
public interface IKronosStore
{
    Task<IReadOnlyList<TimeEntry>> GetEntriesAsync(DateOnly from, DateOnly to);
    Task<IReadOnlyList<TimeEntry>> GetEntriesBySyncStatusAsync(SyncStatus status);
    Task<TimeEntry?> GetEntryAsync(Guid id);
    Task SaveEntryAsync(TimeEntry entry);
    Task DeleteEntryAsync(Guid id);

    Task<IReadOnlyList<WorkItem>> SearchWorkItemsAsync(string? text, int limit = 30);
    Task<WorkItem?> GetWorkItemAsync(string key);
    Task SaveWorkItemsAsync(IEnumerable<WorkItem> items);
    Task<int> NextLocalWorkItemNumberAsync();

    Task<IReadOnlyList<ConnectorConfig>> GetConnectorsAsync();
    Task SaveConnectorAsync(ConnectorConfig connector);
    Task DeleteConnectorAsync(Guid id);

    Task<IReadOnlyList<DetectedMeeting>> GetMeetingsAsync(DateOnly from, DateOnly to);
    Task SaveMeetingAsync(DetectedMeeting meeting);

    Task<KronosSettings> GetSettingsAsync();
    Task SaveSettingsAsync(KronosSettings settings);

    Task<bool> WasAlertSentAsync(Guid ruleId, DateOnly date);
    Task MarkAlertSentAsync(Guid ruleId, DateOnly date);
}

public sealed record RemoteWorkItem(string ExternalId, string Title, string Project, string Status, string Url, string? Reference = null);

/// <summary>Adaptateur vers un outil de gestion de projet (Jira, Azure DevOps…).</summary>
public interface IProjectConnector
{
    Task TestConnectionAsync(CancellationToken ct);
    Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct);
    Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct);

    /// <summary>Envoie le temps et renvoie l'identifiant distant de la saisie.</summary>
    Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct);

    Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct);
}

public interface IConnectorFactory
{
    IProjectConnector Create(ConnectorConfig config);
}

/// <summary>Erreur transitoire (réseau absent, timeout, 5xx) : la saisie reste en attente et sera réessayée.</summary>
public class ConnectorUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Erreur définitive (authentification, ticket inexistant…) : la saisie passe en échec.</summary>
public class ConnectorException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Instantané de l'état d'appel Teams.</summary>
public sealed record CallSnapshot(bool InCall, DateTime? StartedAt, string? Title);

public interface IMeetingDetector
{
    Task<CallSnapshot> ProbeAsync(CancellationToken ct);
}

public sealed record CalendarEvent(string Subject, DateTime Start, DateTime End, IReadOnlyList<string> Attendees);

public interface ICalendarReader
{
    Task<CalendarEvent?> FindOverlappingAsync(DateTime start, DateTime end, CancellationToken ct);
}

/// <summary>Appel ou réunion terminé, connu de façon fiable (ex. Microsoft Graph).</summary>
public sealed record CallRecordInfo(
    string Id, DateTime Start, DateTime End, string Title, IReadOnlyList<string> Participants, string Kind);

/// <summary>Historique des appels/réunions auxquels l'utilisateur a participé.</summary>
public interface ICallHistorySource
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<CallRecordInfo>> GetCallsAsync(DateTime since, CancellationToken ct);
}

public enum NotificationTarget
{
    Today,
    History,
    Meetings,
}

public interface INotifier
{
    void Notify(string title, string message, NotificationTarget target = NotificationTarget.Today);
}
