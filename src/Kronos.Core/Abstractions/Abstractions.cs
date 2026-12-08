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

// ---------------------------------------------------------------------------
// Persistance : une interface par agrégat (ségrégation des interfaces).
// Le stockage local est la source de vérité et fonctionne hors ligne.
// ---------------------------------------------------------------------------

public interface ITimeEntryRepository
{
    Task<IReadOnlyList<TimeEntry>> GetEntriesAsync(DateOnly from, DateOnly to);
    Task<IReadOnlyList<TimeEntry>> GetEntriesBySyncStatusAsync(SyncStatus status);
    Task<TimeEntry?> GetEntryAsync(Guid id);
    Task SaveEntryAsync(TimeEntry entry);
    Task DeleteEntryAsync(Guid id);

    /// <summary>Historique des modifications : jamais effacé, même quand la saisie l'est.</summary>
    Task AddEntryChangeAsync(EntryChange change);
    Task<IReadOnlyList<EntryChange>> GetEntryChangesAsync(Guid entryId);
}

public interface IWorkItemRepository
{
    Task<IReadOnlyList<WorkItem>> SearchWorkItemsAsync(string? text, int limit = 30);
    Task<WorkItem?> GetWorkItemAsync(string key);
    Task SaveWorkItemsAsync(IEnumerable<WorkItem> items);

    /// <summary>
    /// Ne propose plus, pour ce connecteur, que les tickets listés. Les autres restent en cache (saisies existantes)
    /// mais disparaissent de la recherche.
    /// </summary>
    Task RetainWorkItemsAsync(Guid connectorId, IReadOnlyCollection<string> keys);
    Task<int> NextLocalWorkItemNumberAsync();
}

public interface IConnectorRepository
{
    Task<IReadOnlyList<ConnectorConfig>> GetConnectorsAsync();
    Task SaveConnectorAsync(ConnectorConfig connector);
    Task DeleteConnectorAsync(Guid id);
}

public interface IMeetingRepository
{
    Task<IReadOnlyList<DetectedMeeting>> GetMeetingsAsync(DateOnly from, DateOnly to);
    Task SaveMeetingAsync(DetectedMeeting meeting);
}

public interface IAiSessionRepository
{
    /// <summary>Sessions dont le début tombe dans la période (bornes incluses).</summary>
    Task<IReadOnlyList<AiSession>> GetAiSessionsAsync(DateOnly from, DateOnly to);
    Task SaveAiSessionAsync(AiSession session);
}

/// <summary>Plan de charge : charges prévues par projet et par jour.</summary>
public interface IWorkloadRepository
{
    /// <summary>Charges prévues du <paramref name="from"/> au <paramref name="to"/> (inclus).</summary>
    Task<IReadOnlyList<PlannedLoad>> GetPlannedLoadsAsync(DateOnly from, DateOnly to);
    Task SavePlannedLoadAsync(PlannedLoad load);
    Task DeletePlannedLoadAsync(Guid id);
}

/// <summary>Historique local d'un agent d'IA, lu de façon incrémentale.</summary>
public interface IAiActivitySource
{
    string Tool { get; }

    /// <summary>Échanges postérieurs à la dernière lecture validée (et au plus tôt <paramref name="since"/>).</summary>
    Task<AiActivityBatch> ReadNewAsync(AiTrackingSettings settings, DateTime since, CancellationToken ct);

    /// <summary>Valide la lecture une fois les échanges enregistrés : ils ne seront plus relus.</summary>
    void Commit();
}

/// <summary>Préférences de l'utilisateur (modifiées uniquement depuis les écrans de paramétrage).</summary>
public interface ISettingsStore
{
    Task<KronosSettings> GetSettingsAsync();
    Task SaveSettingsAsync(KronosSettings settings);
}

/// <summary>État d'exécution, distinct des préférences : chaque valeur s'écrit indépendamment.</summary>
public interface IRuntimeStateStore
{
    Task<RunningTimer?> GetRunningTimerAsync();
    Task SetRunningTimerAsync(RunningTimer? timer);
    Task<DateTime?> GetLastCallSyncAsync();
    Task SetLastCallSyncAsync(DateTime value);

    /// <summary>Dernier jour traité par la répartition de fin de journée.</summary>
    Task<DateOnly?> GetLastBalancedDayAsync();
    Task SetLastBalancedDayAsync(DateOnly day);
}

public interface IAlertLog
{
    Task<bool> WasAlertSentAsync(Guid ruleId, DateOnly date);
    Task MarkAlertSentAsync(Guid ruleId, DateOnly date);
}

// ---------------------------------------------------------------------------
// Outils de gestion de projet : adaptateurs + descripteurs (registre ouvert à l'extension).
// ---------------------------------------------------------------------------

/// <param name="Notice">Avertissement non bloquant à la création (ex. ticket créé mais pas ajouté au sprint).</param>
public sealed record RemoteWorkItem(string ExternalId, string Title, string Project, string Status, string Url, string? Reference = null,
    string? Notice = null);

/// <summary>Adaptateur vers un outil de gestion de projet (Jira, Azure DevOps, Kantree, Zoho…).</summary>
public interface IProjectConnector
{
    /// <summary>Vérifie l'accès et renvoie un résumé lisible (ex. nombre de tickets, portails disponibles).</summary>
    Task<string> TestConnectionAsync(CancellationToken ct);

    Task<IReadOnlyList<RemoteWorkItem>> FetchAssignedAsync(CancellationToken ct);

