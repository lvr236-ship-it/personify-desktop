using System.Security;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Core;

public static class RoomInventory
{
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";

    public static Task<IReadOnlyList<ConfirmedRoom>> ListAsync(CancellationToken ct = default) =>
        ReadAsync(null, ct);

    internal static async Task RevalidateAsync(ConfirmedRoom chosen, CancellationToken ct) =>
        chosen.RequirePresent(await ReadAsync(chosen.EndpointId, ct).ConfigureAwait(false));

    private static async Task<IReadOnlyList<ConfirmedRoom>> ReadAsync(string? selectedId, CancellationToken ct)
    {
        try
        {
            var endpoints = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                new[] { AddressProperty }, DeviceInformationKind.AssociationEndpoint).AsTask(ct).ConfigureAwait(false);
            var records = new List<WindowsAssociation>();
            foreach (var endpoint in endpoints)
            {
                var pairing = endpoint.Pairing;
                var paired = pairing.IsPaired;
                var level = pairing.ProtectionLevel;
                endpoint.Properties.TryGetValue(AddressProperty, out var address);
                var serviceCount = 0;
                if (!string.IsNullOrWhiteSpace(endpoint.Id) && ConfirmedRoom.IsAuthenticated(paired, level)
                    && (selectedId is null || string.Equals(selectedId, endpoint.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    // Pour ce sélecteur précis, Cached ne retombe pas sur une interrogation de l'appareil.
                    var selector = GattDeviceService.GetDeviceSelectorForBluetoothDeviceIdAndUuid(
                        BluetoothDeviceId.FromId(endpoint.Id), Protocol.CommandService, BluetoothCacheMode.Cached);
                    if (!string.IsNullOrWhiteSpace(selector))
                        serviceCount = (await DeviceInformation.FindAllAsync(selector).AsTask(ct).ConfigureAwait(false)).Count;
                }
                records.Add(new(endpoint.Id, address as string, endpoint.Name, paired, level, serviceCount));
            }
            return ConfirmedRoom.FromInventory(records);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SecurityException("Impossible de vérifier l’inventaire Bluetooth associé à ce PC.", ex);
        }
    }
}
