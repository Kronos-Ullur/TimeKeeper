namespace Kronos.Core.Models;

public enum EntrySource
{
    Manual = 0,
    Timer = 1,
    Meeting = 2,
    /// <summary>Temps de travail d'un agent d'IA (Claude Code, Copilot…).</summary>
    Ai = 3,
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

public enum MeetingSource
{
    /// <summary>Détection en direct (présence Graph ou micro).</summary>
    Live = 0,
    /// <summary>Retrouvé dans l'historique d'appels Microsoft Graph (durée et participants exacts).</summary>
    GraphHistory = 1,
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

    /// <summary>Type d'outil (identifiant du descripteur, ex. « jira »). Le cœur ne connaît aucun outil en particulier.</summary>
    public string Type { get; set; } = "";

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

    /// <summary>Paramètres propres à un type de connecteur (chiffrés au repos, comme le jeton).</summary>
    public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string Option(string key, string fallback = "") =>
        Options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

    // Clés des propriétés standard, utilisables dans les champs des descripteurs.
    public const string BaseUrlKey = nameof(BaseUrl);
    public const string ProjectKey = nameof(Project);
    public const string UserNameKey = nameof(UserName);
    public const string SecretKey = nameof(Secret);
    public const string WorkItemTypeKey = nameof(DefaultWorkItemType);

    /// <summary>Lit une propriété standard ou, à défaut, une option.</summary>
    public string GetValue(string key) => key switch
    {
        BaseUrlKey => BaseUrl,
        ProjectKey => Project,
        UserNameKey => UserName,
        SecretKey => Secret,
        WorkItemTypeKey => DefaultWorkItemType,
        _ => Options.TryGetValue(key, out var v) ? v : "",
    };

    /// <summary>Écrit une propriété standard ou une option (une option vide est supprimée).</summary>
    public void SetValue(string key, string? value)
    {
        value = value?.Trim() ?? "";
        switch (key)
        {
            case BaseUrlKey: BaseUrl = value.TrimEnd('/'); break;
            case ProjectKey: Project = value; break;
            case UserNameKey: UserName = value; break;
            case SecretKey: Secret = value; break;
            case WorkItemTypeKey: DefaultWorkItemType = value; break;
            default:
                if (value.Length == 0) Options.Remove(key);
                else Options[key] = value;
                break;
        }
    }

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

    /// <summary>Référence lisible quand l'identifiant technique ne l'est pas (ex. Zoho « DC-T12 », Kantree « #482 »).</summary>
    public string? Reference { get; set; }

    /// <summary>Avertissement de création à afficher (non persisté).</summary>
    public string? Notice { get; set; }

    public string Key => BuildKey(ConnectorId, ExternalId);
    public bool IsLocal => ConnectorId == ConnectorConfig.LocalId;
    public string DisplayId => string.IsNullOrWhiteSpace(Reference) ? ExternalId : Reference;
    public string Display => $"{DisplayId} · {Title}";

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

    /// <summary>Ce qui est actuellement enregistré dans l'outil distant (null : rien n'y a été envoyé).</summary>
    public SentTime? Sent { get; set; }

    /// <summary>Supprimée par l'utilisateur, en attente de retrait dans l'outil distant.</summary>
    public bool IsDeleted { get; set; }

    public string? ExternalId => WorkItemKey is null ? null : WorkItemKey[(WorkItemKey.IndexOf(':') + 1)..];

    /// <summary>Le temps doit-il figurer dans un outil distant ?</summary>
    public bool BelongsRemote => !IsDeleted && WorkItemKey is not null && ConnectorId != ConnectorConfig.LocalId;

    /// <summary>L'outil distant reflète-t-il exactement cette saisie ?</summary>
    public bool MatchesSent => BelongsRemote ? Sent is { } s && s.Matches(this) : Sent is null;
}

/// <summary>Instantané d'un temps tel qu'il a été envoyé : sert à le corriger ou le retirer ensuite.</summary>
public sealed record SentTime(
    Guid ConnectorId, string ExternalId, string RemoteId, DateOnly Date, DateTime? Start, TimeSpan Duration, string Comment)
{
    public static SentTime Of(TimeEntry e, string remoteId) =>
        new(e.ConnectorId, e.ExternalId!, remoteId, e.Date, e.Start, e.Duration, e.Comment);

    public bool SameTicket(TimeEntry e) => ConnectorId == e.ConnectorId && ExternalId == e.ExternalId;

    public bool Matches(TimeEntry e) =>
        SameTicket(e) && Date == e.Date && Start == e.Start && Duration == e.Duration && Comment == e.Comment;
}

public enum EntryChangeKind
{
    Created = 0,
    Modified = 1,
    Deleted = 2,
    /// <summary>Temps envoyé à l'outil distant.</summary>
    Sent = 3,
    /// <summary>Temps corrigé dans l'outil distant.</summary>
    RemoteUpdated = 4,
    /// <summary>Temps retiré de l'outil distant.</summary>
    RemoteDeleted = 5,
    SyncFailed = 6,
}

/// <summary>Ligne de l'historique d'une saisie (conservée même après sa suppression).</summary>
public sealed class EntryChange
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EntryId { get; set; }
    public DateTime At { get; set; }
    public EntryChangeKind Kind { get; set; }
    public string Description { get; set; } = "";
}

