namespace Kronos.Core.Models;

/// <summary>Type d'outil de gestion de projet. <see cref="Local"/> = mode autonome, sans outil externe.</summary>
public enum ConnectorKind
{
    Local = 0,
    Jira = 1,
    AzureDevOps = 2,
}

public enum EntrySource
{
    Manual = 0,
    Timer = 1,
    Meeting = 2,
}

public enum SyncStatus
{
    /// <summary>Saisie purement locale (mode autonome ou sans ticket) : rien à envoyer.</summary>
    LocalOnly = 0,
    /// <summary>En attente d'envoi vers l'outil source (hors ligne ou pas encore synchronisée).</summary>
    Pending = 1,
    Synced = 2,
    /// <summary>Refusée par l'outil source (erreur non transitoire) : intervention nécessaire.</summary>
    Failed = 3,
}

public enum MeetingStatus
{
    New = 0,
    Assigned = 1,
    Ignored = 2,
}

public enum AlertKind
{
    /// <summary>Aucun temps saisi le jour ouvré précédent.</summary>
    NoTimeYesterday = 0,
    /// <summary>Total du jour inférieur au seuil à l'heure de contrôle.</summary>
    DayBelowThreshold = 1,
    /// <summary>Total de la semaine inférieur au prorata du seuil hebdomadaire.</summary>
    WeekBelowThreshold = 2,
}

public sealed class ConnectorConfig
{
    /// <summary>Identifiant réservé au mode autonome.</summary>
    public static readonly Guid LocalId = Guid.Empty;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public ConnectorKind Kind { get; set; }

    /// <summary>Jira : https://societe.atlassian.net — Azure DevOps : https://dev.azure.com/organisation</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Jira : clé(s) de projet séparées par des virgules — Azure DevOps : nom du projet.</summary>
    public string Project { get; set; } = "";

    /// <summary>Jira : e-mail du compte. Inutilisé pour Azure DevOps.</summary>
    public string UserName { get; set; } = "";

    /// <summary>Jeton d'API / PAT, en clair en mémoire, chiffré (DPAPI) au repos.</summary>
    public string Secret { get; set; } = "";

    /// <summary>Type de ticket créé depuis Kronos (ex. Task, Tâche, Bug).</summary>
    public string DefaultWorkItemType { get; set; } = "Task";

    public bool Enabled { get; set; } = true;

    public override string ToString() => Name;
}

public sealed class WorkItem
{
    public Guid ConnectorId { get; set; }
    public string ExternalId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Project { get; set; } = "";
    public string Status { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTime? LastUsed { get; set; }

    public string Key => BuildKey(ConnectorId, ExternalId);
    public bool IsLocal => ConnectorId == ConnectorConfig.LocalId;
    public string Display => $"{ExternalId} · {Title}";

    public static string BuildKey(Guid connectorId, string externalId) => $"{connectorId:N}:{externalId}";

    public override string ToString() => Display;
}

public sealed class TimeEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateOnly Date { get; set; }
    public DateTime? Start { get; set; }
    public TimeSpan Duration { get; set; }

    public string? WorkItemKey { get; set; }
    public string WorkItemLabel { get; set; } = "";
    public string Project { get; set; } = "";
    public Guid ConnectorId { get; set; } = ConnectorConfig.LocalId;

    public string Comment { get; set; } = "";
    public EntrySource Source { get; set; }

    public SyncStatus SyncStatus { get; set; }
    public string? RemoteId { get; set; }
    public string? SyncError { get; set; }
    public DateTime UpdatedAt { get; set; }

    public string? ExternalId => WorkItemKey is null ? null : WorkItemKey[(WorkItemKey.IndexOf(':') + 1)..];
}

public sealed class DetectedMeeting
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public string Title { get; set; } = "";
    public string Participants { get; set; } = "";
    public MeetingStatus Status { get; set; }
    public Guid? TimeEntryId { get; set; }

    public TimeSpan Duration => End - Start;
}

public sealed class AlertRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AlertKind Kind { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Seuil en heures (ignoré pour <see cref="AlertKind.NoTimeYesterday"/>).</summary>
    public double ThresholdHours { get; set; }

    /// <summary>Heure à partir de laquelle la règle est évaluée.</summary>
    public TimeOnly NotifyAt { get; set; } = new(10, 0);

    public string Description => Kind switch
    {
        AlertKind.NoTimeYesterday => "Aucun temps saisi le jour ouvré précédent",
        AlertKind.DayBelowThreshold => $"Moins de {ThresholdHours:0.#} h saisies aujourd'hui",
        AlertKind.WeekBelowThreshold => $"Semaine en retard sur l'objectif de {ThresholdHours:0.#} h",
        _ => Kind.ToString(),
    };
}

public sealed record Alert(Guid RuleId, AlertKind Kind, DateOnly ForDate, string Message);

public sealed class RunningTimer
{
    public string? WorkItemKey { get; set; }
    public string Label { get; set; } = "";
    public string Project { get; set; } = "";
    public Guid ConnectorId { get; set; }
    public string Comment { get; set; } = "";
    public DateTime StartedAt { get; set; }
}

public sealed class KronosSettings
{
    public TimeOnly WorkDayStart { get; set; } = new(9, 0);
    public TimeOnly WorkDayEnd { get; set; } = new(18, 0);

    public List<DayOfWeek> WorkingDays { get; set; } =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

    public bool RemindersEnabled { get; set; } = true;
    public int ReminderIntervalMinutes { get; set; } = 60;

    public bool TeamsDetectionEnabled { get; set; } = true;
    public int MinMeetingMinutes { get; set; } = 5;

    /// <summary>Met le chronomètre en pause pendant un appel Teams (évite le double comptage) et le relance après.</summary>
    public bool PauseTimerDuringCalls { get; set; } = true;

    /// <summary>Durée de verrouillage de session au-delà de laquelle on signale un timer resté actif.</summary>
    public int IdleWarningMinutes { get; set; } = 15;

    public bool StartWithWindows { get; set; }

    public List<AlertRule> AlertRules { get; set; } =
    [
        new() { Kind = AlertKind.NoTimeYesterday, NotifyAt = new(9, 30) },
        new() { Kind = AlertKind.DayBelowThreshold, ThresholdHours = 6, NotifyAt = new(17, 30) },
        new() { Kind = AlertKind.WeekBelowThreshold, ThresholdHours = 35, NotifyAt = new(16, 0), Enabled = false },
    ];

    public RunningTimer? RunningTimer { get; set; }

    public bool IsWorkingDay(DateOnly date) => WorkingDays.Contains(date.DayOfWeek);
}