    /// <summary>
    /// true : <see cref="FetchAssignedAsync"/> est la liste complète des tickets à proposer ; les tickets en cache qui
    /// n'y figurent plus (clos, réaffectés) cessent d'être proposés.
    /// </summary>
    bool OffersOnlyAssigned => false;
    Task<IReadOnlyList<RemoteWorkItem>> SearchAsync(string text, CancellationToken ct);

    /// <summary>Envoie le temps et renvoie l'identifiant distant de la saisie.</summary>
    Task<string> LogTimeAsync(string externalId, TimeEntry entry, CancellationToken ct);

    /// <summary>Corrige un temps déjà envoyé sur le même ticket et renvoie le (nouvel) identifiant distant.</summary>
    Task<string> UpdateTimeAsync(SentTime sent, TimeEntry entry, CancellationToken ct);

    /// <summary>Retire un temps déjà envoyé. Un temps déjà absent de l'outil n'est pas une erreur.</summary>
    Task DeleteTimeAsync(SentTime sent, CancellationToken ct);

    Task<RemoteWorkItem> CreateWorkItemAsync(string title, string? description, CancellationToken ct);
}

public interface IConnectorFactory
{
    IProjectConnector Create(ConnectorConfig config);
}

public enum ConnectorFieldKind
{
    Text,
    /// <summary>Masqué à la saisie, chiffré au repos.</summary>
    Secret,
    /// <summary>Valeur parmi <see cref="ConnectorField.Choices"/>.</summary>
    Choice,
    /// <summary>Utilisée une seule fois lors de l'enregistrement (ex. code OAuth), jamais stockée.</summary>
    Transient,
}

/// <summary>
/// Champ de configuration d'un connecteur. <see cref="Key"/> désigne une propriété standard de
/// <see cref="ConnectorConfig"/> (voir <see cref="ConnectorConfig.GetValue"/>) ou une option propre au connecteur.
/// </summary>
public sealed record ConnectorField(
    string Key,
    string Label,
    ConnectorFieldKind Kind = ConnectorFieldKind.Text,
    bool Required = false,
    string DefaultValue = "",
    string? Hint = null,
    IReadOnlyList<string>? Choices = null);

/// <summary>
/// Décrit un type d'outil : libellés, champs de configuration, validation, préparation et création du connecteur.
/// Ajouter un outil = ajouter un descripteur ; ni le cœur ni l'interface n'ont à changer.
/// </summary>
public interface IConnectorDescriptor
{
    string Type { get; }
    string DisplayName { get; }
    string Help { get; }
    IReadOnlyList<ConnectorField> Fields { get; }

    /// <summary>Message d'erreur, ou null si la configuration est complète.</summary>
    string? Validate(ConnectorConfig config);

    /// <summary>
    /// Appelé avant test / enregistrement avec les valeurs « transitoires » saisies (ex. échange d'un code OAuth
    /// contre un jeton durable stocké dans les options).
    /// </summary>
    Task PrepareAsync(ConnectorConfig config, IReadOnlyDictionary<string, string> transientValues, CancellationToken ct);

    /// <summary>État complémentaire à afficher (ex. « jeton enregistré »), ou null.</summary>
    string? Status(ConnectorConfig config);

    IProjectConnector Create(ConnectorConfig config);
}

public interface IConnectorRegistry : IConnectorFactory
{
    IReadOnlyList<IConnectorDescriptor> Descriptors { get; }
    IConnectorDescriptor? Find(string type);
}

/// <summary>Erreur transitoire (réseau absent, timeout, 5xx) : la saisie reste en attente et sera réessayée.</summary>
public class ConnectorUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Erreur définitive (authentification, ticket inexistant…) : la saisie passe en échec.</summary>
public class ConnectorException(string message, Exception? inner = null) : Exception(message, inner);

// ---------------------------------------------------------------------------
// Réunions / appels
// ---------------------------------------------------------------------------

/// <summary>Instantané de l'état d'appel Teams.</summary>
public sealed record CallSnapshot(bool InCall, DateTime? StartedAt, string? Title);

public interface IMeetingDetector
{
    Task<CallSnapshot> ProbeAsync(CancellationToken ct);
}

/// <summary>Indique quelle source de détection est réellement utilisée (principale ou mode dégradé).</summary>
public interface IDetectionModeProvider
{
    bool UsingPrimarySource { get; }
    string Mode { get; }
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

// ---------------------------------------------------------------------------
// Microsoft 365
// ---------------------------------------------------------------------------

public sealed record FeatureCheck(string Feature, bool Ok, string Message);

/// <summary>Session Microsoft 365 (connexion, état, vérification des permissions), indépendante de la technologie.</summary>
public interface IMicrosoft365Session
{
    bool IsConfigured { get; }
    bool IsSignedIn { get; }
    string? AccountName { get; }
    event EventHandler? StateChanged;

    Task ConfigureAsync(GraphSettings settings);
    Task<string> SignInAsync(CancellationToken ct);
    Task SignOutAsync();
    Task<IReadOnlyList<FeatureCheck>> CheckFeaturesAsync(CancellationToken ct);
}

public class Microsoft365Exception(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Session absente ou expirée : l'utilisateur doit se reconnecter.</summary>
public class Microsoft365AuthRequiredException(string message, Exception? inner = null) : Microsoft365Exception(message, inner);

// ---------------------------------------------------------------------------
// Notifications
// ---------------------------------------------------------------------------

public enum NotificationTarget
{
    Today,
    History,
    Meetings,
    AiSessions,
}

public interface INotifier
{
    void Notify(string title, string message, NotificationTarget target = NotificationTarget.Today);
}
