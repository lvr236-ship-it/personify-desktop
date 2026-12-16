using System.Collections.ObjectModel;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

public sealed class RoomRow : ObservableObject
{
    private bool _isFavorite;

    internal RoomRow(ConfirmedRoom target) =>
        (Target, Name, Address) = (target, target.Name, Protocol.FormatAddress(target.Address));

    // Les lignes de démo ne portent aucun endpoint et ne peuvent pas lancer de client.
    internal RoomRow(DiscoveredModule demo) => (Name, Address) = (demo.DisplayName, demo.AddressText);

    public ConfirmedRoom? Target { get; }
    public string Name { get; }
    public string Address { get; }
    public bool IsFavorite { get => _isFavorite; internal set => SetProperty(ref _isFavorite, value); }
    public bool IsCurrent { get; internal set; }
}

public sealed class RoomMenuViewModel(AppSettings settings, Func<string?> currentId) : ObservableObject
{
    private CancellationTokenSource? _loading;
    private string _hint = "";
    private bool _isOpen;

    public ObservableCollection<RoomRow> Favorites { get; } = [];
    public ObservableCollection<RoomRow> Rooms { get; } = [];
    public bool HasFavorites => Favorites.Count > 0;
    public string Hint { get => _hint; private set => SetProperty(ref _hint, value); }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (!SetProperty(ref _isOpen, value))
                return;
            _loading?.Cancel();
            Favorites.Clear();
            Rooms.Clear();
            OnPropertyChanged(nameof(HasFavorites));
            if (value)
                _ = LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        using var request = new CancellationTokenSource();
        _loading = request;
        Hint = "Lecture des associations Windows…";
        try
        {
            IEnumerable<RoomRow> rows = Snapshot.Demo
                ? DemoData.Nearby().Select(m => new RoomRow(m))
                : (await RoomInventory.ListAsync(request.Token)).Select(r => new RoomRow(r));
            if (request.IsCancellationRequested)
                return;
            foreach (var row in rows)
            {
                row.IsFavorite = settings.IsFavorite(row.Address);
                row.IsCurrent = row.Target is { } target &&
                    string.Equals(target.EndpointId, currentId(), StringComparison.OrdinalIgnoreCase);
                (row.IsFavorite ? Favorites : Rooms).Add(row);
            }
            Hint = Rooms.Count + Favorites.Count == 0
                ? "Aucune salle vérifiable. Vérifie l’association Windows, son nom unique et sa protection." : "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                Rooms.Clear();
                Favorites.Clear();
                Hint = "Inventaire indisponible. Ferme puis rouvre le menu pour réessayer.";
                Log.Error("Inventaire des salles", ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_loading, request))
                _loading = null;
            OnPropertyChanged(nameof(HasFavorites));
        }
    }

    public void ToggleFavorite(RoomRow row)
    {
        if (!IsOpen || Snapshot.Demo || row.Target is null || !(Favorites.Remove(row) || Rooms.Remove(row)))
            return;
        row.IsFavorite = settings.ToggleFavorite(new SavedRoom { Address = row.Address });
        settings.Save();
        (row.IsFavorite ? Favorites : Rooms).Add(row);
        OnPropertyChanged(nameof(HasFavorites));
    }
}
