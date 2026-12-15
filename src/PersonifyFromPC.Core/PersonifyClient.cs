using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;

namespace PersonifyFromPC.Core;

public enum LinkState
{
    /// <summary>Aucune connexion voulue (connexion libérée par l'utilisateur).</summary>
    Stopped,
    Connecting,
    Connected,
    /// <summary>Échec ou perte de connexion ; nouvelle tentative programmée.</summary>
    WaitingRetry,
}

public sealed record LinkStatus(LinkState State, string Message, DateTimeOffset? NextAttempt = null);

public sealed record WriteOutcome(bool Success, string Message)
{
    public static readonly WriteOutcome Ok = new(true, "Commande envoyée");
}

/// <summary>
/// Connexion à UN module, avec :
/// - reconnexion automatique (backoff 2 → 30 s) : le module n'accepte qu'une connexion à la fois,
///   donc l'échec est normal tant que le téléphone (app my Personify) est connecté ;
/// - lecture par polling des 3 tableaux live (les notifications ne sont pas fiables) ;
/// - écriture des commandes en write-without-response.
/// Les événements sont levés sur des threads du pool : l'interface doit re-dispatcher.
/// </summary>
public sealed class PersonifyClient : IAsyncDisposable
{
    public static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    private const string BusyHint =
        "Module injoignable. Il n'accepte qu'une connexion à la fois : si l'app my Personify est ouverte sur un téléphone à proximité, ferme-la. Nouvelle tentative automatique.";

    private readonly ulong _address;
    private readonly BluetoothAddressType? _addressType;
    private readonly SemaphoreSlim _gattLock = new(1, 1);
    private readonly object _signalGate = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private Link? _link;
    private TaskCompletionSource _wake = NewSignal();
    private TaskCompletionSource _lost = NewSignal();

    public PersonifyClient(ulong address, BluetoothAddressType? addressType = null)
    {
        _address = address;
        _addressType = addressType;
    }

