using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;

namespace Kronos.App.ViewModels;

public sealed partial class DayOption(DayOfWeek day, bool isChecked) : ObservableObject
{
    public DayOfWeek Day { get; } = day;
    public string Label { get; } = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day);
    [ObservableProperty] private bool _isChecked = isChecked;
}

public sealed partial class AlertRuleRow(AlertRule rule) : ObservableObject
{
    public AlertRule Rule { get; } = rule;
    public bool HasThreshold => Rule.Kind != AlertKind.NoTimeYesterday;

    public string Label => Rule.Kind switch
    {
        AlertKind.NoTimeYesterday => "Aucun temps saisi la veille (jour ouvré)",
        AlertKind.DayBelowThreshold => "Journée incomplète : moins de X h aujourd'hui",
        AlertKind.WeekBelowThreshold => "Semaine en retard sur un objectif de X h (au prorata)",
        _ => Rule.Kind.ToString(),
    };

    [ObservableProperty] private bool _enabled = rule.Enabled;
    [ObservableProperty] private string _threshold = rule.ThresholdHours.ToString("0.#", CultureInfo.CurrentCulture);
    [ObservableProperty] private string _notifyAt = rule.NotifyAt.ToString("HH:mm");
}

public sealed partial class SettingsViewModel(ISettingsStore store, IStartupRegistration startup, AppPaths paths) : ObservableObject
{
    public ObservableCollection<DayOption> Days { get; } = [];
    public ObservableCollection<AlertRuleRow> Alerts { get; } = [];

    [ObservableProperty] private string _workDayStart = "";
    [ObservableProperty] private string _workDayEnd = "";
    [ObservableProperty] private string _dailyTargetHours = "";
    [ObservableProperty] private bool _autoBalanceDay;
    [ObservableProperty] private bool _remindersEnabled;
    [ObservableProperty] private string _reminderInterval = "";
    [ObservableProperty] private bool _teamsDetectionEnabled;
    [ObservableProperty] private bool _pauseTimerDuringCalls;
    [ObservableProperty] private string _minMeetingMinutes = "";
    [ObservableProperty] private string _refocusMinutes = "";
    [ObservableProperty] private string _idleWarningMinutes = "";
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _aiEnabled;
    [ObservableProperty] private bool _aiClaudeCode;
    [ObservableProperty] private string _aiClaudeFolder = "";
    [ObservableProperty] private string _aiIdleGapMinutes = "";
    [ObservableProperty] private string _aiMinimumMinutes = "";
    [ObservableProperty] private string _message = "";

    public string DataFolder => paths.DataFolder;

