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

public sealed record LinkStatus(LinkState State, string Message, DateTimeOffset? NextAttempt = null, bool CanAuthenticate = false);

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
    Task AuthenticateAsync();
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

    private const string ReadOnlyHint = "Le canal d’écriture chiffré et authentifié du module n’est pas disponible. Lecture seule.";
    private const string UnknownAccess = "Windows ne confirme pas l’accès au service de commande. Lecture seule.";
    private const string AuthHint = "Le module demande une authentification ou un chiffrement supplémentaire. Aucune commande ne sera rejouée.";
    private readonly ConfirmedRoom? _diagnostic;
    private readonly ManualRoom? _manual;
    private readonly Func<CancellationToken, Task<string?>> _checkAdapter = CheckAdapterAsync;
    private readonly Func<CancellationToken, Task<GattLink?>> _open;
    private readonly SemaphoreSlim _gattLock = new(1, 1);
    private readonly object _signalGate = new();
    private readonly DispatchGate _dispatch = new();
    private readonly Action<Action>? _postToUi;

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private int _started;
    private volatile GattLink? _link;
    private volatile string? _commandRefusal;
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
        _postToUi = postToUi;
        _checkAdapter = checkAdapter;
        _open = async ct =>
        {
            room.RequireTypedAddress(); // jamais de repli sur la surcharge sans type
            // L'appel WinRT susceptible de demander le consentement appartient au dispatcher WPF.
            return await OnUiAsync(() => openByAddress(room.Address, room.AddressType, ct), ct).ConfigureAwait(false);
        };
    }

    private Task<T> OnUiAsync<T>(Func<Task<T>> start, CancellationToken ct)
    {
        var started = new TaskCompletionSource<Task<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _postToUi!(() =>
        {
            try
            {
                var operation = _dispatch.Begin(() => ct.IsCancellationRequested ? null : start());
                if (operation is null) started.TrySetCanceled(ct);
                else started.TrySetResult(operation);
            }
            catch (Exception ex) { started.TrySetException(ex); }
        });
        return started.Task.Unwrap();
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
        if (link is null) return null;
        int epoch = Volatile.Read(ref link.WriteEpoch);
        if (!link.Writable || link.Ended.Task.IsCompleted || link.Lifetime.IsCancellationRequested) return null;
        return (point, value) => value.HasValue ? WriteAsync(link, point, value.Value, default, epoch)
            : WriteAutoAsync(link, point, default, epoch);
    }

    private Task<WriteOutcome> WriteAsync(GattLink? link, ControlPoint point, float value, CancellationToken ct, int? epoch = null)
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
        return WritePayloadAsync(link, point, $"{point.Key}={point.Clamp(value)}", payload, ct, epoch);
    }

    /// <summary>Passe le point en mode Auto (consigne NaN, cahier des charges §5.3).</summary>
    public Task<WriteOutcome> WriteAutoAsync(ControlPoint point, CancellationToken ct = default) =>
        WriteAutoAsync(_link, point, ct);

    private Task<WriteOutcome> WriteAutoAsync(GattLink? link, ControlPoint point, CancellationToken ct, int? epoch = null)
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
        return WritePayloadAsync(link, point, $"{point.Key}=Auto", payload, ct, epoch);
    }

    private async Task<WriteOutcome> WritePayloadAsync(GattLink? link, ControlPoint point, string description, byte[] payload, CancellationToken ct, int? epoch)
    {
        if (link is null) return new(false, "Pas connecté au module.");
        epoch ??= Volatile.Read(ref link.WriteEpoch);
        if (!link.Writable) return new(false, _commandRefusal ?? "Aucun canal de commande actif.");

        await _gattLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!CanUse(link))
                return new WriteOutcome(false, "Connexion libérée ou perdue.");
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, link.Lifetime);
            ct = lifetime.Token;
            var operation = _dispatch.Begin(() =>
            {
                lock (link.NativeGate)
                {
                    if (!CanUse(link) || ct.IsCancellationRequested || !link.Writable || link.WriteEpoch != epoch) return null;
                    RequireSameDevice(link);
                    if (!CheckCommandChannel(link) || !CanUse(link) || ct.IsCancellationRequested) return null;
                    return link.SubmitAsync(payload, ct); // remise à Windows avant de relâcher les deux verrous
                }
            });
            if (operation is null)
                return new(false, _commandRefusal ?? "Commande périmée ou connexion libérée.");
            var result = await operation.ConfigureAwait(false);
            Log.Info($"Écriture {description} [{Protocol.ToHex(payload)}] -> {result}");
            if (result.Status != GattCommunicationStatus.Success)
            {
                if (result.Status != GattCommunicationStatus.Unreachable)
                {
                    RequireCurrentAccess(link);
                    throw GattRefusal("Écriture", result.Status, result.ProtocolError);
                }
                link.Ended.TrySetResult(null);
                return new WriteOutcome(false, DescribeStatus(result.Status));
            }
        }
        catch (Exception ex) when (NeedsAuthentication(ex))
        {
            OfferAuthentication(link);
            return new(false, _commandRefusal ?? ReadOnlyHint);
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

    private void CloseCommands(GattLink link, string reason, bool requestAuthentication = false)
    {
        _commandRefusal = reason;
        link.Writable = false;
        Interlocked.Increment(ref link.WriteEpoch);
        link.AuthenticationRequested = requestAuthentication && !link.PairingAttempted;
        if (CanUse(link)) ReportCommandStatus(link);
    }

    private void ReportCommandStatus(GattLink link)
    {
        if (link.Writable) SetStatus(LinkState.Connected, "Connecté");
        else SetStatus(LinkState.ReadOnly, _diagnostic is not null ? "Lecture de diagnostic uniquement." :
            _commandRefusal ?? ReadOnlyHint, canAuthenticate: link.AuthenticationRequested);
    }

    private static string? AccessIssue(DeviceAccessStatus access) => access switch
    {
        DeviceAccessStatus.Allowed => null,
        DeviceAccessStatus.DeniedByUser => "Accès au service de commande refusé par l’utilisateur.",
        DeviceAccessStatus.DeniedBySystem => "Accès au service de commande refusé par Windows ou sa stratégie.",
        _ => UnknownAccess
    };

    private static void RequireAllowed(DeviceAccessStatus access)
    {
        if (AccessIssue(access) is { } reason) throw new SecurityException(reason);
    }

    private static void RequireCurrentAccess(GattLink link)
    {
        try { RequireAllowed(link.CommandAccess); }
        catch (Exception ex) when (ex is not SecurityException)
        { throw new SecurityException(CommandFailure(ex, UnknownAccess), ex); }
    }

    private bool CheckCommandChannel(GattLink link)
    {
        try
        {
            RequireCurrentAccess(link);
            if (!link.CommandProtected) throw new SecurityException(ReadOnlyHint);
            return true;
        }
        catch (Exception ex)
        {
            CloseCommands(link, CommandFailure(ex));
            return false;
        }
    }

    private static string CommandFailure(Exception ex, string fallback = ReadOnlyHint) => ex is SecurityException ? ex.Message :
        IsAccessDenied(ex) ? "Accès au service de commande refusé (origine non précisée par Windows)." : fallback;

    private async Task<bool> PrepareCommandsAsync(GattLink link, CancellationToken ct, bool afterAuthentication = false)
    {
        if (_manual is null || (_commandRefusal is not null && !afterAuthentication)) return false;
        bool granted = false;
        try
        {
            if (!afterAuthentication)
            {
                var grant = await OnUiAsync<DeviceAccessStatus?>(async () =>
                {
                    Task<DeviceAccessStatus> request;
                    lock (link.NativeGate)
                    {
                        if (link.Ended.Task.IsCompleted || !link.Connected)
                        {
                            link.Ended.TrySetResult(null);
                            return null; // Aucune demande remise à Windows : rien à mémoriser comme refus.
                        }
                        RequireSameDevice(link);
                        request = link.RequestCommandAccessAsync(ct);
                    }
                    return await request.ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                if (grant is not { } reply) return false;
                RequireAllowed(reply); // Même si une coupure a suivi une demande effectivement remise.
            }
            RequireCurrentAccess(link);
            granted = true;
            if (!await link.PrepareProtectedCommandAsync(ct).ConfigureAwait(false)) throw new SecurityException(ReadOnlyHint);
            return CheckCommandChannel(link);
        }
        catch (Exception ex) when (granted && NeedsAuthentication(ex))
        {
            // Une exigence ATT n'est pas un accord : ne proposer la cérémonie que si le service l'autorise déjà.
            OfferAuthentication(link);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            CloseCommands(link, CommandFailure(ex, granted ? ReadOnlyHint : UnknownAccess));
        }
        return false;
    }

    private void OfferAuthentication(GattLink link)
    {
        try
        {
            RequireCurrentAccess(link);
            CloseCommands(link, AuthHint, requestAuthentication: true);
        }
        catch (Exception ex) { CloseCommands(link, CommandFailure(ex)); }
    }

    // Un clic explicite, sur le handle encore actif. Aucun payload n'entre dans ce parcours.
    public async Task AuthenticateAsync()
    {
        var link = _link;
        if (link is null || _manual is null) return;
        await _gattLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!CanUse(link) || !link.AuthenticationRequested || link.PairingAttempted) return;
            link.PairingAttempted = true;
            CloseCommands(link, "Authentification Windows en cours…");
            var result = await OnUiAsync(() =>
            {
                lock (link.NativeGate)
                {
                    if (!CanUse(link)) throw new SecurityException("Connexion perdue.");
                    RequireSameDevice(link);
                    RequireCurrentAccess(link);
                    return link.PairAsync(link.Lifetime);
                }
            }, link.Lifetime).ConfigureAwait(false);
            if (result is not (DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired))
                throw new SecurityException(result switch
                {
                    DevicePairingResultStatus.PairingCanceled => "Authentification annulée.",
                    DevicePairingResultStatus.AccessDenied => "Windows a refusé la procédure d’authentification.",
                    DevicePairingResultStatus.ConnectionRejected => "Authentification refusée par le périphérique.",
                    DevicePairingResultStatus.ProtectionLevelCouldNotBeMet => "La protection demandée n’est pas disponible.",
                    _ => $"Authentification non confirmée ({result})."
                });
            if (!CanUse(link)) throw new SecurityException("Liaison interrompue pendant l’authentification. Rouvrez explicitement la salle.");
            RequireSameDevice(link);
            if (await PrepareCommandsAsync(link, link.Lifetime, afterAuthentication: true).ConfigureAwait(false) && CanUse(link))
            {
                _commandRefusal = null;
                link.Writable = true;
                ReportCommandStatus(link);
            }
        }
        catch (Exception) when (link.Lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            CloseCommands(link, CommandFailure(ex));
        }
        finally { _gattLock.Release(); }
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
                    ReportCommandStatus(_link!);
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
            if (link.Ended.Task.IsCompleted && await link.Ended.Task.ConfigureAwait(false) is { } reason)
                throw new SecurityException(reason);
            if (link.Ended.Task.IsCompleted || !link.Connected)
                return BusyHint;
            RequireSameDevice(link);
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
            if (link.Writable) CheckCommandChannel(link);
            else if (link.AuthenticationRequested)
            {
                try { RequireCurrentAccess(link); }
                catch (Exception ex) { CloseCommands(link, CommandFailure(ex)); }
            }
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
            throw GattRefusal("Découverte de la caractéristique", result.Status, result.ProtocolError);
        }
        if (result.Characteristics is not { Count: 1 } characteristics || characteristics[0].Uuid != uuid)
            throw new SecurityException("Caractéristique GATT attendue absente ou ambiguë.");
        return (characteristics[0], null);
    }

    public static string DescribeStatus(GattCommunicationStatus status) => status switch
    {
        GattCommunicationStatus.Unreachable => BusyHint,
        GattCommunicationStatus.AccessDenied => "Accès Bluetooth refusé (origine non précisée).",
        GattCommunicationStatus.ProtocolError => "Erreur de protocole Bluetooth.",
        _ => $"Erreur Bluetooth ({status}).",
    };

    private sealed class AuthenticationRequiredException() : SecurityException(AuthHint) { }

    private static bool NeedsAuthentication(Exception ex) => ex is AuthenticationRequiredException ||
        (uint)ex.HResult is 0x80650005 or 0x8065000C or 0x8065000F; // HRESULT ATT, pas E_ACCESSDENIED

    private static SecurityException GattRefusal(string action, GattCommunicationStatus status, byte? att)
    {
        if (status != GattCommunicationStatus.ProtocolError || att is null)
            return new SecurityException($"{action} : {DescribeStatus(status)}");
        // ATT 0x08 (autorisation insuffisante) n'est PAS une demande d'appairage.
        return att is 0x05 or 0x0C or 0x0F ? new AuthenticationRequiredException() :
            new SecurityException($"{action} refusée par le périphérique (ATT 0x{att:X2}).");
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
            lock (link.NativeGate)
            {
                if (link.RevokedAccess is { } lost) _commandRefusal = AccessIssue(lost);
            }
            link.Dispose();
        }
        finally
        {
            _gattLock.Release();
        }
    }

    private void SetStatus(LinkState state, string message, DateTimeOffset? nextAttempt = null, bool canAuthenticate = false)
    {
        Status = new LinkStatus(state, message, nextAttempt, canAuthenticate);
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
        private DeviceAccessInformation? _access;
        private readonly Dictionary<Guid, GattCharacteristic> _arrays = [];
        internal override PeerIdentity Peer => new(Device.DeviceId, Device.BluetoothAddress, Device.BluetoothAddressType);
        internal override bool Connected => Device.ConnectionStatus == BluetoothConnectionStatus.Connected;
        internal override NativeBond CurrentBond => BondFrom(Device.DeviceInformation);
        private static NativeBond BondFrom(DeviceInformation info)
        {
            var pairing = info.Pairing;
            return new(info.Id, pairing.IsPaired, pairing.ProtectionLevel);
        }

        private GattDeviceService CommandService
        {
            get
            {
                var s = _commandService;
                // Ce service unique provient exclusivement de la découverte sur Device (endpoint déjà épinglé).
                // Ni Session ni les handles d'attributs ne sont nécessaires pour en demander l'accès.
                if (s is null || s.Uuid != Protocol.CommandService)
                    throw new SecurityException("Le service de commande ne correspond pas au périphérique sélectionné.");
                return s;
            }
        }

        internal override async Task<DeviceAccessStatus> RequestCommandAccessAsync(CancellationToken ct)
        {
            var service = CommandService;
            var grant = await service.RequestAccessAsync().AsTask(ct).ConfigureAwait(false);
            if (grant == DeviceAccessStatus.Allowed && _access is null)
            {
                _access = service.DeviceAccessInformation;
                _access.AccessChanged += OnAccessChanged;
                Device.GattServicesChanged += OnServicesChanged;
            }
            return grant;
        }

        private void OnAccessChanged(DeviceAccessInformation sender, DeviceAccessChangedEventArgs args)
        {
            if (args.Status != DeviceAccessStatus.Allowed)
                lock (NativeGate) RevokedAccess ??= args.Status;
        }

        private void OnServicesChanged(BluetoothLEDevice sender, object args)
        {
            // Windows signale aussi cet événement à la déconnexion d'un module sans bond.
            lock (NativeGate) Ended.TrySetResult(null); // seuls de nouveaux handles pourront ensuite servir
        }

        internal override DeviceAccessStatus CommandAccess
        {
            get
            {
                lock (NativeGate) return RevokedAccess ?? _access?.CurrentStatus ?? DeviceAccessStatus.Unspecified;
            }
        }

        internal override async Task<DevicePairingResultStatus> PairAsync(CancellationToken ct)
        {
            var endpoint = Device.DeviceInformation;
            if (!string.Equals(endpoint.Id, Device.DeviceId, StringComparison.OrdinalIgnoreCase))
                throw new SecurityException("L’endpoint d’authentification ne correspond pas à la sélection.");
            var result = await endpoint.Pairing.PairAsync(DevicePairingProtectionLevel.EncryptionAndAuthentication)
                .AsTask(ct).ConfigureAwait(false);
            return result.Status;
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
            var service = CommandService;
            if (await OpenServiceAsync(service, ct).ConfigureAwait(false) is { } issue) throw new SecurityException(issue);
            var found = await GetCharacteristicAsync(service, Protocol.CommandCharacteristic, ct).ConfigureAwait(false);
            if (found.Characteristic is not { } c ||
                !c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse) ||
                (_command is { } prior && prior.AttributeHandle != c.AttributeHandle)) return false;
            c.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
            _command = c;
            return CommandProtected;
        }

        internal override bool CommandProtected
        {
            get
            {
                if (_command is not { } c) return false;
                var service = CommandService;
                var owner = c.Service;
                return c.Uuid == Protocol.CommandCharacteristic && c.AttributeHandle != 0
                    && owner.Uuid == service.Uuid && service.AttributeHandle != 0 && owner.AttributeHandle == service.AttributeHandle
                    && !string.IsNullOrWhiteSpace(service.DeviceId) && string.Equals(owner.DeviceId, service.DeviceId, StringComparison.OrdinalIgnoreCase)
                    && ConfirmedRoom.AcceptsCommand(c.CharacteristicProperties, c.ProtectionLevel);
            }
        }

        internal override async Task<(GattCommunicationStatus Status, byte? ProtocolError)> SubmitAsync(byte[] payload, CancellationToken ct)
        {
            var operation = _command!.WriteValueWithResultAsync(payload.AsBuffer(), GattWriteOption.WriteWithoutResponse);
            var result = await operation.AsTask(ct).ConfigureAwait(false);
            return (result.Status, result.ProtocolError);
        }

        private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                lock (NativeGate) Ended.TrySetResult(null);
        }

        public override void Dispose()
        {
            Ended.TrySetResult(null);
            Device.ConnectionStatusChanged -= OnConnectionStatusChanged;
            if (_access is not null)
            {
                _access.AccessChanged -= OnAccessChanged;
                Device.GattServicesChanged -= OnServicesChanged;
            }
            foreach (var service in _services)
            {
                try { service.Dispose(); } catch { /* au mieux */ }
            }
            try { Device.Dispose(); } catch { /* au mieux */ }
        }
    }
}
