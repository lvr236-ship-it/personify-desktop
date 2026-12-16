using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace PersonifyFromPC.Core;

/// <summary>Module repéré au scan. <see cref="Name"/> est le nom publicitaire BLE (= nom de la pièce).</summary>
public sealed record DiscoveredModule(
    ulong Address,
    BluetoothAddressType AddressType,
    string? Name,
    short Rssi,
    DateTimeOffset LastSeen)
{
    public string AddressText => Protocol.FormatAddress(Address);
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "(nom inconnu)" : Name!;
}

/// <summary>
/// Scan BLE actif filtré sur la signature du produit : un UUID de service en ...00137e5a8eef
/// et/ou le manufacturer ID 0x0346. Le nom arrive parfois dans une réponse de scan séparée,
/// d'où le suivi des noms et des correspondances par adresse.
/// </summary>
public sealed class DeviceScanner : IDisposable
{
    private readonly BluetoothLEAdvertisementWatcher _watcher;
    private readonly object _gate = new();
    private readonly HashSet<ulong> _matches = [];
    private readonly Dictionary<ulong, string> _names = [];
    private readonly Dictionary<ulong, DiscoveredModule> _modules = [];

    /// <summary>Levé (sur un thread du pool) à chaque annonce d'un module reconnu.</summary>
    public event EventHandler<DiscoveredModule>? ModuleSeen;

    /// <summary>Levé si le scan s'arrête sur une erreur (Bluetooth coupé, etc.).</summary>
    public event EventHandler<string>? Failed;

    public DeviceScanner()
    {
        _watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        _watcher.Received += OnReceived;
        _watcher.Stopped += OnStopped;
    }

    public bool IsRunning => _watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started;

    public IReadOnlyList<DiscoveredModule> Snapshot()
    {
        lock (_gate)
            return _modules.Values.OrderByDescending(m => m.Rssi).ToList();
    }

    public void Start()
    {
        if (IsRunning)
            return;
        Log.Info("Scan BLE démarré");
        _watcher.Start();
    }

    public void Stop()
    {
        if (_watcher.Status is BluetoothLEAdvertisementWatcherStatus.Started or BluetoothLEAdvertisementWatcherStatus.Created)
            _watcher.Stop();
    }

    /// <summary>Scan bloquant pendant une durée donnée (utilisé par l'outil en ligne de commande).</summary>
    public static async Task<IReadOnlyList<DiscoveredModule>> ScanAsync(TimeSpan duration, CancellationToken ct = default)
    {
        using var scanner = new DeviceScanner();
        string? error = null;
        scanner.Failed += (_, message) => error = message;
        scanner.Start();
        try
        {
            await Task.Delay(duration, ct);
        }
        catch (OperationCanceledException)
        {
        }
        scanner.Stop();
        if (error is not null && scanner.Snapshot().Count == 0)
            throw new InvalidOperationException(error);
        return scanner.Snapshot();
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        var ad = args.Advertisement;
        var address = args.BluetoothAddress;
        var match = ad.ServiceUuids.Any(Protocol.IsProductUuid)
                    || ad.ManufacturerData.Any(m => m.CompanyId == Protocol.ManufacturerId);

        DiscoveredModule module;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(ad.LocalName))
                _names[address] = ad.LocalName.Trim();
            if (match)
                _matches.Add(address);
            if (!_matches.Contains(address))
                return;
            _names.TryGetValue(address, out var name);
            module = new DiscoveredModule(address, args.BluetoothAddressType, name, args.RawSignalStrengthInDBm, args.Timestamp);
            _modules[address] = module;
        }
        ModuleSeen?.Invoke(this, module);
    }

    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        if (args.Error == BluetoothError.Success)
            return;
        var message = DescribeError(args.Error);
        Log.Warn($"Scan BLE interrompu : {args.Error}");
        Failed?.Invoke(this, message);
    }

    public static string DescribeError(BluetoothError error) => error switch
    {
        BluetoothError.RadioNotAvailable => "Le Bluetooth du PC est désactivé ou indisponible.",
        BluetoothError.DisabledByUser => "Le Bluetooth est désactivé dans les paramètres Windows.",
        BluetoothError.DisabledByPolicy => "Le Bluetooth est bloqué par une stratégie Windows.",
        BluetoothError.ResourceInUse => "L'adaptateur Bluetooth est occupé, réessaie dans un instant.",
        BluetoothError.NotSupported => "Cet adaptateur ne prend pas en charge le Bluetooth Low Energy.",
        _ => $"Scan interrompu ({error}).",
    };

    public void Dispose()
    {
        _watcher.Received -= OnReceived;
        _watcher.Stopped -= OnStopped;
        try { Stop(); } catch { /* déjà arrêté */ }
    }
}