    public async Task LoadAsync()
    {
        var s = await store.GetSettingsAsync();
        WorkDayStart = s.WorkDayStart.ToString("HH:mm");
        WorkDayEnd = s.WorkDayEnd.ToString("HH:mm");
        DailyTargetHours = s.DailyTargetHours.ToString("0.##", CultureInfo.CurrentCulture);
        AutoBalanceDay = s.AutoBalanceDay;
        RemindersEnabled = s.RemindersEnabled;
        ReminderInterval = s.ReminderIntervalMinutes.ToString(CultureInfo.CurrentCulture);
        TeamsDetectionEnabled = s.TeamsDetectionEnabled;
        PauseTimerDuringCalls = s.PauseTimerDuringCalls;
        MinMeetingMinutes = s.MinMeetingMinutes.ToString(CultureInfo.CurrentCulture);
        RefocusMinutes = s.RefocusMinutes.ToString(CultureInfo.CurrentCulture);
        IdleWarningMinutes = s.IdleWarningMinutes.ToString(CultureInfo.CurrentCulture);
        StartWithWindows = startup.IsEnabled();
        AiEnabled = s.Ai.Enabled;
        AiClaudeCode = s.Ai.ClaudeCode;
        AiClaudeFolder = s.Ai.ClaudeProjectsFolder;
        AiIdleGapMinutes = s.Ai.IdleGapMinutes.ToString(CultureInfo.CurrentCulture);
        AiMinimumMinutes = s.Ai.MinimumMinutes.ToString(CultureInfo.CurrentCulture);

        Days.Clear();
        foreach (var d in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
                     DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
            Days.Add(new DayOption(d, s.WorkingDays.Contains(d)));

        Alerts.Clear();
        foreach (var r in s.AlertRules) Alerts.Add(new AlertRuleRow(r));
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!TimeOnly.TryParse(WorkDayStart, CultureInfo.CurrentCulture, out var start) ||
            !TimeOnly.TryParse(WorkDayEnd, CultureInfo.CurrentCulture, out var end) || end <= start)
        {
            Message = "Horaires invalides (format HH:mm, fin après début).";
            return;
        }
        if (!double.TryParse(DailyTargetHours.Replace('.', ','), NumberStyles.Float, CultureInfo.GetCultureInfo("fr-FR"), out var target) ||
            target <= 0 || target > 24)
        {
            Message = "Durée de la journée : un nombre d'heures entre 0 et 24 (ex. 8 ou 7,5).";
            return;
        }
        if (!int.TryParse(ReminderInterval, out var interval) || interval < 5)
        {
            Message = "Intervalle de rappel : 5 minutes minimum.";
            return;
        }
        if (!int.TryParse(MinMeetingMinutes, out var minMeeting) || minMeeting < 0 ||
            !int.TryParse(RefocusMinutes, out var refocus) || refocus < 0 || refocus > 120 ||
            !int.TryParse(IdleWarningMinutes, out var idle) || idle < 1)
        {
            Message = "Les durées doivent être des nombres entiers de minutes.";
            return;
        }
        if (!int.TryParse(AiIdleGapMinutes, out var aiIdle) || aiIdle < 1 || !int.TryParse(AiMinimumMinutes, out var aiMinimum) || aiMinimum < 0)
        {
            Message = "Agents d'IA : pause (1 minute minimum) et durée minimale en minutes entières.";
            return;
        }

        var rules = new List<AlertRule>();
        foreach (var row in Alerts)
        {
            if (!TimeOnly.TryParse(row.NotifyAt, CultureInfo.CurrentCulture, out var at) ||
                !double.TryParse(row.Threshold.Replace('.', ','), NumberStyles.Float, CultureInfo.GetCultureInfo("fr-FR"), out var threshold))
            {
                Message = $"Alerte « {row.Label} » : heure ou seuil invalide.";
                return;
            }
            rules.Add(new AlertRule { Id = row.Rule.Id, Kind = row.Rule.Kind, Enabled = row.Enabled, ThresholdHours = threshold, NotifyAt = at });
        }

        var s = await store.GetSettingsAsync(); // conserve la section Microsoft 365, gérée par son propre écran
        s.WorkDayStart = start;
        s.WorkDayEnd = end;
        s.DailyTargetHours = target;
        s.AutoBalanceDay = AutoBalanceDay;
        s.WorkingDays = Days.Where(d => d.IsChecked).Select(d => d.Day).ToList();
        s.RemindersEnabled = RemindersEnabled;
        s.ReminderIntervalMinutes = interval;
        s.TeamsDetectionEnabled = TeamsDetectionEnabled;
        s.PauseTimerDuringCalls = PauseTimerDuringCalls;
        s.MinMeetingMinutes = minMeeting;
        s.RefocusMinutes = refocus;
        s.IdleWarningMinutes = idle;
        s.StartWithWindows = StartWithWindows;
        s.AlertRules = rules;
        s.Ai = new AiTrackingSettings
        {
            Enabled = AiEnabled,
            ClaudeCode = AiClaudeCode,
            ClaudeProjectsFolder = AiClaudeFolder.Trim(),
            IdleGapMinutes = aiIdle,
            MinimumMinutes = aiMinimum,
        };
        await store.SaveSettingsAsync(s);
        startup.Set(StartWithWindows);
        Message = "Paramètres enregistrés ✓";
    }
}
