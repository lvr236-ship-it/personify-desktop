using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Core;

/// <summary>Accord pour une seule adresse, en mémoire uniquement. Ni découverte ni préférence ne le crée.</summary>
public sealed class ConfirmedRoom
{
    private ConfirmedRoom(ulong address) => Address = address;
    public ulong Address { get; }

    public static ConfirmedRoom? Confirm(string? candidate, string? physicalId) =>
        Protocol.TryParseAddress(candidate, out var address) &&
        Protocol.TryParseAddress(physicalId, out var verified) && verified == address
            ? new ConfirmedRoom(address) : null;

    public bool AcceptsPeer(ulong address, bool paired, DevicePairingProtectionLevel level) =>
        address == Address && paired && level == DevicePairingProtectionLevel.EncryptionAndAuthentication;

    public static bool AcceptsCommand(GattCharacteristicProperties properties, GattProtectionLevel level) =>
        properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse) &&
        level == GattProtectionLevel.EncryptionAndAuthenticationRequired;
}
