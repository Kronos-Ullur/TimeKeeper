using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

public sealed class AiSessionRow(AiSession session, bool ongoing)
{
    public AiSession Session { get; } = session;
    public string Tool => Session.Tool;
    public string When => $"{Session.Start:ddd dd/MM HH:mm} – {Session.End:HH:mm}";
    public string Duration => DurationParser.Format(Session.Active);
    public string Title => AiSessionService.DefaultComment(Session);
    public string Where => string.Join(" · ", new[] { Session.FolderName, Session.Branch }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string Hint => Session.TicketHint is { Length: > 0 } h ? $"Ticket détecté : {h}" : "";
    public bool IsNew => Session.Status == AiSessionStatus.New;
    public bool IsOngoing { get; } = ongoing;
    public string Status => Session.Status switch
    {
        AiSessionStatus.Assigned => "Imputée",
        AiSessionStatus.Ignored => "Ignorée",
        _ when IsOngoing => "En cours",
        _ => "À imputer",
    };
}

/// <summary>Temps de travail des agents d'IA à valider puis imputer, comme les réunions détectées.</summary>
public sealed partial class AiSessionsViewModel : ObservableObject
{
    private readonly IAiSessionRepository _store;
    private readonly AiSessionService _sessions;
    private readonly ISettingsStore _settings;
    private readonly IClock _clock;

    public AiSessionsViewModel(IAiSessionRepository store, AiSessionService sessions, ISettingsStore settings,
        WorkItemPickerViewModel picker, IClock clock, IUiDispatcher ui)
    {
        _store = store;
        _sessions = sessions;
        _settings = settings;
        _clock = clock;
        Picker = picker;
        sessions.SessionsChanged += (_, _) => ui.Post(() => _ = LoadAsync());
    }

    public WorkItemPickerViewModel Picker { get; }
    public ObservableCollection<AiSessionRow> Items { get; } = [];

    /// <summary>Commande à donner aux agents qui n'ont pas d'historique lisible (Copilot, scripts…).</summary>
    public string CliExample { get; } =
        $"\"{System.IO.Path.Combine(AppContext.BaseDirectory, "kronos-cli.exe")}\" ai log --tool \"GitHub Copilot\" --duration 40m --summary \"…\"";

    [ObservableProperty] private AiSessionRow? _selected;
    [ObservableProperty] private bool _showAll;
    [ObservableProperty] private string _comment = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private string _sourceStatus = "";

    partial void OnShowAllChanged(bool value) => _ = LoadAsync();

    partial void OnSelectedChanged(AiSessionRow? value)
    {
        if (value is null) return;
        Comment = AiSessionService.DefaultComment(value.Session);
        if (value.IsNew) _ = PreselectTicketAsync(value);
    }

    /// <summary>Ticket reconnu depuis la branche (ou déclaré) : présélectionné, l'utilisateur valide.</summary>
    private async Task PreselectTicketAsync(AiSessionRow row)
    {
        var item = await _sessions.ResolveTicketAsync(row.Session);
        if (Selected != row) return;
        if (item is not null)
        {
            Picker.Selected = item;
            Message = $"Ticket reconnu : {item.Display}. Vérifiez puis cliquez sur « Imputer ».";
        }
        else
        {
            Message = row.Session.TicketHint is { } hint
                ? $"« {hint} » ne correspond à aucun ticket importé : choisissez-le à droite."
                : "Aucun ticket reconnu dans la branche : choisissez-le à droite.";
        }
    }

    public async Task LoadAsync()
    {
        var settings = (await _settings.GetSettingsAsync()).Ai;
        var today = DateOnly.FromDateTime(_clock.Now);
        var list = await _store.GetAiSessionsAsync(today.AddDays(-30), today);
        var visible = list.Where(s => s.Active >= TimeSpan.FromMinutes(settings.MinimumMinutes)).ToList();
        PendingCount = visible.Count(s => _sessions.IsReady(s, settings));

        var selectedId = Selected?.Session.Id;
        Items.Clear();
        foreach (var s in visible.Where(s => ShowAll || s.Status == AiSessionStatus.New))
            Items.Add(new AiSessionRow(s, _sessions.IsOngoing(s, settings)));
        Selected = Items.FirstOrDefault(i => i.Session.Id == selectedId) ?? Items.FirstOrDefault(i => i.IsNew && !i.IsOngoing);

        SourceStatus = !settings.Enabled
            ? "Suivi des agents d'IA désactivé (Paramètres)."
            : settings.ClaudeCode
                ? "Claude Code : lecture automatique de l'historique local. Autres agents : commande ci-dessous."
                : "Lecture de Claude Code désactivée. Les agents peuvent déclarer leur temps avec la commande ci-dessous.";
    }

    [RelayCommand]
    private async Task AssignAsync(AiSessionRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        if (Picker.Selected is null)
        {
            Message = "Sélectionnez d'abord un ticket à droite (ou créez-en un).";
            return;
        }
        await _sessions.AssignAsync(row.Session, Picker.Selected, row == Selected ? Comment : null);
        Message = $"{row.Duration} imputées sur {Picker.Selected.Display}.";
    }

    [RelayCommand]
    private async Task AssignWithoutTicketAsync(AiSessionRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        await _sessions.AssignAsync(row.Session, null, row == Selected ? Comment : null);
        Message = $"{row.Duration} enregistrées sans ticket.";
    }

    /// <summary>Impute en une fois les sessions terminées dont le ticket a été reconnu.</summary>
    [RelayCommand]
    private async Task AssignRecognizedAsync()
    {
        int count = 0;
        var total = TimeSpan.Zero;
        foreach (var row in Items.Where(i => i.IsNew && !i.IsOngoing).ToList())
        {
            if (await _sessions.ResolveTicketAsync(row.Session) is not { } item) continue;
            await _sessions.AssignAsync(row.Session, item);
            count++;
            total += row.Session.Active;
        }
        Message = count == 0
            ? "Aucune session avec un ticket reconnu."
            : $"{count} session(s) imputée(s), {DurationParser.Format(total)} au total.";
    }

    [RelayCommand]
    private async Task IgnoreAsync(AiSessionRow? row)
    {
        row ??= Selected;
        if (row is null) return;
        await _sessions.IgnoreAsync(row.Session);
    }
}
