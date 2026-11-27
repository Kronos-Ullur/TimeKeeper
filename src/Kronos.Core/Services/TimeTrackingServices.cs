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

        entry.SyncStatus = RequiresSync(entry) ? SyncStatus.Pending : SyncStatus.LocalOnly;
        entry.UpdatedAt = clock.Now;
        await store.SaveEntryAsync(entry);
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    public async Task UpdateAsync(TimeEntry entry)
    {
        var existing = await store.GetEntryAsync(entry.Id)
            ?? throw new InvalidOperationException("Saisie introuvable.");
        if (existing.SyncStatus == SyncStatus.Synced &&
            (existing.Duration != entry.Duration || existing.WorkItemKey != entry.WorkItemKey || existing.Date != entry.Date))
        {
            throw new InvalidOperationException(
                "Cette saisie est déjà envoyée à l'outil source : corrigez-la directement dans l'outil.");
        }

        if (existing.SyncStatus != SyncStatus.Synced)
        {
            entry.SyncStatus = RequiresSync(entry) ? SyncStatus.Pending : SyncStatus.LocalOnly;
            entry.SyncError = null;
        }
        entry.UpdatedAt = clock.Now;
        await store.SaveEntryAsync(entry);
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteAsync(Guid id)
    {
        await store.DeleteEntryAsync(id);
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

    private static bool RequiresSync(TimeEntry entry) =>
        entry.WorkItemKey is not null && entry.ConnectorId != ConnectorConfig.LocalId;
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

    public async Task<SyncResult> SyncPendingAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return new SyncResult(0, 0, 0, IsOffline);
        try
        {
            var pending = await store.GetEntriesBySyncStatusAsync(SyncStatus.Pending);
            var connectors = (await connectorStore.GetConnectorsAsync()).ToDictionary(c => c.Id);
            int synced = 0, failed = 0;
            bool offline = false;

            foreach (var group in pending.GroupBy(e => e.ConnectorId))
            {
                if (!connectors.TryGetValue(group.Key, out var config) || !config.Enabled) continue;
                var connector = factory.Create(config);

                foreach (var entry in group.OrderBy(e => e.Date))
                {
                    try
                    {
                        entry.RemoteId = await connector.LogTimeAsync(entry.ExternalId!, entry, ct);
                        entry.SyncStatus = SyncStatus.Synced;
                        entry.SyncError = null;
                        synced++;
                    }
                    catch (ConnectorUnavailableException)
                    {
                        offline = true;
                        break; // inutile d'insister sur ce connecteur
                    }
                    catch (ConnectorException ex)
                    {
                        entry.SyncStatus = SyncStatus.Failed;
                        entry.SyncError = ex.Message;
                        failed++;
                    }
                    entry.UpdatedAt = clock.Now;
                    await store.SaveEntryAsync(entry);
                }
            }

            IsOffline = offline;
            LastSync = clock.Now;
            StatusChanged?.Invoke(this, EventArgs.Empty);
            var remaining = (await store.GetEntriesBySyncStatusAsync(SyncStatus.Pending)).Count;
            return new SyncResult(synced, failed, remaining, offline);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Met à jour le cache local des tickets assignés (utilisé hors ligne).</summary>
    public async Task<int> RefreshWorkItemsAsync(CancellationToken ct)
    {
        int count = 0;
        foreach (var config in (await connectorStore.GetConnectorsAsync()).Where(c => c.Enabled))
        {
            try
            {
                var items = await factory.Create(config).FetchAssignedAsync(ct);
                await workItems.SaveWorkItemsAsync(items.Select(i => WorkItemService.ToWorkItem(config.Id, i)));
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
