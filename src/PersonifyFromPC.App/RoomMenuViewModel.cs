using System.Collections.ObjectModel;
using System.Windows.Threading;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

/// <summary>Une ligne du menu des pièces.</summary>
public sealed class RoomRow : ObservableObject
{
    private bool _isFavorite;
    private bool _isDetected;
    private bool _isCurrent;
    private short _rssi;
    private string? _name;

    public RoomRow(SavedRoom room)
    {
        Room = room;
        _name = room.Name;
    }

    public SavedRoom Room { get; }
    public string Address => Room.Address;
    public string AddressHint => Protocol.TryParseAddress(Address, out var value)
        ? $"Adresse annoncée · …{Protocol.FormatAddress(value)[^5..]}" : "Adresse inconnue";
    public string Name => string.IsNullOrWhiteSpace(_name) ? "Module sans nom" : _name!;

    public bool IsFavorite { get => _isFavorite; set => SetProperty(ref _isFavorite, value); }
    public bool IsCurrent { get => _isCurrent; set => SetProperty(ref _isCurrent, value); }

    public bool IsDetected
    {
        get => _isDetected;
        set
        {
            if (SetProperty(ref _isDetected, value))
                OnPropertiesChanged(nameof(Bars), nameof(StatusHint));
        }
    }

    /// <summary>0 = non détecté, 1 à 4 = force du signal.</summary>
    public int Bars => !_isDetected ? 0 : _rssi >= -60 ? 4 : _rssi >= -70 ? 3 : _rssi >= -82 ? 2 : 1;

    public string StatusHint => _isDetected ? "" : "non détecté";

    public void Seen(DiscoveredModule module)
    {
        _rssi = module.Rssi;
        if (!string.IsNullOrWhiteSpace(module.Name) && module.Name != _name)
        {
            _name = module.Name;
            Room.Name = module.Name;
            OnPropertyChanged(nameof(Name));
        }
        Room.AddressType = module.AddressType.ToString();
        IsDetected = true;
        OnPropertyChanged(nameof(Bars));
    }
}

/// <summary>
/// Menu déroulant des pièces : favoris en tête (grisés s'ils ne sont pas détectés),
/// puis les modules à proximité. Le scan BLE ne tourne que pendant que le menu est ouvert.
/// </summary>
public sealed class RoomMenuViewModel : ObservableObject
{
    private static readonly TimeSpan NothingFoundAfter = TimeSpan.FromSeconds(12);

    private readonly AppSettings _settings;
    private readonly Func<string?> _currentAddress;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private DeviceScanner? _scanner;
    private DateTime _startedAt;
    private string? _error;
    private bool _isOpen;

    public RoomMenuViewModel(AppSettings settings, Func<string?> currentAddress)
    {
        _settings = settings;
        _currentAddress = currentAddress;
        _refresh.Tick += (_, _) => Refresh();
    }

    public ObservableCollection<RoomRow> Favorites { get; } = [];
    public ObservableCollection<RoomRow> Nearby { get; } = [];

    public bool HasFavorites => Favorites.Count > 0;

    public string NearbyHint => Nearby.Count > 0 ? ""
        : _error ?? (DateTime.UtcNow - _startedAt > NothingFoundAfter
            ? "Aucun autre module détecté. Bluetooth activé ? À portée ?"
            : "Recherche…");

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (!SetProperty(ref _isOpen, value))
                return;
            if (value)
                Open();
            else
                Close();
        }
    }

    public void ToggleFavorite(RoomRow row)
    {
        row.IsFavorite = _settings.ToggleFavorite(row.Room);
        _settings.Save();
        if (row.IsFavorite)
        {
            Nearby.Remove(row);
            Favorites.Add(row);
        }
        else
        {
            Favorites.Remove(row);
            if (row.IsDetected)
                InsertNearby(row);
        }
        OnPropertiesChanged(nameof(HasFavorites), nameof(NearbyHint));
    }

    private void Open()
    {
        Favorites.Clear();
        Nearby.Clear();
        var current = _currentAddress();
        foreach (var favorite in _settings.Favorites)
            Favorites.Add(new RoomRow(favorite) { IsFavorite = true, IsCurrent = Same(favorite.Address, current) });

        _error = null;
        _startedAt = DateTime.UtcNow;
        if (Snapshot.Demo)
        {
            Apply(DemoData.Nearby());
            OnPropertiesChanged(nameof(HasFavorites), nameof(NearbyHint));
            return;
        }
        _scanner = new DeviceScanner();
        _scanner.Failed += (_, message) => Dispatch(() => { _error = message; OnPropertyChanged(nameof(NearbyHint)); });
        try
        {
            _scanner.Start();
        }
        catch (Exception ex)
        {
            Log.Error("Démarrage du scan", ex);
            _error = "Impossible de lancer le scan Bluetooth. Le Bluetooth est-il activé ?";
        }
        _refresh.Start();
        OnPropertiesChanged(nameof(HasFavorites), nameof(NearbyHint));
    }

    private void Close()
    {
        _refresh.Stop();
        _scanner?.Dispose();
        _scanner = null;
    }

    private void Refresh()
    {
        if (_scanner is not null)
            Apply(_scanner.Snapshot());
    }

    private void Apply(IEnumerable<DiscoveredModule> modules)
    {
        var current = _currentAddress();
        foreach (var module in modules)
        {
            var address = module.AddressText;
            var row = Favorites.FirstOrDefault(r => Same(r.Address, address))
                      ?? Nearby.FirstOrDefault(r => Same(r.Address, address));
            if (row is null)
            {
                row = new RoomRow(SavedRoom.From(module)) { IsCurrent = Same(address, current) };
                row.Seen(module);
                InsertNearby(row);
            }
            else
            {
                row.Seen(module);
            }
        }
        OnPropertyChanged(nameof(NearbyHint));
    }

    /// <summary>Ordre stable par adresse ; le signal n'indique pas la salle à sélectionner.</summary>
    private void InsertNearby(RoomRow row)
    {
        var index = 0;
        while (index < Nearby.Count && string.CompareOrdinal(Nearby[index].Address, row.Address) < 0)
            index++;
        Nearby.Insert(index, row);
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Dispatch(Action action) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(action);
}
