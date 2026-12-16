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
    internal int LabelVersion { get; private set; }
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
            LabelVersion++;
            OnPropertyChanged(nameof(Name));
        }
    }

    private static string? ReadLabel(string? name)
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

public sealed class RoomMenuViewModel : ObservableObject
{
    private const string Searching = "Recherche de salles Personify à proximité…";
    private static readonly StringComparer SimilarLabels = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols);
    private readonly AppSettings _settings;
    private readonly Func<Action<DiscoveredModule>, Action<string>, IDisposable> _startScan;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ConfirmedRoom>>> _inventory;
    private readonly Dictionary<(ulong, BluetoothAddressType), RoomRow> _seen = [];
    private IDisposable? _scan;
    private CancellationTokenSource? _choice;
    private int _session;
    private string _hint = "";
    private bool _isOpen;

    internal RoomMenuViewModel(AppSettings settings, Dispatcher dispatcher)
        : this(settings, (seen, failed) => StartScanner(dispatcher, seen, failed), RoomInventory.ListAsync) { }

    internal RoomMenuViewModel(AppSettings settings, Func<Action<DiscoveredModule>, Action<string>, IDisposable> startScan,
        Func<CancellationToken, Task<IReadOnlyList<ConfirmedRoom>>> inventory) =>
        (_settings, _startScan, _inventory) = (settings, startScan, inventory);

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
                _choice?.Cancel();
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
            return;
        }
        var row = new RoomRow(module) { IsFavorite = _settings.IsFavorite(module.AddressText) };
        _seen.Add(key, row);
        (row.IsFavorite ? Favorites : Rooms).Add(row);
        if (Hint == Searching)
            Hint = "Choisissez une salle pour vérifier son association Windows.";
        OnPropertyChanged(nameof(HasFavorites));
    }

    private bool Contains(RoomRow row) => IsOpen && _seen.TryGetValue((row.Address, row.AddressType), out var listed)
        && ReferenceEquals(listed, row);

    private string? IdentificationIssue(RoomRow row)
    {
        if (row.Label is null)
            return "Sélection impossible : la salle n’annonce pas de nom lisible.";
        if (_seen.Values.Any(other => !ReferenceEquals(other, row)
                && (other.Address == row.Address || SimilarLabels.Equals(other.Label, row.Label))))
            return "Sélection impossible : plusieurs annonces ont la même adresse ou des noms trop semblables.";
        return null;
    }

    internal async Task SelectOnClickAsync(RoomRow row, Func<ConfirmedRoom, Task> choose)
    {
        if (Snapshot.Demo || !Contains(row))
            return;
        _choice?.Cancel();
        if (IdentificationIssue(row) is { } issue)
        {
            Hint = issue;
            return;
        }

        var labelVersion = row.LabelVersion;
        using var request = new CancellationTokenSource();
        _choice = request;
        Hint = "Vérification de l’association Windows…";
        ConfirmedRoom target;
        try
        {
            var inventory = await _inventory(request.Token);
            if (request.IsCancellationRequested || !Contains(row))
                return;
            var change = IdentificationIssue(row);
            if (change is not null || row.LabelVersion != labelVersion)
            {
                Hint = change ?? "Le nom de la salle a changé pendant la vérification.";
                return;
            }
            // L’adresse corrèle la ligne ; seul l’inventaire fournit l’objet accepté par le client.
            var matches = inventory.Where(r => r.Address == row.Address).Take(2).ToArray();
            if (matches.Length != 1)
            {
                Hint = "Aucune association Windows authentifiée et non ambiguë ne correspond à cette salle.";
                return;
            }
            if (!string.Equals(matches[0].Name, row.Label, StringComparison.OrdinalIgnoreCase))
            {
                Hint = "Le nom annoncé ne correspond pas au nom de la salle dans l’association Windows.";
                return;
            }
            target = matches[0];
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception)
        {
            if (!request.IsCancellationRequested)
                Hint = "Inventaire Windows indisponible : l’association de cette salle n’a pas pu être vérifiée.";
            return;
        }
        finally
        {
            if (ReferenceEquals(_choice, request))
                _choice = null;
        }
        await choose(target);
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
