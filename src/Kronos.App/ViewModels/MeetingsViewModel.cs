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
    public string Title => Meeting.Title;
    public string Participants => string.IsNullOrWhiteSpace(Meeting.Participants) ? "" : $"Avec : {Meeting.Participants}";
    public bool IsNew => Meeting.Status == MeetingStatus.New;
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

    public MeetingsViewModel(IMeetingRepository store, MeetingService meetings, WorkItemPickerViewModel picker, IClock clock, IUiDispatcher ui)
    {
        _store = store;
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

    partial void OnShowAllChanged(bool value) => _ = LoadAsync();

    public async Task LoadAsync()
    {
        var today = DateOnly.FromDateTime(_clock.Now);
        var list = await _store.GetMeetingsAsync(today.AddDays(-30), today);
        PendingCount = list.Count(m => m.Status == MeetingStatus.New);
        Items.Clear();
        foreach (var m in list.Where(m => ShowAll || m.Status == MeetingStatus.New)) Items.Add(new MeetingRow(m));
        Selected ??= Items.FirstOrDefault(i => i.IsNew);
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
        await _meetings.AssignAsync(row.Meeting, Picker.Selected);
        Message = $"{row.Duration} imputées sur {Picker.Selected.Display}.";
    }

    [RelayCommand]
    private async Task AssignWithoutTicketAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        await _meetings.AssignAsync(row.Meeting, null);
        Message = $"{row.Duration} enregistrées sans ticket.";
    }

    [RelayCommand]
    private async Task CreateTicketAndAssignAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null || Picker.SelectedTarget is null) return;
        var description = $"Réunion du {row.When}" +
                          (string.IsNullOrWhiteSpace(row.Meeting.Participants) ? "" : $"\nParticipants : {row.Meeting.Participants}");
        var item = await Picker.CreateAsync(Picker.SelectedTarget.Id, row.Title, description);
        if (item is null) return;
        Picker.Selected = item;
        await _meetings.AssignAsync(row.Meeting, item);
        Message = $"Ticket {item.ExternalId} créé et {row.Duration} imputées.";
    }

    [RelayCommand]
    private async Task IgnoreAsync(MeetingRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        await _meetings.IgnoreAsync(row.Meeting);
    }
}
