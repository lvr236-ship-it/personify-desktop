using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows.Threading;
using PersonifyFromPC.Core;
using Windows.Devices.Bluetooth;

namespace PersonifyFromPC.App;

public sealed class RoomRow : ObservableObject
{
    private DateTimeOffset _lastSeen;
    private short _rssi;
    private bool _isFavorite;

    internal RoomRow(DiscoveredModule module)
    {
        Address = module.Address;
        AddressType = module.AddressType;
        Update(module);
    }

    internal ulong Address { get; }
    internal BluetoothAddressType AddressType { get; }
    internal string? Label { get; private set; }
    public string Name => Label ?? "Salle sans nom lisible";
    public short Rssi { get => _rssi; private set => SetProperty(ref _rssi, value); }
    public bool IsFavorite { get => _isFavorite; internal set => SetProperty(ref _isFavorite, value); }

    internal void Update(DiscoveredModule module)
    {
        if (module.LastSeen < _lastSeen)
            return;
        _lastSeen = module.LastSeen;
        Rssi = module.Rssi;
        var label = ReadLabel(module.Name);
        if (Label != label)
        {
            Label = label;
            OnPropertyChanged(nameof(Name));
        }
    }

    internal static string? ReadLabel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => char.IsControl(c)
                || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            return null;
        try
        {
            var label = string.Join(" ", name.Normalize(NormalizationForm.FormKC)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return label.Length != 0 && !Protocol.TryParseAddress(label, out _) && !Guid.TryParse(label, out _)
                ? label : null;
        }
        catch (ArgumentException) { return null; } // Unicode mal formé dans l’annonce.
    }
}

// Instantané de présentation : ne contient ni endpoint Windows ni droit de commande.
internal sealed class RoomChoice(RoomRow clicked, RoomRow[] rows)
{
    private static readonly StringComparer SimilarLabels = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols);
    internal ulong Address { get; } = clicked.Address;
    private readonly BluetoothAddressType _addressType = clicked.AddressType;
    internal string? Label { get; } = clicked.Label;
    internal string Name { get; } = clicked.Name;
    private string? _laterConflict;

    internal string? ConnectionIssue => Label is null ? "La salle sélectionnée n’annonce pas de nom lisible."
        : _laterConflict ?? rows.Select(Conflict).FirstOrDefault(issue => issue is not null);

    internal void Observe(RoomRow row) => _laterConflict ??= Conflict(row);

    private string? Conflict(RoomRow row)
    {
        if (row.Address == Address && row.AddressType == _addressType)
            return row.Label == Label ? null : "Le nom annoncé a changé depuis la sélection.";
        return row.Address == Address || SimilarLabels.Equals(row.Label, Label)
            ? "Plusieurs annonces ont la même adresse ou des noms trop semblables." : null;
    }
}

public sealed class RoomMenuViewModel : ObservableObject
{
    private const string Searching = "Recherche de salles Personify à proximité…";
    private readonly AppSettings _settings;
    private readonly Func<Action<DiscoveredModule>, Action<string>, IDisposable> _startScan;
    private readonly Dictionary<(ulong, BluetoothAddressType), RoomRow> _seen = [];
    private IDisposable? _scan;
    private RoomChoice? _choice;
    private int _session;
    private string _hint = "";
    private bool _isOpen;

    internal RoomMenuViewModel(AppSettings settings, Dispatcher dispatcher)
        : this(settings, (seen, failed) => StartScanner(dispatcher, seen, failed)) { }

    internal RoomMenuViewModel(AppSettings settings, Func<Action<DiscoveredModule>, Action<string>, IDisposable> startScan) =>
        (_settings, _startScan) = (settings, startScan);

    public ObservableCollection<RoomRow> Favorites { get; } = [];
    public ObservableCollection<RoomRow> Rooms { get; } = [];
    public bool HasFavorites => Favorites.Count > 0;
    public string Hint { get => _hint; private set => SetProperty(ref _hint, value); }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (!SetProperty(ref _isOpen, value) || _isOpen != value)
                return;
            int session = ++_session;
            if (!value)
            {
                var previous = _scan;
                _scan = null;
                previous?.Dispose();
                _seen.Clear();
                Favorites.Clear();
                Rooms.Clear();
                OnPropertyChanged(nameof(HasFavorites));
                return;
            }
            if (Snapshot.Demo)
            {
                Hint = "Démonstration · aucune connexion.";
                foreach (var module in DemoData.Nearby())
                    Seen(module);
                return;
            }
            Hint = Searching;
            try
            {
                var started = _startScan(m => { if (_session == session) Seen(m); },
                    error => { if (_session == session) Hint = error; });
                if (_session == session)
                    _scan = started;
                else
                    started.Dispose();
            }
            catch (Exception)
            {
                if (_session == session)
                    Hint = "La recherche des salles Bluetooth n’a pas pu démarrer.";
            }
        }
    }

    private static IDisposable StartScanner(Dispatcher dispatcher, Action<DiscoveredModule> seen, Action<string> failed)
    {
        var scanner = new DeviceScanner();
        try
        {
            scanner.ModuleSeen += (_, module) => dispatcher.InvokeAsync(() => seen(module));
            scanner.Failed += (_, error) => dispatcher.InvokeAsync(() => failed(error));
            scanner.Start();
            return scanner;
        }
        catch { scanner.Dispose(); throw; }
    }

    private void Seen(DiscoveredModule module)
    {
        var key = (module.Address, module.AddressType);
        if (_seen.TryGetValue(key, out var existing))
        {
            existing.Update(module);
            _choice?.Observe(existing);
            return;
        }
        var row = new RoomRow(module) { IsFavorite = _settings.IsFavorite(module.AddressText) };
        _seen.Add(key, row);
        _choice?.Observe(row);
        (row.IsFavorite ? Favorites : Rooms).Add(row);
        if (Hint == Searching)
            Hint = "Cliquez sur une salle pour la sélectionner, sans vous connecter.";
        OnPropertyChanged(nameof(HasFavorites));
    }

    private bool Contains(RoomRow row) => IsOpen && _seen.TryGetValue((row.Address, row.AddressType), out var listed)
        && ReferenceEquals(listed, row);

    internal RoomChoice? ChoiceForClick(RoomRow row)
    {
        if (!Contains(row))
            return null;
        return _choice = new RoomChoice(row, _seen.Values.ToArray());
    }

    public void ToggleFavorite(RoomRow row)
    {
        if (Snapshot.Demo || !Contains(row))
            return;
        if (_seen.Values.Count(r => r.Address == row.Address) != 1)
        {
            Hint = "Favori inchangé : plusieurs annonces ont la même adresse.";
            return;
        }
        (row.IsFavorite ? Favorites : Rooms).Remove(row);
        row.IsFavorite = _settings.ToggleFavorite(new SavedRoom { Address = Protocol.FormatAddress(row.Address) });
        _settings.Save();
        (row.IsFavorite ? Favorites : Rooms).Add(row);
        OnPropertyChanged(nameof(HasFavorites));
    }
}
