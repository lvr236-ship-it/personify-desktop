using System.Runtime.InteropServices.WindowsRuntime;
using System.Security;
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
    /// <summary>Identité ou protection non vérifiée. Aucune nouvelle tentative automatique.</summary>
    Blocked,
}

public sealed record LinkStatus(LinkState State, string Message, DateTimeOffset? NextAttempt = null);

public sealed record WriteOutcome(bool Success, string Message)
{
    public static readonly WriteOutcome Ok = new(true, "Commande envoyée");
}

public interface IRoomConnection : IAsyncDisposable
{
    event EventHandler<LinkStatus>? StatusChanged;
    event EventHandler<ModuleState>? StateUpdated;
    void Start();
    void RetryNow();
    Func<ControlPoint, float?, Task<WriteOutcome>>? CaptureWriter();
}

// Sérialiser la révocation avec le seul instant irréversible : la remise de l'opération à Windows.
internal sealed class DispatchGate
{
    private readonly object _gate = new();
    private bool _revoked;
    internal void Revoke() { lock (_gate) _revoked = true; }
    internal T? Begin<T>(Func<T?> submit) where T : class
    {
        lock (_gate) return _revoked ? null : submit();
    }
}

/// <summary>
/// Connexion à UN module, avec :
/// - reconnexion automatique (backoff 2 → 30 s) : le module n'accepte qu'une connexion à la fois,
///   donc l'échec est normal tant que le téléphone (app my Personify) est connecté ;
/// - lecture par polling des 3 tableaux live (les notifications ne sont pas fiables) ;
/// - écriture des commandes en write-without-response.
/// Les événements sont levés sur des threads du pool : l'interface doit re-dispatcher.
/// </summary>
public sealed class PersonifyClient : IRoomConnection
{
    public static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    private const string BusyHint =
        "Module injoignable. Il n'accepte qu'une connexion à la fois : si l'app my Personify est ouverte sur un téléphone à proximité, ferme-la. Nouvelle tentative automatique.";

    private readonly ConfirmedRoom _room;
    private readonly SemaphoreSlim _gattLock = new(1, 1);
    private readonly object _signalGate = new();
    private readonly DispatchGate _dispatch = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private int _started;
    private volatile Link? _link;
    private TaskCompletionSource _wake = NewSignal();

    public PersonifyClient(ConfirmedRoom room) =>
        _room = room ?? throw new ArgumentNullException(nameof(room));

