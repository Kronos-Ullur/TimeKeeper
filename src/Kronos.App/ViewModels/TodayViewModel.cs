using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed class EntryRow(TimeEntry entry)
{
    public TimeEntry Entry { get; } = entry;
    public string Date => Entry.Date.ToString("ddd dd/MM");
    public string Start => Entry.Start?.ToString("HH:mm") ?? "";
    public string Label => Entry.WorkItemLabel;
    public string Project => Entry.Project;
    public string Duration => DurationParser.Format(Entry.Duration);
    public string Comment => Entry.Comment;
    public bool CanRetry => Entry.SyncStatus == SyncStatus.Failed;

    public string SourceIcon => Entry.Source switch
    {
        EntrySource.Meeting => "📞",
        EntrySource.Ai => "🤖",
        EntrySource.Timer => "⏱",
        _ => "✎",
    };

    private bool IsCorrection => Entry.SyncStatus == SyncStatus.Pending && Entry.Sent is not null;

    public string Sync => Entry.SyncStatus switch
    {
        SyncStatus.LocalOnly => "Local",
        SyncStatus.Pending when IsCorrection => "Correction en attente",
        SyncStatus.Pending => "En attente",
        SyncStatus.Synced => "Envoyé ✓",
        SyncStatus.Failed => "Échec",
        _ => "",
    };

    public string SyncTooltip => Entry.SyncError ?? Entry.SyncStatus switch
    {
        SyncStatus.LocalOnly => "Saisie conservée uniquement dans Kronos.",
        SyncStatus.Pending when IsCorrection =>
            $"Déjà envoyée ({DurationParser.Format(Entry.Sent!.Duration)} le {Entry.Sent.Date:dd/MM} sur {Entry.Sent.ExternalId}) : " +
            "la correction sera répercutée dès que l'outil sera joignable.",
        SyncStatus.Pending => "Sera envoyée dès que l'outil sera joignable.",
        SyncStatus.Synced => $"Envoyée (réf. {Entry.RemoteId}).",
        _ => "",
    };
}

public sealed class HistoryRow(EntryChange change)
{
    public string At => change.At.ToString("dd/MM/yyyy HH:mm");
    public string Description => change.Description;

    public string Kind => change.Kind switch
    {
        EntryChangeKind.Created => "Création",
        EntryChangeKind.Modified => "Modification",
        EntryChangeKind.Deleted => "Suppression",
        EntryChangeKind.Sent => "Envoi",
        EntryChangeKind.RemoteUpdated => "Correction envoyée",
        EntryChangeKind.RemoteDeleted => "Retrait distant",
        EntryChangeKind.SyncFailed => "Échec d'envoi",
        _ => "",
    };
}

public sealed partial class TodayViewModel : ObservableObject
{
    private readonly ITimeEntryRepository _store;
    private readonly TimeEntryService _entries;
    private readonly TimerService _timer;
    private readonly IClock _clock;
    private readonly IDialogService _dialogs;
    private (DateTime Locked, DateTime Unlocked)? _idle;

    public TodayViewModel(ITimeEntryRepository store, TimeEntryService entries, TimerService timer, WorkItemPickerViewModel picker,
        IClock clock, IUiDispatcher ui, IDialogService dialogs)
    {
        _store = store;
        _entries = entries;
        _timer = timer;
        _clock = clock;
        _dialogs = dialogs;
        Picker = picker;
        _day = clock.Now.Date;
        _manualDate = clock.Now.Date;
        timer.StateChanged += (_, _) => ui.Post(UpdateTimerState);
        entries.EntriesChanged += (_, _) => ui.Post(() => _ = LoadAsync());
    }

    public WorkItemPickerViewModel Picker { get; }
    public ObservableCollection<EntryRow> Entries { get; } = [];

    /// <summary>Historique de la saisie en cours de modification (le plus récent en premier).</summary>
    public ObservableCollection<HistoryRow> EditHistory { get; } = [];

    [ObservableProperty] private DateTime _day;
    [ObservableProperty] private string _dayTotal = "";
    [ObservableProperty] private string _comment = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _runningLabel = "";
    [ObservableProperty] private string _elapsed = "00:00:00";
    [ObservableProperty] private string _manualDuration = "";
    [ObservableProperty] private DateTime _manualDate;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _hasIdle;
    [ObservableProperty] private string _idleText = "";
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editingTitle = "";
    private TimeEntry? _editing;

    public string DayTitle => Day.Date == _clock.Now.Date ? "Aujourd'hui" : Day.ToString("dddd d MMMM");

    partial void OnDayChanged(DateTime value)
    {
        OnPropertyChanged(nameof(DayTitle));
        _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        var day = DateOnly.FromDateTime(Day);
        var list = await _store.GetEntriesAsync(day, day);
        Entries.Clear();
        foreach (var e in list.OrderBy(e => e.Start ?? e.UpdatedAt)) Entries.Add(new EntryRow(e));
        DayTotal = DurationParser.Format(ReportService.Sum(list));
        UpdateTimerState();
    }

    public void Tick()
    {
        if (_timer.IsRunning) Elapsed = _timer.Elapsed.ToString(@"hh\:mm\:ss");
    }

