using System.Globalization;
using System.Security;
using System.Text;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Core;

internal sealed record WindowsAssociation(string EndpointId, string? AddressText, string? Name,
    bool Paired, DevicePairingProtectionLevel Protection, int CachedProductServices);

/// <summary>Identité immuable issue de l’inventaire Windows, distincte du choix d’affichage.</summary>
public sealed class ConfirmedRoom
{
    private static readonly StringComparer DisplayLabels = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols);

    private ConfirmedRoom(string id, ulong address, string name) =>
        (EndpointId, Address, Name) = (id, address, name);

    public string EndpointId { get; }
    public ulong Address { get; }
    public string Name { get; }

    internal static IReadOnlyList<ConfirmedRoom> FromInventory(IEnumerable<WindowsAssociation> inventory)
    {
        var rows = inventory.Select(e => new
        {
            Entry = e,
            Address = Protocol.TryParseAddress(e.AddressText, out var address) ? address : 0UL,
            Label = NormalizeLabel(e.Name)
        }).ToArray();

        // Compter AVANT de filtrer : un doublon incomplet ou moins protégé reste une ambiguïté.
        var ids = rows.ToLookup(r => r.Entry.EndpointId, StringComparer.OrdinalIgnoreCase);
        var addresses = rows.ToLookup(r => r.Address);
        var labels = rows.ToLookup(r => r.Label, DisplayLabels);
        return rows.Where(r => !string.IsNullOrWhiteSpace(r.Entry.EndpointId) && r.Address != 0
                && IsReadableLabel(r.Label) && !(r.Entry.Name ?? "").Any(char.IsControl)
                && ids[r.Entry.EndpointId].Count() == 1 && addresses[r.Address].Count() == 1 && labels[r.Label].Count() == 1
                && r.Entry.CachedProductServices == 1 && IsAuthenticated(r.Entry.Paired, r.Entry.Protection))
            .Select(r => new ConfirmedRoom(r.Entry.EndpointId, r.Address, r.Label))
            .OrderBy(r => r.Name, StringComparer.InvariantCultureIgnoreCase).ToArray();
    }

    private static string NormalizeLabel(string? name)
    {
        try { return string.Join(" ", (name ?? "").Normalize(NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        catch (ArgumentException) { throw new SecurityException("L’inventaire Windows contient un libellé illisible."); }
    }

    private static bool IsReadableLabel(string label) =>
        label.Length is > 0 and <= 80 && label.Any(char.IsLetterOrDigit) &&
        label.All(c => char.IsAsciiLetterOrDigit(c) || (c is >= '\u00C0' and <= '\u024F' && char.IsLetter(c))
            || " -_'’./()".Contains(c));

    internal static bool IsAuthenticated(bool paired, DevicePairingProtectionLevel level) =>
        paired && level == DevicePairingProtectionLevel.EncryptionAndAuthentication;

    internal void RequirePresent(IReadOnlyList<ConfirmedRoom> current)
    {
        if (!current.Any(r => string.Equals(r.EndpointId, EndpointId, StringComparison.OrdinalIgnoreCase)
            && r.Address == Address && r.Name == Name))
            throw new SecurityException("La salle choisie a changé, est ambiguë ou n’a plus d’association authentifiée. Aucune connexion de remplacement.");
    }

    internal bool AcceptsPeer(string id, ulong address, bool paired, DevicePairingProtectionLevel level) =>
        string.Equals(id, EndpointId, StringComparison.OrdinalIgnoreCase) && address == Address && IsAuthenticated(paired, level);

    public static bool AcceptsCommand(GattCharacteristicProperties properties, GattProtectionLevel level) =>
        properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse) &&
        level == GattProtectionLevel.EncryptionAndAuthenticationRequired;
}
