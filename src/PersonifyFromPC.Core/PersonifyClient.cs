using System.Runtime.InteropServices.WindowsRuntime;
using System.Security;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace PersonifyFromPC.Core;

public enum LinkState
{
    /// <summary>Aucune connexion voulue (connexion libérée par l'utilisateur).</summary>
    Stopped,
    Connecting,
    Connected,
    ReadOnly,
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

    private const string ReadOnlyHint = "Commandes indisponibles : Windows ne confirme pas la liaison protégée nécessaire. Si vous êtes autorisé et que le module le permet, utilisez l’appairage authentifié officiel de Windows et de l’équipement, puis cliquez sur Libérer et resélectionnez la même salle.";
    private readonly ConfirmedRoom? _diagnostic;
    private readonly ManualRoom? _manual;
    private readonly Func<CancellationToken, Task<string?>> _checkAdapter = CheckAdapterAsync;
    private readonly Func<CancellationToken, Task<GattLink?>> _open;
    private readonly SemaphoreSlim _gattLock = new(1, 1);
    private readonly object _signalGate = new();
    private readonly DispatchGate _dispatch = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private int _started;
    private volatile GattLink? _link;
    private volatile bool _commandsClosed;
    private string? _securityFailure;
    private TaskCompletionSource _wake = NewSignal();

    // Entrée de la CLI seulement : sa sélection d'inventaire et ses lectures protégées sont conservées.
    public PersonifyClient(ConfirmedRoom room)
    {
        _diagnostic = room ?? throw new ArgumentNullException(nameof(room));
        _open = async ct =>
        {
            await RoomInventory.RevalidateAsync(room, ct).ConfigureAwait(false);
            var op = _dispatch.Begin(() => ct.IsCancellationRequested ? null : BluetoothLEDevice.FromIdAsync(room.EndpointId));
            if (op is null) return null;
            var device = await op.AsTask(ct).ConfigureAwait(false);
            return device is null ? null : new Link(device, ct);
        };
    }

    public PersonifyClient(ManualRoom room, Action<Action> postToUi)
        : this(room, postToUi, OpenAddressAsync, CheckAdapterAsync) { }

    internal PersonifyClient(ManualRoom room, Action<Action> postToUi,
        Func<ulong, BluetoothAddressType, CancellationToken, Task<GattLink?>> openByAddress,
        Func<CancellationToken, Task<string?>> checkAdapter)
    {
        _manual = room ?? throw new ArgumentNullException(nameof(room));
        _checkAdapter = checkAdapter;
        _open = async ct =>
        {
            room.RequireTypedAddress(); // jamais de repli sur la surcharge sans type
            // L'appel WinRT susceptible de demander le consentement appartient au dispatcher WPF.
            var started = new TaskCompletionSource<Task<GattLink?>?>(TaskCreationOptions.RunContinuationsAsynchronously);
            postToUi(() =>
            {
                try { started.TrySetResult(_dispatch.Begin(() => ct.IsCancellationRequested ? null
                    : openByAddress(room.Address, room.AddressType, ct))); }
                catch (Exception ex) { started.TrySetException(ex); }
            });
            var pending = await started.Task.ConfigureAwait(false);
            return pending is null ? null : await pending.ConfigureAwait(false);
        };
    }

