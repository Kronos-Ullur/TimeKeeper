using System.Net;
using Kronos.App.Services;
using Kronos.App.ViewModels;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;
using Kronos.Infrastructure.Connectors;

namespace Kronos.Tests;

internal sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

internal sealed class FakeDialogs : IDialogService
{
    public bool ConfirmAnswer { get; set; } = true;
    public string? SavePath { get; set; }
    public List<string> Confirmations { get; } = [];

    public bool Confirm(string message, bool warning = false) { Confirmations.Add(message); return ConfirmAnswer; }
    public bool? AskYesNoCancel(string message, string title) => true;
    public string? AskSaveFile(string defaultFileName, string filter) => SavePath;
    public void ShowError(string message) { }
}

internal sealed class FakeStartup : IStartupRegistration
{
    public bool Enabled { get; private set; }
    public bool IsEnabled() => Enabled;
    public void Set(bool enabled) => Enabled = enabled;
}

internal sealed class FakeSession : IMicrosoft365Session
{
    public bool IsConfigured { get; private set; }
    public bool IsSignedIn { get; private set; }
    public string? AccountName => IsSignedIn ? "dev@acme.io" : null;
    public GraphSettings? Configured { get; private set; }
    public event EventHandler? StateChanged;

    public Task ConfigureAsync(GraphSettings settings)
    {
        Configured = settings;
        IsConfigured = settings.IsConfigured;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<string> SignInAsync(CancellationToken ct)
    {
        IsSignedIn = true;
        return Task.FromResult("dev@acme.io");
    }

    public Task SignOutAsync() { IsSignedIn = false; return Task.CompletedTask; }

    public Task<IReadOnlyList<FeatureCheck>> CheckFeaturesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FeatureCheck>>([new("Présence Teams", true, "OK"), new("Historique d'appels", false, "403")]);
}

public sealed class TodayViewModelTests : IDisposable
{
    private readonly TempStore _db = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 11, 25, 10, 0, 0));
    private readonly FakeDialogs _dialogs = new();
    private readonly TodayViewModel _vm;
    private readonly TimeEntryService _entries;
    private readonly TimerService _timer;

    public TodayViewModelTests()
    {
        var s = _db.Store;
        _entries = new TimeEntryService(s, s, _clock);
        var timer = _timer = new TimerService(s, s, _entries, _clock);
        var picker = new WorkItemPickerViewModel(new WorkItemService(s, s, new FakeConnectorFactory(new FakeConnector()), _clock), s);
        _vm = new TodayViewModel(s, _entries, timer, picker, _clock, new ImmediateDispatcher(), _dialogs,
            new DayBalanceService(s, _entries, timer, s, s, _clock));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Rejects_invalid_duration()
    {
        _vm.ManualDuration = "beaucoup";
        _vm.Comment = "Veille";
        await _vm.AddManualCommand.ExecuteAsync(null);
        Assert.Contains("Durée invalide", _vm.Message);
        Assert.Empty(await _db.Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25)));
    }

    [Fact]
    public async Task Adds_manual_entry_and_refreshes_day()
    {
        _vm.ManualDuration = "1h30";
        _vm.Comment = "Veille techno";
        await _vm.AddManualCommand.ExecuteAsync(null);

        var row = Assert.Single(_vm.Entries);
        Assert.Equal("1 h 30", row.Duration);
        Assert.Equal("1 h 30", _vm.DayTotal);
        Assert.Equal("", _vm.Comment);
    }

    [Fact]
    public async Task Summarizes_day_by_project_and_type()
    {
        var day = new DateOnly(2026, 11, 25);
        await _entries.AddAsync(new TimeEntry { Date = day, Duration = TimeSpan.FromHours(3), WorkItemLabel = "Dev", Project = "Alpha", Source = EntrySource.Timer }, null);
        await _entries.AddAsync(new TimeEntry { Date = day, Duration = TimeSpan.FromHours(1), WorkItemLabel = "Daily", Project = "Beta", Source = EntrySource.Meeting }, null);
        await _entries.AddAsync(new TimeEntry { Date = day.AddDays(-1), Duration = TimeSpan.FromHours(8), WorkItemLabel = "Hier", Project = "Gamma" }, null);
        await _vm.LoadAsync();

        Assert.True(_vm.HasSummary);
        Assert.Equal(["Alpha", "Beta"], _vm.ProjectSlices.Select(s => s.Label));
        Assert.Equal(0.75, _vm.ProjectSlices[0].Share, 3);
        Assert.Equal(["Chronomètre", "Réunions / appels"], _vm.SourceSlices.Select(s => s.Label));
        Assert.NotEqual(_vm.SourceSlices[0].Color, _vm.SourceSlices[1].Color);

        _vm.Day = new DateTime(2026, 11, 27);
        await _vm.LoadAsync();
        Assert.False(_vm.HasSummary);
        Assert.Empty(_vm.SourceSlices);
    }

    [Fact]
    public async Task Summary_includes_running_timer_and_follows_it_minute_by_minute()
    {
        var day = new DateOnly(2026, 11, 25);
        await _entries.AddAsync(new TimeEntry { Date = day, Duration = TimeSpan.FromHours(1), WorkItemLabel = "Daily", Project = "Beta", Source = EntrySource.Meeting }, null);
        await _vm.LoadAsync();

        var item = new WorkItem { ConnectorId = ConnectorConfig.LocalId, ExternalId = "LOC-1", Title = "Dev", Project = "Alpha" };
        await _timer.StartAsync(item, "");
        _clock.Advance(TimeSpan.FromSeconds(30));
        _vm.Tick();
        Assert.Equal(["Beta"], _vm.ProjectSlices.Select(s => s.Label)); // moins d'une minute : rien encore

        _clock.Advance(TimeSpan.FromHours(3));
        _vm.Tick();
        Assert.Equal(["Alpha", "Beta"], _vm.ProjectSlices.Select(s => s.Label));
        Assert.Equal("3 h", _vm.ProjectSlices[0].Duration);
        Assert.Equal(0.75, _vm.ProjectSlices[0].Share, 3);
        Assert.Contains(_vm.SourceSlices, s => s.Label == "Chronomètre" && s.Duration == "3 h");
        Assert.Equal("1 h", _vm.DayTotal); // le total du jour ne compte que les saisies enregistrées

        _vm.Day = new DateTime(2026, 11, 24);
        await _vm.LoadAsync();
        Assert.False(_vm.HasSummary); // le chronomètre n'apparaît que sur son jour de démarrage
    }

    [Fact]
    public void Small_projects_are_grouped_under_others()
    {
        var day = new DateOnly(2026, 11, 25);
        var entries = Enumerable.Range(1, 8)
            .Select(i => new TimeEntry { Date = day, Duration = TimeSpan.FromMinutes(10 * (10 - i)), Project = $"P{i}" })
            .ToList();

        var slices = PieSlice.ForProjects(entries).ToList();

        Assert.Equal(7, slices.Count);
        Assert.Equal("Autres (2)", slices[^1].Label);
        Assert.Equal("50 min", slices[^1].Duration);
        Assert.Equal(1.0, slices.Sum(s => s.Share), 3);
    }

    [Fact]
    public async Task Delete_asks_for_confirmation()
    {
        await _entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1), WorkItemLabel = "X" }, null);
        await _vm.LoadAsync();
        _dialogs.ConfirmAnswer = false;

        await _vm.DeleteCommand.ExecuteAsync(_vm.Entries[0]);
        Assert.Single(await _db.Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25)));

        _dialogs.ConfirmAnswer = true;
        await _vm.DeleteCommand.ExecuteAsync(_vm.Entries[0]);
        Assert.Empty(await _db.Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25)));
    }

    [Fact]
    public async Task Edit_loads_entry_and_saves_new_duration_and_ticket()
    {
        var item = new WorkItem { ConnectorId = ConnectorConfig.LocalId, ExternalId = "LOC-7", Title = "Support", Project = "Run" };
        await _db.Store.SaveWorkItemsAsync([item]);
        await _entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromMinutes(45), WorkItemLabel = "Veille", Comment = "Veille" }, null);
        await _vm.LoadAsync();

        await _vm.EditCommand.ExecuteAsync(_vm.Entries[0]);
        Assert.True(_vm.IsEditing);
        Assert.Equal("0:45", _vm.ManualDuration);
        Assert.Equal("Veille", _vm.Comment);
        Assert.Null(_vm.Picker.Selected);

        _vm.ManualDuration = "1h15";
        await _vm.Picker.SelectAsync(item.Key);
        await _vm.SaveEditCommand.ExecuteAsync(null);

        Assert.False(_vm.IsEditing);
        var row = Assert.Single(_vm.Entries);
        Assert.Equal("1 h 15", row.Duration);
        Assert.Equal("LOC-7 · Support", row.Label);
        Assert.Equal("Run", row.Project);
    }

    [Fact]
    public async Task Edit_shows_entry_history_newest_first()
    {
        var entry = await _entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(1), WorkItemLabel = "Veille", Comment = "Veille" }, null);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _entries.ModifyAsync(entry.Id, entry.Date, TimeSpan.FromHours(2), "Veille", null);
        await _vm.LoadAsync();

        await _vm.EditCommand.ExecuteAsync(_vm.Entries[0]);

        Assert.Equal(["Modification", "Création"], _vm.EditHistory.Select(h => h.Kind));
        Assert.Contains("1 h → 2 h", _vm.EditHistory[0].Description);
        Assert.Equal("25/11/2026 10:10", _vm.EditHistory[0].At);

        _vm.CancelEditCommand.Execute(null);
        Assert.Empty(_vm.EditHistory);
    }

    [Fact]
    public async Task Picker_keeps_selected_ticket_when_search_no_longer_lists_it()
    {
        var item = new WorkItem { ConnectorId = ConnectorConfig.LocalId, ExternalId = "LOC-9", Title = "Recette", Project = "Run" };
        await _db.Store.SaveWorkItemsAsync([item]);
        await _vm.Picker.SelectAsync(item.Key);

        _vm.Picker.SearchText = "introuvable";
        await _vm.Picker.LoadAsync();

        Assert.Equal(item.Key, _vm.Picker.Selected?.Key);
        Assert.Contains(_vm.Picker.Results, r => r.Key == item.Key);
    }

    [Fact]
    public async Task Edit_preselects_current_ticket_and_can_be_cancelled()
    {
        var item = new WorkItem { ConnectorId = ConnectorConfig.LocalId, ExternalId = "LOC-8", Title = "Recette", Project = "Run" };
        await _db.Store.SaveWorkItemsAsync([item]);
        await _entries.AddAsync(new TimeEntry { Date = new(2026, 11, 25), Duration = TimeSpan.FromHours(2) }, item);
        await _vm.LoadAsync();

        await _vm.EditCommand.ExecuteAsync(_vm.Entries[0]);
        Assert.Equal(item.Key, _vm.Picker.Selected?.Key);

        _vm.ManualDuration = "3h";
        _vm.CancelEditCommand.Execute(null);

        Assert.False(_vm.IsEditing);
        Assert.Null(_vm.Picker.Selected);
        Assert.Equal(TimeSpan.FromHours(2), Assert.Single(await _db.Store.GetEntriesAsync(new(2026, 11, 25), new(2026, 11, 25))).Duration);
    }

    [Fact]
    public async Task Timer_start_and_stop_create_an_entry()
    {
        _vm.Comment = "Revue de code";
        await _vm.StartCommand.ExecuteAsync(null);
        Assert.True(_vm.IsRunning);

        _clock.Advance(TimeSpan.FromMinutes(25));
        await _vm.StopCommand.ExecuteAsync(null);

        Assert.False(_vm.IsRunning);
        Assert.Equal("25 min", Assert.Single(_vm.Entries).Duration);
    }
}