    private void UpdateTimerState()
    {
        IsRunning = _timer.IsRunning;
        RunningLabel = _timer.Current?.Label ?? "";
        Elapsed = _timer.Elapsed.ToString(@"hh\:mm\:ss");
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (Picker.Selected is null && string.IsNullOrWhiteSpace(Comment))
        {
            Message = "Choisissez un ticket ou décrivez l'activité.";
            return;
        }
        Message = "";
        var stopped = await _timer.StartAsync(Picker.Selected, Comment.Trim());
        if (stopped is not null) Message = $"{DurationParser.Format(stopped.Duration)} enregistrées sur {stopped.WorkItemLabel}.";
        Comment = "";
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        var entry = await _timer.StopAsync();
        Message = entry is null ? "Moins d'une minute : rien n'a été enregistré." : $"{DurationParser.Format(entry.Duration)} enregistrées.";
    }

    [RelayCommand]
    private async Task AddManualAsync()
    {
        if (!DurationParser.TryParse(ManualDuration, out var duration))
        {
            Message = "Durée invalide. Exemples : 1h30, 45m, 1.5, 2:15";
            return;
        }
        if (Picker.Selected is null && string.IsNullOrWhiteSpace(Comment))
        {
            Message = "Choisissez un ticket ou décrivez l'activité.";
            return;
        }
        await _entries.AddAsync(new TimeEntry
        {
            Date = DateOnly.FromDateTime(ManualDate),
            Duration = duration,
            Comment = Comment.Trim(),
            Source = EntrySource.Manual,
            WorkItemLabel = Picker.Selected is null ? Comment.Trim() : "",
            Project = Picker.Selected is null ? "Sans projet" : "",
        }, Picker.Selected);
        Message = $"{DurationParser.Format(duration)} ajoutées le {ManualDate:dd/MM}.";
        ManualDuration = "";
        Comment = "";
        Day = ManualDate;
    }

    [RelayCommand]
    private async Task DeleteAsync(EntryRow? row)
    {
        if (row is null) return;
        var warning = row.Entry.Sent is not null
            ? "\n\nCette saisie a déjà été envoyée : le temps sera aussi retiré de l'outil source."
            : "";
        if (!_dialogs.Confirm($"Supprimer {row.Duration} sur « {row.Label} » ?{warning}")) return;
        await _entries.DeleteAsync(row.Entry.Id);
        if (_editing?.Id == row.Entry.Id) EndEdit();
    }

    /// <summary>Charge une saisie dans le formulaire de gauche pour la corriger (durée, date, ticket, commentaire).</summary>
    [RelayCommand]
    private async Task EditAsync(EntryRow? row)
    {
        if (row is null) return;
        var e = row.Entry;
        _editing = e;
        IsEditing = true;
        EditingTitle = $"Modifier {row.Duration} du {e.Date:dd/MM} sur « {row.Label} »";
        ManualDuration = DurationParser.ToEditText(e.Duration);
        ManualDate = e.Date.ToDateTime(TimeOnly.MinValue);
        Comment = e.Comment;
        await Picker.SelectAsync(e.WorkItemKey);
        Message = e.Sent is not null
            ? "Déjà envoyée : la correction sera aussi faite dans l'outil source."
            : "";
        await LoadHistoryAsync(e.Id);
    }

    private async Task LoadHistoryAsync(Guid id)
    {
        EditHistory.Clear();
        foreach (var change in (await _entries.GetHistoryAsync(id)).Reverse())
            EditHistory.Add(new HistoryRow(change));
    }

    [RelayCommand]
    private async Task SaveEditAsync()
    {
        if (_editing is not { } entry) return;
        if (!DurationParser.TryParse(ManualDuration, out var duration))
        {
            Message = "Durée invalide. Exemples : 1h30, 45m, 1.5, 2:15";
            return;
        }
        try
        {
            var saved = await _entries.ModifyAsync(entry.Id, DateOnly.FromDateTime(ManualDate), duration, Comment, Picker.Selected);
            EndEdit();
            Message = $"Saisie modifiée : {DurationParser.Format(saved.Duration)} sur {saved.WorkItemLabel}.";
            Day = saved.Date.ToDateTime(TimeOnly.MinValue);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Message = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelEdit()
    {
        EndEdit();
        Message = "";
    }

    private void EndEdit()
    {
        _editing = null;
        IsEditing = false;
        EditingTitle = "";
        EditHistory.Clear();
        ManualDuration = "";
        ManualDate = Day;
        Comment = "";
        Picker.Selected = null;
    }

    [RelayCommand]
    private Task RetryAsync(EntryRow? row) => row is null ? Task.CompletedTask : _entries.RetryAsync(row.Entry.Id);

    [RelayCommand] private void PreviousDay() => Day = Day.AddDays(-1);
    [RelayCommand] private void NextDay() => Day = Day.AddDays(1);
    [RelayCommand] private void GoToday() => Day = _clock.Now.Date;

    /// <summary>Appelé après un déverrouillage de session alors que le chronomètre tournait.</summary>
    public void ReportIdle(DateTime locked, DateTime unlocked)
    {
        _idle = (locked, unlocked);
        IdleText = $"Session verrouillée de {locked:HH:mm} à {unlocked:HH:mm} alors que le chronomètre tournait sur « {RunningLabel} ».";
        HasIdle = true;
    }

    [RelayCommand]
    private async Task StopAtIdleAsync()
    {
        if (_idle is not { } idle) return;
        var entry = await _timer.StopAsync(idle.Locked);
        Message = entry is null ? "Chronomètre arrêté." : $"{DurationParser.Format(entry.Duration)} enregistrées (jusqu'à {idle.Locked:HH:mm}).";
        DismissIdle();
    }

    [RelayCommand]
    private void DismissIdle()
    {
        _idle = null;
        HasIdle = false;
    }
}