    public ulong Address => _address;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);
    public LinkStatus Status { get; private set; } = new(LinkState.Stopped, "Déconnecté");
    public ModuleState? LastState { get; private set; }

    public event EventHandler<LinkStatus>? StatusChanged;
    public event EventHandler<ModuleState>? StateUpdated;

    /// <summary>Démarre la boucle connexion / polling / reconnexion (idempotent).</summary>
    public void Start()
    {
        if (_runTask is { IsCompleted: false })
            return;
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        _runTask = Task.Run(() => RunAsync(ct));
    }

    /// <summary>Coupe la connexion et arrête les tentatives : libère le module pour le téléphone.</summary>
    public async Task StopAsync()
    {
        var cts = _runCts;
        var task = _runTask;
        if (cts is null || task is null)
            return;
        cts.Cancel();
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error("Arrêt de la boucle de connexion", ex);
        }
        cts.Dispose();
        _runCts = null;
        _runTask = null;
        SetStatus(LinkState.Stopped, "Connexion libérée (le téléphone peut se connecter).");
    }

    /// <summary>Saute l'attente en cours et retente immédiatement.</summary>
    public void RetryNow()
    {
        lock (_signalGate)
            _wake.TrySetResult();
    }

    /// <summary>Relit l'état du module (sans attendre le prochain cycle de polling).</summary>
    public async Task<ModuleState?> RefreshAsync(CancellationToken ct = default)
    {
        var link = _link;
        return link is null ? null : await ReadStateAsync(link, ct).ConfigureAwait(false);
    }

    /// <summary>Écrit une valeur (bornée à la plage du point) sur le canal de commande.</summary>
    public Task<WriteOutcome> WriteAsync(ControlPoint point, float value, CancellationToken ct = default)
    {
        byte[] payload;
        try
        {
            payload = Protocol.EncodeCommand(point, value);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(new WriteOutcome(false, ex.Message));
        }
        return WritePayloadAsync(point, $"{point.Key}={point.Clamp(value)}", payload, ct);
    }

    /// <summary>Passe le point en mode Auto (consigne NaN, cahier des charges §5.3).</summary>
    public Task<WriteOutcome> WriteAutoAsync(ControlPoint point, CancellationToken ct = default)
    {
        byte[] payload;
        try
        {
            payload = Protocol.EncodeAuto(point);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(new WriteOutcome(false, ex.Message));
        }
        return WritePayloadAsync(point, $"{point.Key}=Auto", payload, ct);
    }

    private async Task<WriteOutcome> WritePayloadAsync(ControlPoint point, string description, byte[] payload, CancellationToken ct)
    {
        var link = _link;
        if (link is null)
            return new WriteOutcome(false, "Pas connecté au module.");

        await _gattLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(link, _link))
                return new WriteOutcome(false, "Connexion perdue.");
            var result = await link.Command
                .WriteValueWithResultAsync(payload.AsBuffer(), GattWriteOption.WriteWithoutResponse)
                .AsTask(ct).ConfigureAwait(false);
            Log.Info($"Écriture {description} [{Protocol.ToHex(payload)}] -> {result.Status}");
            if (result.Status != GattCommunicationStatus.Success)
            {
                Signal(ref _lost);
                return new WriteOutcome(false, DescribeStatus(result.Status));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Écriture {point.Key}", ex);
            Signal(ref _lost);
            return new WriteOutcome(false, "Échec de l'envoi de la commande.");
        }
        finally
        {
            _gattLock.Release();
        }

        // Relecture rapide pour refléter la valeur réellement prise en compte par le module.
        _ = Task.Run(async () =>
        {
            await Task.Delay(600).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        });
        return WriteOutcome.Ok;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SetStatus(LinkState.Connecting, attempt == 0 ? "Connexion au module…" : $"Connexion au module… (essai {attempt + 1})");

                string failure;
                TimeSpan delay;
                var connect = await TryConnectAsync(ct).ConfigureAwait(false);
                if (connect is null)
                {
                    attempt = 0;
                    SetStatus(LinkState.Connected, "Connecté");
                    await PollUntilLostAsync(ct).ConfigureAwait(false);
                    await TeardownAsync().ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                        break;
                    failure = "Connexion perdue (le téléphone a peut-être repris la main). Reconnexion automatique.";
                    delay = Backoff[0];
                    Log.Warn("Connexion perdue");
                }
                else
                {
                    await TeardownAsync().ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                        break;
                    failure = connect;
                    delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
                    attempt++;
                    Log.Warn($"Connexion impossible : {connect}");
                }

                SetStatus(LinkState.WaitingRetry, failure, DateTimeOffset.Now + delay);
                await WaitAsync(delay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await TeardownAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Renvoie null si connecté, sinon le message d'erreur à afficher.</summary>
    private async Task<string?> TryConnectAsync(CancellationToken ct)
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct).ConfigureAwait(false);
            if (adapter is null)
                return "Aucun adaptateur Bluetooth trouvé sur ce PC.";
            if (!adapter.IsLowEnergySupported)
                return "L'adaptateur Bluetooth ne prend pas en charge le Bluetooth Low Energy.";
            var radio = await adapter.GetRadioAsync().AsTask(ct).ConfigureAwait(false);
            if (radio is not null && radio.State != RadioState.On)
                return "Le Bluetooth du PC est désactivé. Active-le dans les paramètres Windows.";

            var device = _addressType is { } type
                ? await BluetoothLEDevice.FromBluetoothAddressAsync(_address, type).AsTask(ct).ConfigureAwait(false)
                : await BluetoothLEDevice.FromBluetoothAddressAsync(_address).AsTask(ct).ConfigureAwait(false);
            if (device is null)
                return "Module introuvable (hors de portée ?). Nouvelle tentative automatique.";

            var link = new Link(device);
            _link = link;
            device.ConnectionStatusChanged += OnConnectionStatusChanged;

            try
            {
                // Garde la liaison ouverte entre deux lectures (sinon Windows la coupe au bout de quelques secondes).
                link.Session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(ct).ConfigureAwait(false);
                if (link.Session is not null)
                    link.Session.MaintainConnection = true;
            }
            catch (Exception ex)
            {
                Log.Warn($"GattSession indisponible : {ex.Message}");
            }

            var commandService = await GetServiceAsync(device, Protocol.CommandService, ct).ConfigureAwait(false);
            if (commandService.Error is not null)
                return commandService.Error;
            link.Services.Add(commandService.Service!);

            var command = await GetCharacteristicAsync(commandService.Service!, Protocol.CommandCharacteristic, ct).ConfigureAwait(false);
            if (command.Error is not null)
                return command.Error;
            link.Command = command.Characteristic!;

            var liveService = await GetServiceAsync(device, Protocol.LiveDataService, ct).ConfigureAwait(false);
            if (liveService.Error is not null)
                return liveService.Error;
            link.Services.Add(liveService.Service!);

            foreach (var uuid in Protocol.LiveArrays)
            {
                var characteristic = await GetCharacteristicAsync(liveService.Service!, uuid, ct).ConfigureAwait(false);
                if (characteristic.Error is not null)
                    return characteristic.Error;
                link.LiveArrays[uuid] = characteristic.Characteristic!;
            }

            var state = await ReadStateAsync(link, ct).ConfigureAwait(false);
            if (state is null)
                return BusyHint;

            Log.Info($"Connecté à {Protocol.FormatAddress(_address)} ({device.Name})");
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "Annulé.";
        }
        catch (Exception ex)
        {
            Log.Error("Connexion", ex);
            return $"Erreur Bluetooth : {ex.Message}";
        }
    }

    private async Task PollUntilLostAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            Task lost;
            lock (_signalGate)
                lost = _lost.Task;

            await Task.WhenAny(Task.Delay(PollInterval, ct), lost).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;
            if (lost.IsCompleted)
            {
                lock (_signalGate)
                    _lost = NewSignal();
            }

            var link = _link;
            if (link is null)
                return;
            var state = await ReadStateAsync(link, ct).ConfigureAwait(false);
            if (state is null)
            {
                if (++failures >= 2)
                    return;
            }
            else
            {
                failures = 0;
            }
        }
    }

    private async Task<ModuleState?> ReadStateAsync(Link link, CancellationToken ct)
    {
        try
        {
            await _gattLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            if (link.Disposed)
                return null;
            var temperature = await ReadArrayAsync(link, Protocol.TemperatureArray, ct).ConfigureAwait(false);
            var light = await ReadArrayAsync(link, Protocol.LightArray, ct).ConfigureAwait(false);
            var blind = await ReadArrayAsync(link, Protocol.BlindArray, ct).ConfigureAwait(false);
            if (temperature is null || light is null || blind is null)
                return null;
            var state = ModuleState.FromArrays(temperature, light, blind);
            LastState = state;
            StateUpdated?.Invoke(this, state);
            return state;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Lecture : {ex.Message}");
            return null;
        }
        finally
        {
            _gattLock.Release();
        }
    }

    private static async Task<byte[]?> ReadArrayAsync(Link link, Guid uuid, CancellationToken ct)
    {
        var result = await link.LiveArrays[uuid].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        if (result.Status != GattCommunicationStatus.Success)
        {
            Log.Warn($"Lecture {uuid} : {result.Status}");
            return null;
        }
        return result.Value.ToArray();
    }

    private static async Task<(GattDeviceService? Service, string? Error)> GetServiceAsync(BluetoothLEDevice device, Guid uuid, CancellationToken ct)
    {
        var result = await device.GetGattServicesForUuidAsync(uuid, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        Log.Info($"Service {uuid} : {result.Status} ({result.Services?.Count ?? 0}) proto={result.ProtocolError}");
        if (result.Status != GattCommunicationStatus.Success)
            return (null, DescribeStatus(result.Status));
        if (result.Services is not { Count: > 0 } services)
            return (null, "Ce module n'expose pas le service attendu (est-ce bien un module Personify ?).");

        var service = services[0];
        // Sans ouverture explicite, Windows renvoie souvent AccessDenied sur les caractéristiques.
        var open = await service.OpenAsync(GattSharingMode.SharedReadAndWrite).AsTask(ct).ConfigureAwait(false);
        Log.Info($"Ouverture service {uuid} : {open}");
        if (open == GattOpenStatus.SharingViolation)
        {
            service.Dispose();
            return (null, "Le module est déjà utilisé par un autre programme sur ce PC (ex. un ancien prototype Python). Ferme-le : reconnexion automatique ensuite.");
        }
        return (service, null);
    }

    private static async Task<(GattCharacteristic? Characteristic, string? Error)> GetCharacteristicAsync(GattDeviceService service, Guid uuid, CancellationToken ct)
    {
        var result = await service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        Log.Info($"Caractéristique {uuid} : {result.Status} ({result.Characteristics?.Count ?? 0}) proto={result.ProtocolError}");
        if (result.Status == GattCommunicationStatus.AccessDenied)
        {
            result = await service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Cached).AsTask(ct).ConfigureAwait(false);
            Log.Info($"Caractéristique {uuid} (cache) : {result.Status} ({result.Characteristics?.Count ?? 0})");
        }
        if (result.Status != GattCommunicationStatus.Success)
            return (null, DescribeStatus(result.Status));
        if (result.Characteristics is not { Count: > 0 } characteristics)
            return (null, "Caractéristique attendue absente sur ce module.");
        return (characteristics[0], null);
    }

    public static string DescribeStatus(GattCommunicationStatus status) => status switch
    {
        GattCommunicationStatus.Unreachable => BusyHint,
        GattCommunicationStatus.AccessDenied => "Accès refusé par le module.",
        GattCommunicationStatus.ProtocolError => "Erreur de protocole Bluetooth.",
        _ => $"Erreur Bluetooth ({status}).",
    };

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        Log.Info($"Statut de liaison : {sender.ConnectionStatus}");
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
            Signal(ref _lost);
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        Task wake;
        lock (_signalGate)
        {
            _wake = NewSignal();
            wake = _wake.Task;
        }
        await Task.WhenAny(Task.Delay(delay, ct), wake).ConfigureAwait(false);
    }

    private async Task TeardownAsync()
    {
        var link = _link;
        if (link is null)
            return;
        await _gattLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _link = null;
            link.Device.ConnectionStatusChanged -= OnConnectionStatusChanged;
            link.Dispose();
        }
        finally
        {
            _gattLock.Release();
        }
    }

    private void Signal(ref TaskCompletionSource signal)
    {
        lock (_signalGate)
            signal.TrySetResult();
    }

    private void SetStatus(LinkState state, string message, DateTimeOffset? nextAttempt = null)
    {
        Status = new LinkStatus(state, message, nextAttempt);
        StatusChanged?.Invoke(this, Status);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gattLock.Dispose();
    }

    /// <summary>Objets WinRT d'une connexion ; tout libérer est nécessaire pour rendre la main au téléphone.</summary>
    private sealed class Link(BluetoothLEDevice device) : IDisposable
    {
        public BluetoothLEDevice Device { get; } = device;
        public GattSession? Session { get; set; }
        public List<GattDeviceService> Services { get; } = [];
        public GattCharacteristic Command { get; set; } = null!;
        public Dictionary<Guid, GattCharacteristic> LiveArrays { get; } = [];
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            if (Disposed)
                return;
            Disposed = true;
            try
            {
                if (Session is not null)
                {
                    Session.MaintainConnection = false;
                    Session.Dispose();
                }
            }
            catch { /* au mieux */ }
            foreach (var service in Services)
            {
                try { service.Dispose(); } catch { /* au mieux */ }
            }
            try { Device.Dispose(); } catch { /* au mieux */ }
        }
    }
}