    private static async Task<GattLink?> OpenAddressAsync(ulong address, BluetoothAddressType type, CancellationToken ct)
    {
        var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address, type).AsTask(ct).ConfigureAwait(false);
        return device is null ? null : new Link(device, ct);
    }

    public ulong Address => _manual?.Address ?? _diagnostic!.Address;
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
        if (link is null || !link.Writable || link.Ended.Task.IsCompleted || link.Lifetime.IsCancellationRequested) return null;
        return (point, value) => value.HasValue ? WriteAsync(link, point, value.Value, default)
            : WriteAutoAsync(link, point, default);
    }

    private Task<WriteOutcome> WriteAsync(GattLink? link, ControlPoint point, float value, CancellationToken ct)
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

    private Task<WriteOutcome> WriteAutoAsync(GattLink? link, ControlPoint point, CancellationToken ct)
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

    private async Task<WriteOutcome> WritePayloadAsync(GattLink? link, ControlPoint point, string description, byte[] payload, CancellationToken ct)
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
            if (!link.Writable || !await HasFreshBondAsync(link, ct).ConfigureAwait(false))
                return ReadOnly(link);
            var operation = _dispatch.Begin(() =>
            {
                if (!CanUse(link) || ct.IsCancellationRequested) return null;
                RequireSameDevice(link);
                if (!link.CurrentBond.Authorizes(link.Peer) || !link.CommandProtected
                    || !link.Writable || !CanUse(link) || ct.IsCancellationRequested)
                    return null;
                return link.SubmitAsync(payload, ct); // soumission WinRT synchrone avant le premier await
            });
            if (operation is null)
                return CanUse(link) && !ct.IsCancellationRequested ? ReadOnly(link) : new(false, "Connexion libérée ou perdue.");
            var result = await operation.ConfigureAwait(false);
            Log.Info($"Écriture {description} [{Protocol.ToHex(payload)}] -> {result}");
            if (result != GattCommunicationStatus.Success)
            {
                if (result != GattCommunicationStatus.Unreachable)
                    throw new SecurityException($"Commande protégée refusée ({result}).");
                link.Ended.TrySetResult(null);
                return new WriteOutcome(false, DescribeStatus(result));
            }
        }
        catch (OperationCanceledException) when (link.Lifetime.IsCancellationRequested)
        {
            return new WriteOutcome(false, "Connexion libérée.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Écriture {point.Key}", ex);
            var reason = $"Envoi bloqué : {ex.Message}";
            Deny(link, reason);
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

    private bool CanUse(GattLink link) => ReferenceEquals(link, _link) && !link.Ended.Task.IsCompleted
        && !link.Lifetime.IsCancellationRequested && link.Connected;

    private WriteOutcome ReadOnly(GattLink link)
    {
        _commandsClosed = true;
        if (link.Writable)
        {
            link.Writable = false;
            if (CanUse(link)) SetStatus(LinkState.ReadOnly, ReadOnlyHint);
        }
        return new(false, ReadOnlyHint);
    }

    private async Task<bool> HasFreshBondAsync(GattLink link, CancellationToken ct)
    {
        RequireSameDevice(link);
        try
        {
            var bond = await link.ReadBondAsync(ct).ConfigureAwait(false);
            return bond?.Authorizes(link.Peer) == true && link.CurrentBond.Authorizes(link.Peer);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false; // Autorité inaccessible : surtout ne pas remplacer la requête par un instantané.
        }
    }

    private async Task<bool> PrepareCommandsAsync(GattLink link, CancellationToken ct)
    {
        if (_commandsClosed || _manual is null) return false;
        if (await HasFreshBondAsync(link, ct).ConfigureAwait(false))
        {
            try
            {
                if (await link.PrepareProtectedCommandAsync(ct).ConfigureAwait(false)
                    && link.CommandProtected && link.CurrentBond.Authorizes(link.Peer)) return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warn("Canal de commande indisponible ; conservation des seules lectures déjà accordées.");
            }
        }
        _commandsClosed = true; // Pas de nouvelle tentative sur le canal refusé, même après perte du lien.
        return false;
    }

    private void Deny(GattLink link, string reason)
    {
        // Une déconnexion concurrente peut avoir déjà terminé Ended sans motif.
        // Ne pas perdre le refus lorsque la boucle attend les dernières E/S pour libérer le lien.
        Interlocked.CompareExchange(ref _securityFailure, reason, null);
        link.Writable = false;
        link.Ended.TrySetResult(reason);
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
                    if (_link!.Writable) SetStatus(LinkState.Connected, "Connecté");
                    else SetStatus(LinkState.ReadOnly, _diagnostic is null ? ReadOnlyHint : "Lecture de diagnostic uniquement.");
                    await PollUntilLostAsync(ct).ConfigureAwait(false);
                    await TeardownAsync().ConfigureAwait(false);
                    if (Volatile.Read(ref _securityFailure) is { } refusal) throw new SecurityException(refusal);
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

    private static async Task<string?> CheckAdapterAsync(CancellationToken ct)
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct).ConfigureAwait(false);
        if (adapter is null)
            return "Aucun adaptateur Bluetooth trouvé sur ce PC.";
        if (!adapter.IsLowEnergySupported)
            return "L'adaptateur Bluetooth ne prend pas en charge le Bluetooth Low Energy.";
        var radio = await adapter.GetRadioAsync().AsTask(ct).ConfigureAwait(false);
        return radio is not null && radio.State != RadioState.On
            ? "Le Bluetooth du PC est désactivé. Active-le dans les paramètres Windows." : null;
    }

    private async Task<string?> TryConnectAsync(CancellationToken ct)
    {
        GattLink? pending = null;
        try
        {
            if (await _checkAdapter(ct).ConfigureAwait(false) is { } adapterIssue) return adapterIssue;
            var link = pending = await _open(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (link is null)
                throw new SecurityException("Windows n’a pas ouvert le module sélectionné (accès ou disponibilité non confirmé).");
            RequireSameDevice(link);
            if (await link.DiscoverAsync(_diagnostic is not null, ct).ConfigureAwait(false) is { } error)
                return error;

            var state = await ReadStateAsync(link, ct).ConfigureAwait(false);
            if (state is null)
                return BusyHint;

            // Une lecture réussie n'accorde aucun droit de commande. La CLI reste en lecture seule.
            link.Writable = await PrepareCommandsAsync(link, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            RequireSameDevice(link);
            if (link.Ended.Task.IsCompleted || !link.Connected)
                return BusyHint;
            Log.Info(link.Writable ? "Liaison établie, commandes protégées." : "Liaison établie en lecture seule.");
            _link = link; // Ne rendre la liaison accessible aux commandes qu'après toutes les vérifications.
            pending = null;
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "Annulé.";
        }
        catch (OperationCanceledException ex)
        {
            throw new SecurityException("Windows a interrompu l’ouverture de cette salle. Aucun nouvel essai automatique.", ex);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            throw new SecurityException("Accès Bluetooth refusé par Windows. Aucun nouvel essai automatique.", ex);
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

    private static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070005);

    private void RequireSameDevice(GattLink link)
    {
        try
        {
            var peer = link.Peer;
            if (_manual is not null) { _manual.PinOrVerify(peer); return; }
            var bond = link.CurrentBond;
            if (_diagnostic!.AcceptsPeer(peer.Id, peer.Address, bond.Paired, bond.Protection)
                && bond.Authorizes(peer)) return;
        }
        catch (Exception ex) when (ex is not SecurityException)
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

    private async Task<ModuleState?> ReadStateAsync(GattLink link, CancellationToken ct)
    {
        try
        {
            await _gattLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            if (link.Lifetime.IsCancellationRequested || link.Ended.Task.IsCompleted)
                return null;
            RequireSameDevice(link);
            var temperature = await link.ReadArrayAsync(Protocol.TemperatureArray, ct).ConfigureAwait(false);
            var light = await link.ReadArrayAsync(Protocol.LightArray, ct).ConfigureAwait(false);
            var blind = await link.ReadArrayAsync(Protocol.BlindArray, ct).ConfigureAwait(false);
            if (temperature is null || light is null || blind is null || link.Ended.Task.IsCompleted)
                return null;
            if (link.Writable && (!await HasFreshBondAsync(link, ct).ConfigureAwait(false) || !link.CommandProtected))
                ReadOnly(link);
            var state = ModuleState.FromArrays(temperature, light, blind);
            LastState = state;
            StateUpdated?.Invoke(this, state);
            return state;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (IsAccessDenied(ex) || ex is SecurityException or OperationCanceledException)
        {
            const string reason = "Lecture ou vérification du périphérique refusée. Aucun nouvel essai automatique.";
            Deny(link, reason);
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
        if (service.Uuid != uuid)
        {
            service.Dispose();
            throw new SecurityException("Service GATT inattendu.");
        }
        return (service, null);
    }

    private static async Task<string?> OpenServiceAsync(GattDeviceService service, CancellationToken ct)
    {
        // Sans ouverture explicite, Windows renvoie souvent AccessDenied sur les caractéristiques.
        var open = await service.OpenAsync(GattSharingMode.SharedReadAndWrite).AsTask(ct).ConfigureAwait(false);
        Log.Info($"Ouverture service {service.Uuid} : {open}");
        if (open == GattOpenStatus.SharingViolation)
        {
            return "Le service est occupé par un autre programme sur ce PC.";
        }
        if (open is not (GattOpenStatus.Success or GattOpenStatus.AlreadyOpened))
        {
            throw new SecurityException($"Ouverture du service GATT refusée ({open}).");
        }
        return null;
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
        if (result.Characteristics is not { Count: 1 } characteristics || characteristics[0].Uuid != uuid)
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
    private sealed class Link : GattLink
    {
        public Link(BluetoothLEDevice device, CancellationToken lifetime) : base(lifetime)
        {
            Device = device;
            device.ConnectionStatusChanged += OnConnectionStatusChanged;
        }

        private BluetoothLEDevice Device { get; }
        private readonly List<GattDeviceService> _services = [];
        private GattDeviceService? _commandService;
        private GattCharacteristic? _command;
        private readonly Dictionary<Guid, GattCharacteristic> _arrays = [];
        internal override PeerIdentity Peer => new(Device.DeviceId, Device.BluetoothAddress, Device.BluetoothAddressType);
        internal override bool Connected => Device.ConnectionStatus == BluetoothConnectionStatus.Connected;
        internal override NativeBond CurrentBond => BondFrom(Device.DeviceInformation);
        private static NativeBond BondFrom(DeviceInformation info)
        {
            var pairing = info.Pairing;
            return new(info.Id, pairing.IsPaired, pairing.ProtectionLevel);
        }

        internal override async Task<NativeBond?> ReadBondAsync(CancellationToken ct)
        {
            // Une requête ciblée par ID du handle ouvert (jamais de liste, de nom, de cache GATT ou de préférence).
            var endpoint = await DeviceInformation.CreateFromIdAsync(Device.DeviceId, Array.Empty<string>(),
                DeviceInformationKind.AssociationEndpoint).AsTask(ct).ConfigureAwait(false);
            return endpoint is null ? null : BondFrom(endpoint);
        }

        internal override async Task<string?> DiscoverAsync(bool protectedReads, CancellationToken ct)
        {
            var command = await GetServiceAsync(Device, Protocol.CommandService, ct).ConfigureAwait(false);
            if (command.Error is not null) return command.Error;
            _services.Add(_commandService = command.Service!);
            if (protectedReads && !await PrepareProtectedCommandAsync(ct).ConfigureAwait(false))
                throw new SecurityException("Canal GATT authentifié non vérifiable pour le diagnostic.");
            var live = await GetServiceAsync(Device, Protocol.LiveDataService, ct).ConfigureAwait(false);
            if (live.Error is not null) return live.Error;
            _services.Add(live.Service!);
            if (await OpenServiceAsync(live.Service!, ct).ConfigureAwait(false) is { } issue) return issue;
            foreach (var uuid in Protocol.LiveArrays)
            {
                var found = await GetCharacteristicAsync(live.Service!, uuid, ct).ConfigureAwait(false);
                if (found.Error is not null) return found.Error;
                var c = found.Characteristic!;
                _arrays.Add(uuid, protectedReads ? Protect(c) : c); // GUI : permissions de lecture natives, sans réessai.
            }
            return null;
        }

        internal override async Task<byte[]?> ReadArrayAsync(Guid uuid, CancellationToken ct)
        {
            var result = await _arrays[uuid].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
            if (result.Status == GattCommunicationStatus.Success) return result.Value.ToArray();
            if (result.Status == GattCommunicationStatus.Unreachable) return null;
            throw new SecurityException($"Lecture GATT refusée ({result.Status}).");
        }

        internal override async Task<bool> PrepareProtectedCommandAsync(CancellationToken ct)
        {
            if (await OpenServiceAsync(_commandService!, ct).ConfigureAwait(false) is not null) return false;
            var found = await GetCharacteristicAsync(_commandService!, Protocol.CommandCharacteristic, ct).ConfigureAwait(false);
            if (found.Characteristic is not { } c ||
                !c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) return false;
            c.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
            _command = c;
            return CommandProtected;
        }

        internal override bool CommandProtected => _command is { } c
            && ConfirmedRoom.AcceptsCommand(c.CharacteristicProperties, c.ProtectionLevel);

        internal override async Task<GattCommunicationStatus> SubmitAsync(byte[] payload, CancellationToken ct)
        {
            var operation = _command!.WriteValueWithResultAsync(payload.AsBuffer(), GattWriteOption.WriteWithoutResponse);
            return (await operation.AsTask(ct).ConfigureAwait(false)).Status;
        }

        private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                Ended.TrySetResult(null);
        }

        public override void Dispose()
        {
            Ended.TrySetResult(null);
            Device.ConnectionStatusChanged -= OnConnectionStatusChanged;
            foreach (var service in _services)
            {
                try { service.Dispose(); } catch { /* au mieux */ }
            }
            try { Device.Dispose(); } catch { /* au mieux */ }
        }
    }
}