public sealed class ConnectorsViewModelTests : IDisposable
{
    private readonly TempStore _db = new();
    private readonly ScriptedHandler _handler = new();
    private readonly ConnectorsViewModel _vm;

    public ConnectorsViewModelTests()
    {
        var clock = new FakeClock(new DateTime(2026, 11, 25, 10, 0, 0));
        var registry = new ConnectorRegistry(ConnectorRegistry.BuiltIn(new HttpClient(_handler)));
        var s = _db.Store;
        _vm = new ConnectorsViewModel(s, registry, new SyncService(s, s, s, registry, clock), new FakeDialogs());
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Fields_come_from_the_selected_descriptor()
    {
        _vm.NewCommand.Execute(null);
        Assert.Equal("jira", _vm.Type!.Type);

        _vm.Type = _vm.Types.Single(t => t.Type == "kantree");

        Assert.Contains(_vm.Fields, f => f.Field.Key == KantreeConnector.TimeFieldOption);
        Assert.Equal("https://kantree.io", _vm.Fields.Single(f => f.Field.Key == ConnectorConfig.BaseUrlKey).Value);
        Assert.DoesNotContain(_vm.Fields, f => f.Field.Key == ConnectorConfig.UserNameKey);
    }

    [Fact]
    public async Task Validation_errors_are_shown_without_saving()
    {
        _vm.NewCommand.Execute(null);
        await _vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("obligatoire", _vm.Message);
        Assert.Empty(await _db.Store.GetConnectorsAsync());
    }

    [Fact]
    public async Task Saving_zoho_exchanges_code_and_never_stores_it()
    {
        _handler
            .Respond(HttpStatusCode.OK, """{"access_token":"a","refresh_token":"r-1","expires_in":3600}""") // échange du code
            .Respond(HttpStatusCode.OK, """{"access_token":"a2","expires_in":3600}""")                      // rafraîchissement
            .Respond(HttpStatusCode.OK, """{"tasks":[]}""");                                                // import des tâches
        _vm.NewCommand.Execute(null);
        _vm.Type = _vm.Types.Single(t => t.Type == "zoho-projects");
        _vm.Name = "Zoho";
        Set(ConnectorConfig.UserNameKey, "1000.ID");
        Set(ConnectorConfig.SecretKey, "secret");
        Set(ConnectorConfig.ProjectKey, "647154632");
        Set(ZohoProjectsDescriptor.GrantCodeField, "1000.code");

        await _vm.SaveCommand.ExecuteAsync(null);

        Assert.StartsWith("Enregistré", _vm.Message);
        var saved = (await _db.Store.GetConnectorsAsync()).Single();
        Assert.Equal("zoho-projects", saved.Type);
        Assert.Equal("r-1", saved.Option(ZohoProjectsConnector.RefreshTokenOption));
        Assert.False(saved.Options.ContainsKey(ZohoProjectsDescriptor.GrantCodeField));
        Assert.Equal("", _vm.Fields.Single(f => f.Field.Key == ZohoProjectsDescriptor.GrantCodeField).Value);
        Assert.StartsWith("✓", _vm.Status);
    }

    [Fact]
    public async Task Reopening_a_connector_keeps_hidden_options()
    {
        var config = new ConnectorConfig { Name = "Zoho", Type = "zoho-projects", BaseUrl = "https://projectsapi.zoho.eu", UserName = "id", Secret = "s" };
        config.Options[ZohoProjectsConnector.RefreshTokenOption] = "r-1";
        await _db.Store.SaveConnectorAsync(config);
        await _vm.LoadAsync();

        _vm.Selected = _vm.Items.Single();

        Assert.Equal("r-1", _vm.BuildConfig().Option(ZohoProjectsConnector.RefreshTokenOption));
        Assert.Equal("id", _vm.Fields.Single(f => f.Field.Key == ConnectorConfig.UserNameKey).Value);
    }

    [Fact]
    public void Adding_twice_keeps_the_form_fields()
    {
        _vm.NewCommand.Execute(null);
        _vm.NewCommand.Execute(null); // même type qu'avant : OnTypeChanged n'est pas rappelé

        Assert.Contains(_vm.Fields, f => f.Field.Key == ConnectorConfig.BaseUrlKey);
    }

    [Fact]
    public async Task Saving_a_new_azure_devops_connector()
    {
        _handler.Respond(HttpStatusCode.OK, """{"workItems":[]}"""); // import des tickets (WIQL)
        _vm.NewCommand.Execute(null);
        _vm.Type = _vm.Types.Single(t => t.Type == "azure-devops");
        Set(ConnectorConfig.BaseUrlKey, "https://dev.azure.com/acme");
        Set(ConnectorConfig.ProjectKey, "Kronos");
        Set(ConnectorConfig.SecretKey, "pat");

        await _vm.SaveCommand.ExecuteAsync(null);

        Assert.StartsWith("Enregistré", _vm.Message);
        var saved = (await _db.Store.GetConnectorsAsync()).Single();
        Assert.Equal(("azure-devops", "Azure DevOps Boards", "pat"), (saved.Type, saved.Name, saved.Secret));
    }

    private void Set(string key, string value) => _vm.Fields.Single(f => f.Field.Key == key).Value = value;
}

public class PasswordBindingTests
{
    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void Typing_in_an_initially_empty_password_box_updates_the_source()
    {
        OnSta(() =>
        {
            var field = new ConnectorFieldViewModel(new ConnectorField("Secret", "Jeton", ConnectorFieldKind.Secret), "");
            var box = new System.Windows.Controls.PasswordBox { DataContext = field };
            System.Windows.Data.BindingOperations.SetBinding(box, Kronos.App.Views.PasswordBinding.PasswordProperty,
                new System.Windows.Data.Binding(nameof(ConnectorFieldViewModel.Value)) { Mode = System.Windows.Data.BindingMode.TwoWay });

            box.Password = "pat-123";

            Assert.Equal("pat-123", field.Value);
        });
    }
}

public sealed class SettingsAndMicrosoft365ViewModelTests : IDisposable
{
    private readonly TempStore _db = new();
    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Settings_validation_and_save()
    {
        var startup = new FakeStartup();
        var vm = new SettingsViewModel(_db.Store, startup, new AppPaths(Path.GetTempPath()));
        await vm.LoadAsync();

        vm.WorkDayStart = "18:00";
        vm.WorkDayEnd = "09:00";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("Horaires invalides", vm.Message);

        vm.WorkDayStart = "08:30";
        vm.WorkDayEnd = "17:30";
        vm.ReminderInterval = "45";
        vm.StartWithWindows = true;
        await vm.SaveCommand.ExecuteAsync(null);

        var saved = await _db.Store.GetSettingsAsync();
        Assert.Equal(new TimeOnly(8, 30), saved.WorkDayStart);
        Assert.Equal(45, saved.ReminderIntervalMinutes);
        Assert.True(startup.Enabled);
    }