    public ulong Address => _room.Address;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);
    public LinkStatus Status { get; private set; } = new(LinkState.Stopped, "Déconnecté");
    public ModuleState? LastState { get; private set; }

    public event EventHandler<LinkStatus>? StatusChanged;
    public event EventHandler<ModuleState>? StateUpdated;

    /// <summary>Démarre la boucle connexion / polling / reconnexion (idempotent).</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        _runTask = Task.Run(() => RunAsync(ct));
    }

    /// <summary>Coupe la connexion et arrête les tentatives : libère le module pour le téléphone.</summary>
    public async Task StopAsync()
    {
        _dispatch.Revoke();
        Interlocked.Exchange(ref _started, 1);
        var cts = _runCts;
        var task = _runTask;
        if (cts is null || task is null)
            return;
        await cts.CancelAsync().ConfigureAwait(false);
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
        if (link is null)
            return null;
        try { return await ReadStateAsync(link, ct).ConfigureAwait(false); }
        catch (SecurityException ex)
        {
            link.Ended.TrySetResult(ex.Message);
            return null;
        }
    }

    /// <summary>Écrit une valeur (bornée à la plage du point) sur le canal de commande.</summary>
    public Task<WriteOutcome> WriteAsync(ControlPoint point, float value, CancellationToken ct = default) =>
        WriteAsync(_link, point, value, ct);

    public Func<ControlPoint, float?, Task<WriteOutcome>>? CaptureWriter()
    {
        var link = _link;
        if (link is null || link.Ended.Task.IsCompleted || link.Lifetime.IsCancellationRequested) return null;
        return (point, value) => value.HasValue ? WriteAsync(link, point, value.Value, default)
            : WriteAutoAsync(link, point, default);
    }

    private Task<WriteOutcome> WriteAsync(Link? link, ControlPoint point, float value, CancellationToken ct)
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
        return WritePayloadAsync(link, point, $"{point.Key}={point.Clamp(value)}", payload, ct);
    }

    /// <summary>Passe le point en mode Auto (consigne NaN, cahier des charges §5.3).</summary>
    public Task<WriteOutcome> WriteAutoAsync(ControlPoint point, CancellationToken ct = default) =>
        WriteAutoAsync(_link, point, ct);

    private Task<WriteOutcome> WriteAutoAsync(Link? link, ControlPoint point, CancellationToken ct)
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
        return WritePayloadAsync(link, point, $"{point.Key}=Auto", payload, ct);
    }

    private async Task<WriteOutcome> WritePayloadAsync(Link? link, ControlPoint point, string description, byte[] payload, CancellationToken ct)
    {
        if (link is null)
            return new WriteOutcome(false, "Pas connecté au module.");

        await _gattLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!CanUse(link))
                return new WriteOutcome(false, "Connexion libérée ou perdue.");
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, link.Lifetime);
            ct = lifetime.Token;
            await RoomInventory.RevalidateAsync(_room, ct).ConfigureAwait(false);
            RequireSameDevice(link.Device);
            RequireProtectedCommand(link.Command);
            var operation = _dispatch.Begin(() => !CanUse(link) || ct.IsCancellationRequested ? null
                : link.Command.WriteValueWithResultAsync(payload.AsBuffer(), GattWriteOption.WriteWithoutResponse));
            if (operation is null)
                return new WriteOutcome(false, "Connexion libérée ou perdue.");
            var result = await operation.AsTask(ct).ConfigureAwait(false);
            Log.Info($"Écriture {description} [{Protocol.ToHex(payload)}] -> {result.Status}");
            if (result.Status != GattCommunicationStatus.Success)
            {
                if (result.Status != GattCommunicationStatus.Unreachable)
                    throw new SecurityException($"Commande protégée refusée ({result.Status}).");
                link.Ended.TrySetResult(null);
                return new WriteOutcome(false, DescribeStatus(result.Status));
            }
        }
        catch (OperationCanceledException) when (link.Lifetime.IsCancellationRequested)
        {
            return new WriteOutcome(false, "Connexion libérée.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Écriture {point.Key}", ex);
            var reason = $"Envoi bloqué : {ex.Message}";
            link.Ended.TrySetResult(reason);
            return new WriteOutcome(false, reason);
        }
        finally
        {
            _gattLock.Release();
        }

        // Relecture rapide pour refléter la valeur réellement prise en compte par le module.
        _ = Task.Run(async () =>
        {
            await Task.Delay(600).ConfigureAwait(false);
            if (ReferenceEquals(link, _link) && !link.Lifetime.IsCancellationRequested)
            {
                try { await ReadStateAsync(link, link.Lifetime).ConfigureAwait(false); }
                catch (SecurityException ex) { link.Ended.TrySetResult(ex.Message); }
            }
        });
        return WriteOutcome.Ok;
    }

    private bool CanUse(Link link) => ReferenceEquals(link, _link) && !link.Ended.Task.IsCompleted
        && !link.Lifetime.IsCancellationRequested && link.Device.ConnectionStatus == BluetoothConnectionStatus.Connected;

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
        catch (SecurityException ex)
        {
            Log.Warn(ex.Message);
            SetStatus(LinkState.Blocked, ex.Message);
        }
        finally
        {
            await TeardownAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Renvoie null si connecté, sinon le message d'erreur à afficher.</summary>
    private async Task<string?> TryConnectAsync(CancellationToken ct)
    {
        Link? pending = null;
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

            await RoomInventory.RevalidateAsync(_room, ct).ConfigureAwait(false);
            var opening = _dispatch.Begin(() => ct.IsCancellationRequested ? null : BluetoothLEDevice.FromIdAsync(_room.EndpointId));
            if (opening is null)
                return "Annulé.";
            var device = await opening.AsTask(ct).ConfigureAwait(false);
            if (device is null)
                return "Module introuvable (hors de portée ?). Nouvelle tentative automatique.";

            var link = pending = new Link(device, ct);
            RequireSameDevice(device);

            var commandService = await GetServiceAsync(device, Protocol.CommandService, ct).ConfigureAwait(false);
            if (commandService.Error is not null)
                return commandService.Error;
            link.Services.Add(commandService.Service!);

            var command = await GetCharacteristicAsync(commandService.Service!, Protocol.CommandCharacteristic, ct).ConfigureAwait(false);
            if (command.Error is not null)
                return command.Error;
            link.Command = Protect(command.Characteristic!);
            RequireProtectedCommand(link.Command);

            var liveService = await GetServiceAsync(device, Protocol.LiveDataService, ct).ConfigureAwait(false);
            if (liveService.Error is not null)
                return liveService.Error;
            link.Services.Add(liveService.Service!);

            foreach (var uuid in Protocol.LiveArrays)
            {
                var characteristic = await GetCharacteristicAsync(liveService.Service!, uuid, ct).ConfigureAwait(false);
                if (characteristic.Error is not null)
                    return characteristic.Error;
                link.LiveArrays[uuid] = Protect(characteristic.Characteristic!);
            }

            var state = await ReadStateAsync(link, ct).ConfigureAwait(false);
            if (state is null)
                return BusyHint;

            ct.ThrowIfCancellationRequested();
            Log.Info("Connexion authentifiée établie.");
            _link = link; // Ne rendre la liaison accessible aux commandes qu'après toutes les vérifications.
            pending = null;
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "Annulé.";
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SecurityException("Windows refuse la connexion protégée à cette salle.", ex);
        }
        catch (Exception ex) when (ex is not SecurityException)
        {
            Log.Error("Connexion", ex);
            return $"Erreur Bluetooth : {ex.Message}";
        }
        finally
        {
            pending?.Dispose();
        }
    }

    private void RequireSameDevice(BluetoothLEDevice device)
    {
        try
        {
            var pairing = device.DeviceInformation.Pairing;
            if (_room.AcceptsPeer(device.DeviceId, device.BluetoothAddress, pairing.IsPaired, pairing.ProtectionLevel))
                return;
        }
        catch (Exception ex)
        {
            throw new SecurityException("Impossible de vérifier l’identité de l’appareil connecté.", ex);
        }
        throw new SecurityException("L’appareil ne correspond pas à l’association authentifiée de cette salle.");
    }

    private static GattCharacteristic Protect(GattCharacteristic characteristic)
    {
        try
        {
            characteristic.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
            if (characteristic.ProtectionLevel == GattProtectionLevel.EncryptionAndAuthenticationRequired)
                return characteristic;
        }
        catch (Exception ex)
        {
            throw new SecurityException("Impossible d’exiger le chiffrement et l’authentification GATT.", ex);
        }
        throw new SecurityException("Protection GATT chiffrée et authentifiée indisponible.");
    }

    private static void RequireProtectedCommand(GattCharacteristic command)
    {
        if (!ConfirmedRoom.AcceptsCommand(command.CharacteristicProperties, command.ProtectionLevel))
            throw new SecurityException("Canal de commande GATT chiffré et authentifié requis.");
    }

    private async Task PollUntilLostAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var link = _link;
            if (link is null)
                return;
            await Task.WhenAny(Task.Delay(PollInterval, ct), link.Ended.Task).ConfigureAwait(false);
            if (link.Ended.Task.IsCompleted)
            {
                if (await link.Ended.Task.ConfigureAwait(false) is { } reason)
                    throw new SecurityException(reason);
                return;
            }
            if (ct.IsCancellationRequested)
                return;
            var state = await ReadStateAsync(link, ct).ConfigureAwait(false);
            if (state is null)
            {
                if (++failures >= 2 && !link.Ended.Task.IsCompleted)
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
            if (link.Disposed || link.Lifetime.IsCancellationRequested || link.Ended.Task.IsCompleted)
                return null;
            var temperature = await ReadArrayAsync(link, Protocol.TemperatureArray, ct).ConfigureAwait(false);
            var light = await ReadArrayAsync(link, Protocol.LightArray, ct).ConfigureAwait(false);
            var blind = await ReadArrayAsync(link, Protocol.BlindArray, ct).ConfigureAwait(false);
            if (temperature is null || light is null || blind is null || link.Ended.Task.IsCompleted)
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
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            const string reason = "Lecture GATT authentifiée refusée.";
            link.Ended.TrySetResult(reason);
            throw new SecurityException(reason, ex);
        }
        catch (Exception ex) when (ex is not SecurityException)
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
            if (result.Status != GattCommunicationStatus.Unreachable)
                throw new SecurityException($"Lecture GATT protégée refusée ({result.Status}).");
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
        {
            if (result.Status == GattCommunicationStatus.Unreachable)
                return (null, BusyHint);
            throw new SecurityException($"Accès au service GATT refusé ({result.Status}).");
        }
        if (result.Services is not { Count: 1 } services)
        {
            if (result.Services is { } others)
                foreach (var other in others) other.Dispose();
            throw new SecurityException("Service GATT attendu absent ou ambigu.");
        }

        var service = services[0];
        // Sans ouverture explicite, Windows renvoie souvent AccessDenied sur les caractéristiques.
        var open = await service.OpenAsync(GattSharingMode.SharedReadAndWrite).AsTask(ct).ConfigureAwait(false);
        Log.Info($"Ouverture service {uuid} : {open}");
        if (open == GattOpenStatus.SharingViolation)
        {
            service.Dispose();
            return (null, "Le module est déjà utilisé par un autre programme sur ce PC (ex. un ancien prototype Python). Ferme-le : reconnexion automatique ensuite.");
        }
        if (open is not (GattOpenStatus.Success or GattOpenStatus.AlreadyOpened))
        {
            service.Dispose();
            throw new SecurityException($"Ouverture du service GATT refusée ({open}).");
        }
        return (service, null);
    }

    private static async Task<(GattCharacteristic? Characteristic, string? Error)> GetCharacteristicAsync(GattDeviceService service, Guid uuid, CancellationToken ct)
    {
        var result = await service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
        Log.Info($"Caractéristique {uuid} : {result.Status} ({result.Characteristics?.Count ?? 0}) proto={result.ProtocolError}");
        if (result.Status != GattCommunicationStatus.Success)
        {
            if (result.Status == GattCommunicationStatus.Unreachable)
                return (null, BusyHint);
            throw new SecurityException($"Accès à la caractéristique GATT refusé ({result.Status}).");
        }
        if (result.Characteristics is not { Count: 1 } characteristics)
            throw new SecurityException("Caractéristique GATT attendue absente ou ambiguë.");
        return (characteristics[0], null);
    }

    public static string DescribeStatus(GattCommunicationStatus status) => status switch
    {
        GattCommunicationStatus.Unreachable => BusyHint,
        GattCommunicationStatus.AccessDenied => "Accès refusé par le module.",
        GattCommunicationStatus.ProtocolError => "Erreur de protocole Bluetooth.",
        _ => $"Erreur Bluetooth ({status}).",
    };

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
            link.Dispose();
        }
        finally
        {
            _gattLock.Release();
        }
    }

    private void SetStatus(LinkState state, string message, DateTimeOffset? nextAttempt = null)
    {
        Status = new LinkStatus(state, message, nextAttempt);
        StatusChanged?.Invoke(this, Status);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Des opérations précédemment mises en file peuvent encore relâcher le sémaphore managé.
    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Objets WinRT d'une connexion ; tout libérer est nécessaire pour rendre la main au téléphone.</summary>
    private sealed class Link : IDisposable
    {
        public Link(BluetoothLEDevice device, CancellationToken lifetime)
        {
            Device = device;
            Lifetime = lifetime;
            device.ConnectionStatusChanged += OnConnectionStatusChanged;
        }

        public BluetoothLEDevice Device { get; }
        public CancellationToken Lifetime { get; }
        public TaskCompletionSource<string?> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<GattDeviceService> Services { get; } = [];
        public GattCharacteristic Command { get; set; } = null!;
        public Dictionary<Guid, GattCharacteristic> LiveArrays { get; } = [];
        public bool Disposed { get; private set; }

        private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                Ended.TrySetResult(null);
        }

        public void Dispose()
        {
            if (Disposed)
                return;
            Disposed = true;
            Device.ConnectionStatusChanged -= OnConnectionStatusChanged;
            foreach (var service in Services)
            {
                try { service.Dispose(); } catch { /* au mieux */ }
            }
            try { Device.Dispose(); } catch { /* au mieux */ }
        }
    }
}
