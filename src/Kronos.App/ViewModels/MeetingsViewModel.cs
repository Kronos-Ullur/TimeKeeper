using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed class MeetingRow(DetectedMeeting meeting)
{
    public DetectedMeeting Meeting { get; } = meeting;
    public string When => $"{Meeting.Start:ddd dd/MM HH:mm} – {Meeting.End:HH:mm}";
    public string Duration => DurationParser.Format(Meeting.Duration);

    /// <summary>Temps de reprise appliqué (réunion imputée) : « + 5 min de reprise ».</summary>
    public string Refocus => Meeting.Refocus is { } r && r > TimeSpan.Zero && IsAssigned ? $"+ {DurationParser.Format(r)} de reprise" : "";
    public string Title => Meeting.Title;
    public string Participants => string.IsNullOrWhiteSpace(Meeting.Participants) ? "" : $"Avec : {Meeting.Participants}";
    public bool IsNew => Meeting.Status == MeetingStatus.New;
    public bool IsAssigned => Meeting.Status == MeetingStatus.Assigned;
    public bool IsIgnored => Meeting.Status == MeetingStatus.Ignored;
    public string Status => Meeting.Status switch
    {
        MeetingStatus.Assigned => "Imputée",
        MeetingStatus.Ignored => "Ignorée",
        _ => "À imputer",
    };
}

public sealed partial class MeetingsViewModel : ObservableObject
{
    private readonly IMeetingRepository _store;
    private readonly MeetingService _meetings;
    private readonly IClock _clock;
    private readonly IDialogService _dialogs;

    public MeetingsViewModel(IMeetingRepository store, MeetingService meetings, WorkItemPickerViewModel picker, IClock clock,
        IUiDispatcher ui, IDialogService dialogs)
    {
        _store = store;
        _dialogs = dialogs;
        _meetings = meetings;
        _clock = clock;
        Picker = picker;
        meetings.MeetingsChanged += (_, _) => ui.Post(() => _ = LoadAsync());
    }

    public WorkItemPickerViewModel Picker { get; }
    public ObservableCollection<MeetingRow> Items { get; } = [];

    [ObservableProperty] private MeetingRow? _selected;
    [ObservableProperty] private bool _showAll;
    [ObservableProperty] private string _detectionStatus = "";
    [ObservableProperty] private string _detectionMode = "";
    [ObservableProperty] private bool _isDegraded = true;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private string _editTitle = "";
    [ObservableProperty] private string _editDuration = "";
    [ObservableProperty] private string _assignedTo = "";
    [ObservableProperty] private string _editRefocus = "";
    [ObservableProperty] private string _imputedPreview = "";

    partial void OnEditDurationChanged(string value) => UpdatePreview();
    partial void OnEditRefocusChanged(string value) => UpdatePreview();

    /// <summary>Total qui sera imputé : appel + temps de reprise.</summary>
    private void UpdatePreview() =>
        ImputedPreview = DurationParser.TryParse(EditDuration, out var call) && DurationParser.TryParse(EditRefocus, true, out var refocus)
            ? $"Temps imputé : {DurationParser.Format(MeetingService.ImputedDuration(call, refocus))}" +
              (refocus > TimeSpan.Zero ? $" (appel {DurationParser.Format(call)} + reprise {DurationParser.Format(refocus)})" : "")
            : "";

    partial void OnSelectedChanged(MeetingRow? value) => _ = LoadSelectionAsync(value);

    /// <summary>Charge la réunion sélectionnée dans le panneau de détail (et son ticket actuel si elle est imputée).</summary>
    private async Task LoadSelectionAsync(MeetingRow? row)
    {
        EditTitle = row?.Title ?? "";
        EditDuration = row is null ? "" : DurationParser.ToEditText(row.Meeting.Duration);
        EditRefocus = row is null ? "" : DurationParser.ToEditText(await _meetings.RefocusOfAsync(row.Meeting));
        AssignedTo = "";
        if (row is not { IsAssigned: true }) return;

        var entry = await _meetings.GetEntryAsync(row.Meeting);
        if (Selected != row) return; // sélection changée entre-temps
        if (entry is null)
        {
            AssignedTo = "La saisie de cette réunion a été supprimée : « Enregistrer » l'impute de nouveau.";
            return;
        }
        AssignedTo = $"Imputée : {DurationParser.Format(entry.Duration)} sur « {entry.WorkItemLabel} » ({new EntryRow(entry).Sync}).";
        await Picker.SelectAsync(entry.WorkItemKey);
    }

    /// <summary>Lit la durée saisie ; null (et message) si elle est invalide.</summary>
    private TimeSpan? ReadDuration()
    {
        if (DurationParser.TryParse(EditDuration, out var duration)) return duration;
        Message = "Durée invalide. Exemples : 1h30, 45m, 30s, 0:05:30";
        return null;
    }

