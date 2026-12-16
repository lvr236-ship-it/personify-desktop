using System.Security;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Core;

// Un clic, jamais une préférence. Le premier handle Windows fixe l'endpoint de ce choix,
// y compris pour les reconnexions ; ce verrou d'identité n'est pas une autorisation.
public sealed class ManualRoom(ulong address, BluetoothAddressType addressType)
{
    public ulong Address { get; } = address;
    public BluetoothAddressType AddressType { get; } = addressType;
    private string? _endpoint;

    internal void RequireTypedAddress()
    {
        if (Address is 0 or >= 0xFFFFFFFFFFFFUL || AddressType is not (BluetoothAddressType.Public or BluetoothAddressType.Random))
            throw new SecurityException("L’annonce n’a pas fourni une adresse Bluetooth et un type utilisables.");
    }

    internal void PinOrVerify(PeerIdentity peer)
    {
        if (peer.Address != Address || peer.Type != AddressType || string.IsNullOrWhiteSpace(peer.Id))
            throw new SecurityException("La cible ouverte par Windows ne correspond pas à la ligne choisie.");
        var previous = Interlocked.CompareExchange(ref _endpoint, peer.Id, null);
        if (previous is not null && !string.Equals(previous, peer.Id, StringComparison.OrdinalIgnoreCase))
            throw new SecurityException("L’endpoint Windows de cette sélection a changé. Aucun remplacement.");
    }
}

internal sealed record PeerIdentity(string Id, ulong Address, BluetoothAddressType Type);
internal sealed record NativeBond(string EndpointId, bool Paired, DevicePairingProtectionLevel Protection)
{
    internal bool Authorizes(PeerIdentity peer) => !string.IsNullOrWhiteSpace(peer.Id)
        && string.Equals(EndpointId, peer.Id, StringComparison.OrdinalIgnoreCase)
        && ConfirmedRoom.IsAuthenticated(Paired, Protection);
}

// Frontière des objets WinRT (scellés). La séquence, la décision d'autorisation et la révocation
// restent dans PersonifyClient, aussi bien avec un handle Windows qu'en test sans radio.
internal abstract class GattLink(CancellationToken lifetime) : IDisposable
{
    internal CancellationToken Lifetime { get; } = lifetime;
    internal readonly object NativeGate = new();
    internal DeviceAccessStatus? RevokedAccess;
    internal TaskCompletionSource<string?> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal volatile bool Writable;
    internal int WriteEpoch;
    internal bool AuthenticationRequested;
    internal bool PairingAttempted;
    internal abstract PeerIdentity Peer { get; }
    internal abstract bool Connected { get; }
    internal abstract NativeBond CurrentBond { get; }
    internal abstract Task<DeviceAccessStatus> RequestCommandAccessAsync(CancellationToken ct);
    internal abstract DeviceAccessStatus CommandAccess { get; }
    internal abstract Task<DevicePairingResultStatus> PairAsync(CancellationToken ct);
    internal abstract Task<string?> DiscoverAsync(bool protectedReads, CancellationToken ct);
    internal abstract Task<byte[]?> ReadArrayAsync(Guid uuid, CancellationToken ct);
    internal abstract Task<bool> PrepareProtectedCommandAsync(CancellationToken ct);
    internal abstract bool CommandProtected { get; }
    internal abstract Task<(GattCommunicationStatus Status, byte? ProtocolError)> SubmitAsync(byte[] payload, CancellationToken ct);
    public abstract void Dispose();
}