    [Fact]
    public async Task Microsoft365_sign_in_saves_configuration_and_reports_checks()
    {
        var session = new FakeSession();
        var vm = new MicrosoftGraphViewModel(_db.Store, session, new ImmediateDispatcher());
        await vm.LoadAsync();

        vm.ClientId = "pas-un-guid";
        await vm.SignInCommand.ExecuteAsync(null);
        Assert.Contains("GUID", vm.Message);
        Assert.False(session.IsSignedIn);

        vm.ClientId = Guid.NewGuid().ToString();
        vm.UseCallHistory = false;
        await vm.SignInCommand.ExecuteAsync(null);

        Assert.True(vm.IsSignedIn);
        Assert.Contains("dev@acme.io", vm.AccountText);
        Assert.Equal(2, vm.Checks.Count);
        Assert.Contains("1 fonction(s) refusée(s)", vm.Message);
        Assert.DoesNotContain("Chat.Read", session.Configured!.Scopes);
        Assert.False((await _db.Store.GetSettingsAsync()).Graph.UseCallHistory);
    }
}

public sealed class HistoryViewModelTests : IDisposable
{
    private readonly TempStore _db = new();
    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Exports_csv_to_the_chosen_file()
    {
        var clock = new FakeClock(new DateTime(2026, 11, 25, 10, 0, 0));
        var entries = new TimeEntryService(_db.Store, _db.Store, clock);
        await entries.AddAsync(new TimeEntry { Date = new(2026, 11, 24), Duration = TimeSpan.FromHours(2), WorkItemLabel = "ABC-1 · Login", Project = "Alpha" }, null);
        var path = Path.Combine(Path.GetTempPath(), $"kronos-{Guid.NewGuid():N}.csv");
        var vm = new HistoryViewModel(_db.Store, _db.Store, entries, clock, new ImmediateDispatcher(), new FakeDialogs { SavePath = path });

        try
        {
            await vm.LoadAsync();
            Assert.Equal("2 h", vm.Total);

            await vm.ExportCsvCommand.ExecuteAsync(null);

            var lines = await File.ReadAllLinesAsync(path);
            Assert.StartsWith("Date;", lines[0]);
            Assert.Contains("\"ABC-1 · Login\"", lines[1]);
            Assert.Contains("2,00", lines[1]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