    /// <summary>Lit le temps de reprise saisi (0 accepté) ; null (et message) s'il est invalide.</summary>
    private TimeSpan? ReadRefocus()
    {
        if (DurationParser.TryParse(EditRefocus, true, out var refocus)) return refocus;
        Message = "Temps de reprise invalide. Exemples : 5m, 0:05, 0 pour aucun";
        return null;
    }

    /// <summary>Applique titre et durée modifiés avant une imputation.</summary>
    private async Task<bool> ApplyEditsAsync(MeetingRow row)
    {
        if (row != Selected) return true; // bouton d'une autre ligne : valeurs détectées
        if (ReadDuration() is not { } duration || ReadRefocus() is not { } refocus) return false;
        if (duration != row.Meeting.Duration || EditTitle.Trim() != row.Title || refocus != row.Meeting.Refocus)
            await _meetings.UpdateAsync(row.Meeting, EditTitle, duration, refocus);
        return true;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Selected is not { } row || ReadDuration() is not { } duration || ReadRefocus() is not { } refocus) return;
        try
        {
            if (row.IsAssigned)
            {
                if (Picker.Selected is null && (await _meetings.GetEntryAsync(row.Meeting))?.WorkItemKey is not null
                    && !_dialogs.Confirm("Aucun ticket n'est sélectionné à droite : la réunion sera enregistrée sans ticket. Continuer ?"))
                    return;
                var entry = await _meetings.ReassignAsync(row.Meeting, Picker.Selected, EditTitle, duration, refocus);
                Message = $"Imputation modifiée : {DurationParser.Format(entry.Duration)} sur {entry.WorkItemLabel}" +
                          (entry.Sent is not null ? " — la correction sera envoyée à l'outil." : ".");
            }
            else
            {
                await _meetings.UpdateAsync(row.Meeting, EditTitle, duration, refocus);
                Message = "Réunion modifiée.";
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Message = ex.Message;
        }
    }

    [RelayCommand]
    private async Task UnassignAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        var entry = await _meetings.GetEntryAsync(row.Meeting);
        var warning = entry?.Sent is not null ? "\n\nLe temps sera aussi retiré de l'outil source." : "";
        if (!_dialogs.Confirm($"Annuler l'imputation de « {row.Title} » ?{warning}")) return;
        await _meetings.UnassignAsync(row.Meeting);
        Message = "Imputation annulée : la réunion est de nouveau à imputer.";
    }

    [RelayCommand]
    private async Task RestoreAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        await _meetings.RestoreAsync(row.Meeting);
        Message = "Réunion remise à imputer.";
    }

    partial void OnShowAllChanged(bool value) => _ = LoadAsync();

    public async Task LoadAsync()
    {
        var today = DateOnly.FromDateTime(_clock.Now);
        var list = await _store.GetMeetingsAsync(today.AddDays(-30), today);
        PendingCount = list.Count(m => m.Status == MeetingStatus.New);
        var selectedId = Selected?.Meeting.Id;
        Items.Clear();
        foreach (var m in list.Where(m => ShowAll || m.Status == MeetingStatus.New)) Items.Add(new MeetingRow(m));
        Selected = Items.FirstOrDefault(i => i.Meeting.Id == selectedId) ?? Items.FirstOrDefault(i => i.IsNew);
    }

    [RelayCommand]
    private async Task AssignAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        if (Picker.Selected is null)
        {
            Message = "Sélectionnez d'abord un ticket à droite (ou créez-en un).";
            return;
        }
        if (!await ApplyEditsAsync(row)) return;
        await _meetings.AssignAsync(row.Meeting, Picker.Selected);
        Message = $"{row.Duration} imputées sur {Picker.Selected.Display}.";
    }

    [RelayCommand]
    private async Task AssignWithoutTicketAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null || !await ApplyEditsAsync(row)) return;
        await _meetings.AssignAsync(row.Meeting, null);
        Message = $"{row.Duration} enregistrées sans ticket.";
    }

    [RelayCommand]
    private async Task CreateTicketAndAssignAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null || Picker.SelectedTarget is null || !await ApplyEditsAsync(row)) return;
        var description = $"Réunion du {row.When}" +
                          (string.IsNullOrWhiteSpace(row.Meeting.Participants) ? "" : $"\nParticipants : {row.Meeting.Participants}");
        var item = await Picker.CreateAsync(Picker.SelectedTarget.Id, row.Title, description);
        if (item is null) return;
        Picker.Selected = item;
        await _meetings.AssignAsync(row.Meeting, item);
        Message = $"Ticket {item.DisplayId} créé et {row.Duration} imputées." + (item.Notice is null ? "" : $"\n{item.Notice}");
    }

    [RelayCommand]
    private async Task IgnoreAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        await _meetings.IgnoreAsync(row.Meeting);
    }
}
