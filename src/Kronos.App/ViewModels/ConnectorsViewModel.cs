using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kronos.App.Services;
using Kronos.Core.Abstractions;
using Kronos.Core.Models;
using Kronos.Core.Services;

namespace Kronos.App.ViewModels;

/// <summary>Un champ de configuration affiché selon sa nature (texte, secret, liste, code transitoire).</summary>
public sealed partial class ConnectorFieldViewModel(ConnectorField field, string value) : ObservableObject
{
    public ConnectorField Field { get; } = field;
    public string Label => Field.Required ? $"{Field.Label} *" : Field.Label;
    public string? Hint => Field.Hint;
    public bool HasHint => !string.IsNullOrWhiteSpace(Field.Hint);
    public IReadOnlyList<string> Choices => Field.Choices ?? [];

    public bool IsText => Field.Kind is ConnectorFieldKind.Text or ConnectorFieldKind.Transient;
    public bool IsSecret => Field.Kind == ConnectorFieldKind.Secret;
    public bool IsChoice => Field.Kind == ConnectorFieldKind.Choice;

    [ObservableProperty] private string _value = value;
}

/// <summary>
/// Configuration des outils, entièrement pilotée par les descripteurs du registre :
/// aucun outil n'est connu ici, ajouter un connecteur ne modifie ni ce ViewModel ni la vue.
/// </summary>
public sealed partial class ConnectorsViewModel(
    IConnectorRepository store, IConnectorRegistry registry, SyncService sync, IDialogService dialogs) : ObservableObject
{
    private Dictionary<string, string> _existingOptions = new(StringComparer.OrdinalIgnoreCase);
    private bool _loadingSelection;

    public event EventHandler? ConnectorsChanged;

    public ObservableCollection<ConnectorConfig> Items { get; } = [];
    public ObservableCollection<ConnectorFieldViewModel> Fields { get; } = [];
    public IReadOnlyList<IConnectorDescriptor> Types => registry.Descriptors;

    [ObservableProperty] private ConnectorConfig? _selected;
    [ObservableProperty] private IConnectorDescriptor? _type;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;

    public string Help => Type?.Help ?? "";

    partial void OnTypeChanged(IConnectorDescriptor? value)
    {
        OnPropertyChanged(nameof(Help));
        if (_loadingSelection) return;
        // Conserver les valeurs déjà saisies quand le champ existe aussi dans le nouveau type.
        var previous = Fields.ToDictionary(f => f.Field.Key, f => f.Value);
        BuildFields(value, key => previous.TryGetValue(key, out var v) ? v : null);
    }

    partial void OnSelectedChanged(ConnectorConfig? value)
    {
        if (value is null) return;
        Name = value.Name;
        Enabled = value.Enabled;
        _existingOptions = new Dictionary<string, string>(value.Options, StringComparer.OrdinalIgnoreCase);
        _loadingSelection = true;
        Type = registry.Find(value.Type);
        _loadingSelection = false;
        BuildFields(Type, key => value.GetValue(key));
        Status = Type?.Status(value) ?? (Type is null ? $"Type d'outil inconnu : {value.Type}" : "");
        IsEditing = true;
        Message = "";
    }

    private void BuildFields(IConnectorDescriptor? descriptor, Func<string, string?> currentValue)
    {
        Fields.Clear();
        if (descriptor is null) return;
        foreach (var field in descriptor.Fields)
        {
            var value = field.Kind == ConnectorFieldKind.Transient ? "" : currentValue(field.Key);
            Fields.Add(new ConnectorFieldViewModel(field, string.IsNullOrEmpty(value) ? field.DefaultValue : value));
        }
    }

    public async Task LoadAsync()
    {
        Items.Clear();
        foreach (var c in await store.GetConnectorsAsync()) Items.Add(c);
    }

    [RelayCommand]
    private void New()
    {
        Selected = null;
        Name = "";
        Enabled = true;
        _existingOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Reconstruction explicite : si le type ne change pas, OnTypeChanged ne serait pas appelé.
        _loadingSelection = true;
        Type = Types.FirstOrDefault();
        _loadingSelection = false;
        BuildFields(Type, _ => null);
        Status = "";
        IsEditing = true;
        Message = "";
    }

    /// <summary>Construit la configuration à partir des champs ; les options non affichées (ex. jetons obtenus) sont conservées.</summary>
    public ConnectorConfig BuildConfig()
    {
        var config = new ConnectorConfig
        {
            Id = Selected?.Id ?? Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(Name) ? Type?.DisplayName ?? "Connecteur" : Name.Trim(),
            Type = Type?.Type ?? "",
            Enabled = Enabled,
            Options = new Dictionary<string, string>(_existingOptions, StringComparer.OrdinalIgnoreCase),
        };
        foreach (var field in Fields.Where(f => f.Field.Kind != ConnectorFieldKind.Transient))
            config.SetValue(field.Field.Key, field.Value);
        return config;
    }

    private Dictionary<string, string> TransientValues() =>
        Fields.Where(f => f.Field.Kind == ConnectorFieldKind.Transient && !string.IsNullOrWhiteSpace(f.Value))
            .ToDictionary(f => f.Field.Key, f => f.Value.Trim());

    /// <summary>Validation puis préparation propre au type (ex. échange d'un code OAuth).</summary>
    private async Task<ConnectorConfig?> PrepareAsync()
    {
        if (Type is null) { Message = "Choisissez un type d'outil."; return null; }
        var config = BuildConfig();
        if (Type.Validate(config) is { } error) { Message = error; return null; }

        await Type.PrepareAsync(config, TransientValues(), CancellationToken.None);
        _existingOptions = new Dictionary<string, string>(config.Options, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Fields.Where(f => f.Field.Kind == ConnectorFieldKind.Transient)) f.Value = "";
        Status = Type.Status(config) ?? "";
        return config;
    }

    [RelayCommand]
    private Task TestAsync() => RunAsync(async () =>
    {
        if (await PrepareAsync() is not { } config) return;
        Message = await registry.Create(config).TestConnectionAsync(CancellationToken.None);
    });

    [RelayCommand]
    private Task SaveAsync() => RunAsync(async () =>
    {
        if (await PrepareAsync() is not { } config) return;
        await store.SaveConnectorAsync(config);
        await LoadAsync();
        Selected = Items.FirstOrDefault(i => i.Id == config.Id);
        ConnectorsChanged?.Invoke(this, EventArgs.Empty);
        var count = await sync.RefreshWorkItemsAsync(CancellationToken.None);
        Message = $"Enregistré ✓ — {count} ticket(s) disponibles hors ligne.";
    });

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Selected is null) return;
        if (!dialogs.Confirm($"Supprimer le connecteur « {Selected.Name} » ? Les saisies déjà faites sont conservées.", warning: true)) return;
        await store.DeleteConnectorAsync(Selected.Id);
        IsEditing = false;
        Selected = null;
        await LoadAsync();
        ConnectorsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task RefreshTicketsAsync() => RunAsync(async () =>
    {
        var count = await sync.RefreshWorkItemsAsync(CancellationToken.None);
        Message = $"{count} ticket(s) importés.";
    });

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        Message = "";
        try { await action(); }
        catch (ConnectorUnavailableException ex) { Message = $"Injoignable : {ex.Message}"; }
        catch (ConnectorException ex) { Message = ex.Message; }
        finally { IsBusy = false; }
    }
}