/// <summary>Charge prévue (prévisionnel) sur un projet pour un jour donné.</summary>
public sealed class PlannedLoad
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Project { get; set; } = "";

    /// <summary>Jour planifié.</summary>
    public DateOnly Date { get; set; }
    public TimeSpan Planned { get; set; }
    public string Note { get; set; } = "";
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

    /// <summary>Identifiant de l'appel dans Teams (Graph) : évite les doublons.</summary>
    public string? ExternalId { get; set; }
    public MeetingSource Source { get; set; }

    /// <summary>
    /// Temps de reprise (déconcentration) ajouté à l'appel lors de l'imputation : le temps de se remettre dans
    /// l'activité interrompue. Null tant que la réunion n'est pas imputée (le paramètre par défaut s'applique).
    /// </summary>
    public TimeSpan? Refocus { get; set; }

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

    /// <summary>
    /// Temps de reprise ajouté à chaque réunion imputée : interrompu par un appel de 30 s, il faut ~5 min pour se
    /// remettre dans son activité, d'où 5 min 30 imputées. 0 pour désactiver.
    /// </summary>
    public int RefocusMinutes { get; set; } = 5;

    /// <summary>Met le chronomètre en pause pendant un appel Teams (évite le double comptage) et le relance après.</summary>
    public bool PauseTimerDuringCalls { get; set; } = true;

    /// <summary>Durée de verrouillage de session au-delà de laquelle on signale un timer resté actif.</summary>
    public int IdleWarningMinutes { get; set; } = 15;

    /// <summary>Temps disponible par jour ouvré pour le plan de charge (1 j = cette durée).</summary>
    public double DailyCapacityHours { get; set; } = 7;

    /// <summary>Durée d'une journée complète : cible de la répartition de fin de journée.</summary>
    public double DailyTargetHours { get; set; } = 8;

    /// <summary>En fin de journée, ramener le total du jour à <see cref="DailyTargetHours"/> au prorata des projets.</summary>
    public bool AutoBalanceDay { get; set; } = true;

    public bool StartWithWindows { get; set; }

    public List<AlertRule> AlertRules { get; set; } =
    [
        new() { Kind = AlertKind.NoTimeYesterday, NotifyAt = new(9, 30) },
        new() { Kind = AlertKind.DayBelowThreshold, ThresholdHours = 6, NotifyAt = new(17, 30) },
        new() { Kind = AlertKind.WeekBelowThreshold, ThresholdHours = 35, NotifyAt = new(16, 0), Enabled = false },
    ];

    public GraphSettings Graph { get; set; } = new();

    public AiTrackingSettings Ai { get; set; } = new();

    public bool IsWorkingDay(DateOnly date) => WorkingDays.Contains(date.DayOfWeek);
}


/// <summary>
/// Connexion Microsoft 365 (Graph, permissions déléguées). Si elle est absente ou refusée,
/// Kronos passe en mode dégradé : détection locale par le micro et Outlook classique.
/// </summary>
public sealed class GraphSettings
{
    public bool Enabled { get; set; }

    /// <summary>Application (client) ID de l'inscription Entra ID (application publique, redirection http://localhost).</summary>
    public string ClientId { get; set; } = "";

    /// <summary>ID ou domaine du tenant ; « organizations » = tout compte professionnel.</summary>
    public string TenantId { get; set; } = "organizations";

    /// <summary>Presence.Read : savoir en direct si l'on est en appel / réunion.</summary>
    public bool UsePresence { get; set; } = true;

    /// <summary>Calendars.Read : sujet et participants des réunions planifiées.</summary>
    public bool UseCalendar { get; set; } = true;

    /// <summary>Chat.Read : historique des appels (durée exacte, participants), même si Kronos était fermé.</summary>
    public bool UseCallHistory { get; set; } = true;

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(ClientId);

    public IReadOnlyList<string> Scopes
    {
        get
        {
            var scopes = new List<string> { "User.Read" };
            if (UsePresence) scopes.Add("Presence.Read");
            if (UseCalendar) scopes.Add("Calendars.Read");
            if (UseCallHistory) scopes.Add("Chat.Read");
            return scopes;
        }
    }
}