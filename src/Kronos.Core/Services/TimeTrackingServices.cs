using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.Core.Services;

public sealed class TimeEntryService(ITimeEntryRepository store, IWorkItemRepository workItems, IClock clock)
{
    public event EventHandler? EntriesChanged;

    public async Task<TimeEntry> AddAsync(TimeEntry entry, WorkItem? workItem)
    {
        if (entry.Duration <= TimeSpan.Zero) throw new ArgumentException("La durée doit être positive.", nameof(entry));

        if (workItem is not null)
        {
            entry.WorkItemKey = workItem.Key;
            entry.WorkItemLabel = workItem.Display;
            entry.Project = workItem.Project;
            entry.ConnectorId = workItem.ConnectorId;
            workItem.LastUsed = clock.Now;
            await workItems.SaveWorkItemsAsync([workItem]);
        }

        entry.SyncStatus = entry.BelongsRemote ? SyncStatus.Pending : SyncStatus.LocalOnly;
        entry.UpdatedAt = clock.Now;
        await store.SaveEntryAsync(entry);
        await LogAsync(entry.Id, EntryChangeKind.Created,
            $"Saisie de {DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy} sur « {entry.WorkItemLabel} » ({SourceName(entry.Source)}).");
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    /// <summary>
    /// Enregistre une saisie modifiée et l'historise. Si elle avait déjà été envoyée, la correction est mise en
    /// attente : la synchronisation la répercutera dans l'outil distant.
    /// </summary>
    /// <param name="reason">Motif ajouté en tête de la ligne d'historique (ex. répartition automatique).</param>
    public async Task UpdateAsync(TimeEntry entry, string? reason = null)
    {
        var existing = await store.GetEntryAsync(entry.Id)
            ?? throw new InvalidOperationException("Saisie introuvable.");
        if (existing.IsDeleted) throw new InvalidOperationException("Cette saisie a été supprimée.");

        var changes = DescribeChanges(existing, entry);
        if (changes.Count == 0) return;

        ApplySyncStatus(entry);
        entry.UpdatedAt = clock.Now;
        await store.SaveEntryAsync(entry);
        await LogAsync(entry.Id, EntryChangeKind.Modified, (reason is null ? "" : reason + " · ") + string.Join(" · ", changes));
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Corrige une saisie : durée, date, commentaire et ticket. Changer de ticket met à jour le libellé, le projet et
    /// l'outil cible ; une saisie sans ticket prend le commentaire comme libellé.
    /// </summary>
    public async Task<TimeEntry> ModifyAsync(Guid id, DateOnly date, TimeSpan duration, string comment, WorkItem? workItem)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentException("La durée doit être positive.", nameof(duration));
        comment = comment.Trim();
        if (workItem is null && comment.Length == 0)
            throw new ArgumentException("Choisissez un ticket ou décrivez l'activité.", nameof(comment));

        var entry = await store.GetEntryAsync(id) ?? throw new InvalidOperationException("Saisie introuvable.");
        if (entry.Start is { } start && entry.Date != date) entry.Start = date.ToDateTime(TimeOnly.FromDateTime(start));
        entry.Date = date;
        entry.Duration = duration;
        entry.Comment = comment;

        if (workItem is null)
        {
            entry.WorkItemKey = null;
            entry.WorkItemLabel = comment;
            entry.Project = "Sans projet";
            entry.ConnectorId = ConnectorConfig.LocalId;
        }
        else if (workItem.Key != entry.WorkItemKey)
        {
            entry.WorkItemKey = workItem.Key;
            entry.WorkItemLabel = workItem.Display;
            entry.Project = workItem.Project;
            entry.ConnectorId = workItem.ConnectorId;
            workItem.LastUsed = clock.Now;
            await workItems.SaveWorkItemsAsync([workItem]);
        }

        await UpdateAsync(entry);
        return entry;
    }

    /// <summary>
    /// Supprime une saisie. Si du temps a été envoyé, elle est masquée et reste en attente jusqu'à son retrait
    /// de l'outil distant ; sinon elle est effacée tout de suite. L'historique est conservé dans les deux cas.
    /// </summary>
    public async Task DeleteAsync(Guid id)
    {
        var entry = await store.GetEntryAsync(id);
        if (entry is null || entry.IsDeleted) return;

        if (entry.Sent is null)
        {
            await store.DeleteEntryAsync(id);
        }
        else
        {
            entry.IsDeleted = true;
            entry.SyncStatus = SyncStatus.Pending;
            entry.SyncError = null;
            entry.UpdatedAt = clock.Now;
            await store.SaveEntryAsync(entry);
        }
        await LogAsync(id, EntryChangeKind.Deleted,
            $"Suppression de {DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy} sur « {entry.WorkItemLabel} »" +
            (entry.Sent is null ? "." : " : retrait de l'outil distant en attente."));
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RetryAsync(Guid id)
    {
        var entry = await store.GetEntryAsync(id);
        if (entry is null || entry.SyncStatus != SyncStatus.Failed) return;
        entry.SyncStatus = SyncStatus.Pending;
        entry.SyncError = null;
        await store.SaveEntryAsync(entry);
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<IReadOnlyList<EntryChange>> GetHistoryAsync(Guid id) => store.GetEntryChangesAsync(id);

    /// <summary>Saisie visible (null si elle n'existe pas ou est en cours de suppression).</summary>
    public async Task<TimeEntry?> GetAsync(Guid id) => await store.GetEntryAsync(id) is { IsDeleted: false } e ? e : null;

    private static void ApplySyncStatus(TimeEntry entry)
    {
        entry.SyncError = null;
        entry.SyncStatus = !entry.MatchesSent ? SyncStatus.Pending
            : entry.Sent is null ? SyncStatus.LocalOnly
            : SyncStatus.Synced;
    }

    private Task LogAsync(Guid entryId, EntryChangeKind kind, string description) =>
        store.AddEntryChangeAsync(new EntryChange { EntryId = entryId, At = clock.Now, Kind = kind, Description = description });

    internal static List<string> DescribeChanges(TimeEntry before, TimeEntry after)
    {
        var changes = new List<string>();
        if (before.Duration != after.Duration)
            changes.Add($"Durée : {DurationParser.Format(before.Duration)} → {DurationParser.Format(after.Duration)}");
        if (before.Date != after.Date)
            changes.Add($"Date : {before.Date:dd/MM/yyyy} → {after.Date:dd/MM/yyyy}");
        if (before.WorkItemKey != after.WorkItemKey || before.WorkItemLabel != after.WorkItemLabel)
            changes.Add($"Ticket : « {before.WorkItemLabel} » → « {after.WorkItemLabel} »");
        if (before.Comment != after.Comment)
            changes.Add($"Commentaire : « {before.Comment} » → « {after.Comment} »");
        return changes;
    }

    private static string SourceName(EntrySource source) => source switch
    {
        EntrySource.Timer => "chronomètre",
        EntrySource.Meeting => "réunion",
        EntrySource.Ai => "agent d'IA",
        _ => "saisie manuelle",
    };
}

/// <summary>Chronomètre persistant : survit à un redémarrage de l'application.</summary>
public sealed class TimerService(IRuntimeStateStore state, IWorkItemRepository workItems, TimeEntryService entries, IClock clock)
{
    public static readonly TimeSpan MinimumDuration = TimeSpan.FromMinutes(1);

    public RunningTimer? Current { get; private set; }
    public event EventHandler? StateChanged;

    public bool IsRunning => Current is not null;
    public TimeSpan Elapsed => Current is null ? TimeSpan.Zero : clock.Now - Current.StartedAt;

    public async Task LoadAsync()
    {
        Current = await state.GetRunningTimerAsync();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<TimeEntry?> StartAsync(WorkItem? workItem, string comment)
    {
        var stopped = await StopAsync();
        Current = new RunningTimer
        {
            WorkItemKey = workItem?.Key,
            Label = workItem?.Display ?? (string.IsNullOrWhiteSpace(comment) ? "Activité sans ticket" : comment),
            Project = workItem?.Project ?? "",
            ConnectorId = workItem?.ConnectorId ?? ConnectorConfig.LocalId,
            Comment = comment,
            StartedAt = clock.Now,
        };
        await PersistAsync();
        return stopped;
    }

    /// <summary>Arrête le chronomètre et crée la saisie (si au moins une minute).</summary>
    public async Task<TimeEntry?> StopAsync(DateTime? endedAt = null)
    {
        if (Current is null) return null;
        var timer = Current;
        Current = null;
        await PersistAsync();

        var end = endedAt ?? clock.Now;
        var duration = TimeSpan.FromMinutes(Math.Round((end - timer.StartedAt).TotalMinutes));
        if (duration < MinimumDuration) return null;

        var workItem = timer.WorkItemKey is null ? null : await workItems.GetWorkItemAsync(timer.WorkItemKey);
        var entry = new TimeEntry
        {
            Date = DateOnly.FromDateTime(timer.StartedAt),
            Start = timer.StartedAt,
            Duration = duration,
            Comment = timer.Comment,
            Source = EntrySource.Timer,
            WorkItemLabel = timer.Label,
        };
        return await entries.AddAsync(entry, workItem);
    }

    private async Task PersistAsync()
    {
        await state.SetRunningTimerAsync(Current);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class WorkItemService(IWorkItemRepository store, IConnectorRepository connectors, IConnectorFactory factory, IClock clock)
{
    /// <summary>Recherche dans le cache local, puis (si en ligne) dans les outils configurés.</summary>
    public Task<WorkItem?> GetAsync(string key) => store.GetWorkItemAsync(key);

    public async Task<IReadOnlyList<WorkItem>> SearchAsync(string? text, bool includeRemote, CancellationToken ct)
    {
        var local = (await store.SearchWorkItemsAsync(text)).ToList();
        if (!includeRemote || string.IsNullOrWhiteSpace(text) || text.Trim().Length < 2) return local;

        foreach (var config in (await connectors.GetConnectorsAsync()).Where(c => c.Enabled))
        {
            try
            {
                var remote = await factory.Create(config).SearchAsync(text.Trim(), ct);
                var items = remote.Select(r => ToWorkItem(config.Id, r)).ToList();
                await store.SaveWorkItemsAsync(items);
                local.AddRange(items.Where(i => local.All(l => l.Key != i.Key)));
            }
            catch (Exception ex) when (ex is ConnectorUnavailableException or ConnectorException)
            {
                // Hors ligne ou outil indisponible : on se contente du cache.
            }
        }
        return local;
    }

    public async Task<WorkItem> CreateAsync(Guid connectorId, string title, string? description, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Le titre est obligatoire.", nameof(title));

        WorkItem item;
        if (connectorId == ConnectorConfig.LocalId)
        {
            var number = await store.NextLocalWorkItemNumberAsync();
            item = new WorkItem
            {
                ConnectorId = ConnectorConfig.LocalId,
                ExternalId = $"LOC-{number}",
                Title = title.Trim(),
                Project = "Local",
                Status = "Ouvert",
            };
        }
        else
        {
            var config = (await connectors.GetConnectorsAsync()).FirstOrDefault(c => c.Id == connectorId)
                ?? throw new InvalidOperationException("Connecteur introuvable.");
            var remote = await factory.Create(config).CreateWorkItemAsync(title.Trim(), description, ct);
            item = ToWorkItem(config.Id, remote);
        }

        item.LastUsed = clock.Now;
        await store.SaveWorkItemsAsync([item]);
        return item;
    }

    public static WorkItem ToWorkItem(Guid connectorId, RemoteWorkItem r) => new()
    {
        ConnectorId = connectorId,
        ExternalId = r.ExternalId,
        Title = r.Title,
        Project = r.Project,
        Status = r.Status,
        Url = r.Url,
        Reference = r.Reference,
        Notice = r.Notice,
    };
}

public sealed record SyncResult(int Synced, int Failed, int StillPending, bool Offline);

/// <summary>Envoie les saisies en attente vers les outils source ; tolère l'absence de réseau.</summary>
public sealed class SyncService(
    ITimeEntryRepository store, IWorkItemRepository workItems, IConnectorRepository connectorStore, IConnectorFactory factory, IClock clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsOffline { get; private set; }
    public DateTime? LastSync { get; private set; }
    public event EventHandler? StatusChanged;

    /// <summary>
    /// Aligne l'outil distant sur les saisies en attente : premier envoi, correction (même ticket), déplacement
    /// (retrait de l'ancien ticket puis envoi sur le nouveau) ou retrait d'une saisie supprimée.
    /// </summary>
    public async Task<SyncResult> SyncPendingAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return new SyncResult(0, 0, 0, IsOffline);
        try
        {
            var pending = await store.GetEntriesBySyncStatusAsync(SyncStatus.Pending);
            var configs = (await connectorStore.GetConnectorsAsync()).ToDictionary(c => c.Id);
            var connectors = new Dictionary<Guid, IProjectConnector>();
            var offlineConnectors = new HashSet<Guid>();
            int synced = 0, failed = 0;

            IProjectConnector? Connector(Guid id)
            {
                if (offlineConnectors.Contains(id) || !configs.TryGetValue(id, out var config) || !config.Enabled) return null;
                if (!connectors.TryGetValue(id, out var c)) connectors[id] = c = factory.Create(config);
                return c;
            }

            foreach (var entry in pending.OrderBy(e => e.Date))
            {
                var (outcome, unreachable) = await ReconcileAsync(entry, Connector, ct);
                if (outcome == Outcome.Done) synced++;
                else if (outcome == Outcome.Failed) failed++;
                if (unreachable is { } id) offlineConnectors.Add(id); // inutile d'insister sur ce connecteur
            }

            IsOffline = offlineConnectors.Count > 0;
            LastSync = clock.Now;
            StatusChanged?.Invoke(this, EventArgs.Empty);
            var remaining = (await store.GetEntriesBySyncStatusAsync(SyncStatus.Pending)).Count;
            return new SyncResult(synced, failed, remaining, IsOffline);
        }
        finally
        {
            _gate.Release();
        }
    }

    private enum Outcome { Done, Skipped, Failed }

    private async Task<(Outcome, Guid? Unreachable)> ReconcileAsync(
        TimeEntry entry, Func<Guid, IProjectConnector?> connector, CancellationToken ct)
    {
        var target = entry.ConnectorId;
        try
        {
            // 1. Retirer le temps de l'ancien ticket (saisie supprimée, déplacée ou devenue locale).
            if (entry.Sent is { } old && (!entry.BelongsRemote || !old.SameTicket(entry)))
            {
                target = old.ConnectorId;
                var c = connector(target);
                if (c is null) return (Outcome.Skipped, null);
                await c.DeleteTimeAsync(old, ct);
                entry.Sent = null;
                entry.RemoteId = null;
                await LogAsync(entry, EntryChangeKind.RemoteDeleted,
                    $"Retiré de {old.ExternalId} : {DurationParser.Format(old.Duration)} du {old.Date:dd/MM/yyyy}.");
                await SaveAsync(entry);
            }

            if (entry.IsDeleted)
            {
                await store.DeleteEntryAsync(entry.Id);
                return (Outcome.Done, null);
            }

            // 2. Envoyer ou corriger sur le ticket actuel.
            if (entry.BelongsRemote && !entry.MatchesSent)
            {
                target = entry.ConnectorId;
                var c = connector(target);
                if (c is null) return (Outcome.Skipped, null);
                if (entry.Sent is { } current)
                {
                    var remoteId = await c.UpdateTimeAsync(current, entry, ct);
                    await LogAsync(entry, EntryChangeKind.RemoteUpdated,
                        $"Corrigé dans {entry.ExternalId} : {Describe(current)} → {DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy}.");
                    entry.Sent = SentTime.Of(entry, remoteId);
                }
                else
                {
                    var remoteId = await c.LogTimeAsync(entry.ExternalId!, entry, ct);
                    entry.Sent = SentTime.Of(entry, remoteId);
                    await LogAsync(entry, EntryChangeKind.Sent,
                        $"Envoyé à {entry.ExternalId} : {DurationParser.Format(entry.Duration)} le {entry.Date:dd/MM/yyyy} (réf. {remoteId}).");
                }
                entry.RemoteId = entry.Sent.RemoteId;
            }

            entry.SyncStatus = entry.Sent is null ? SyncStatus.LocalOnly : SyncStatus.Synced;
            entry.SyncError = null;
            await SaveAsync(entry);
            return (Outcome.Done, null);
        }
        catch (ConnectorUnavailableException)
        {
            return (Outcome.Skipped, target); // réessayé à la prochaine synchronisation
        }
        catch (ConnectorException ex)
        {
            await LogAsync(entry, EntryChangeKind.SyncFailed, ex.Message);
            // Une suppression reste en attente (elle est masquée : un échec ne serait plus visible).
            if (!entry.IsDeleted) entry.SyncStatus = SyncStatus.Failed;
            entry.SyncError = ex.Message;
            await SaveAsync(entry);
            return (Outcome.Failed, null);
        }
    }

    private static string Describe(SentTime s) => $"{DurationParser.Format(s.Duration)} le {s.Date:dd/MM/yyyy}";

    private Task SaveAsync(TimeEntry entry)
    {
        entry.UpdatedAt = clock.Now;
        return store.SaveEntryAsync(entry);
    }

    private Task LogAsync(TimeEntry entry, EntryChangeKind kind, string description) =>
        store.AddEntryChangeAsync(new EntryChange { EntryId = entry.Id, At = clock.Now, Kind = kind, Description = description });

    /// <summary>Met à jour le cache local des tickets assignés (utilisé hors ligne).</summary>
    public async Task<int> RefreshWorkItemsAsync(CancellationToken ct)
    {
        int count = 0;
        foreach (var config in (await connectorStore.GetConnectorsAsync()).Where(c => c.Enabled))
        {
            try
            {
                var connector = factory.Create(config);
                var items = (await connector.FetchAssignedAsync(ct)).Select(i => WorkItemService.ToWorkItem(config.Id, i)).ToList();
                await workItems.SaveWorkItemsAsync(items);
                if (connector.OffersOnlyAssigned)
                    await workItems.RetainWorkItemsAsync(config.Id, items.Select(i => i.Key).ToList());
                count += items.Count;
            }
            catch (ConnectorUnavailableException)
            {
                IsOffline = true;
            }
            catch (ConnectorException)
            {
                // Configuration invalide : signalé lors du test de connexion.
            }
        }
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return count;
    }
}
