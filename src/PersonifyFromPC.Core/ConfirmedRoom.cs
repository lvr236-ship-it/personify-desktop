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

    internal static ConfirmedRoom Resolve(IReadOnlyList<WindowsAssociation> records, ulong address, string label,
        ConfirmedRoom? pinned)
    {
        var verified = FromInventory(records);
        var room = verified.SingleOrDefault(r => r.Address == address);
        if (room is not null && string.Equals(room.Name, label, StringComparison.OrdinalIgnoreCase))
        {
            pinned?.RequirePresent([room]);
            return room;
        }

        // Explications négatives seulement : aucune entrée brute ne peut fabriquer un ConfirmedRoom.
        var matches = records.Where(r => Protocol.TryParseAddress(r.AddressText, out var a) && a == address).ToArray();
        if (matches.Length == 0)
            throw new SecurityException(records.Any(r => !Protocol.TryParseAddress(r.AddressText, out _))
                ? "Association non identifiable : certaines adresses manquent dans l’inventaire de ce PC."
                : "Aucune association Windows correspondante sur ce PC.");
        const string ambiguous = "L’identité Windows de cette salle est incomplète, divergente ou ambiguë.";
        if (matches.Length != 1)
            throw new SecurityException(ambiguous);
        var entry = matches[0];
        if (string.IsNullOrWhiteSpace(entry.EndpointId) || !string.Equals(NormalizeLabel(entry.Name), label,
                StringComparison.OrdinalIgnoreCase) || records.Count(r => string.Equals(r.EndpointId, entry.EndpointId,
                StringComparison.OrdinalIgnoreCase)) != 1 || records.Count(r => DisplayLabels.Equals(
                NormalizeLabel(r.Name), NormalizeLabel(entry.Name))) != 1)
            throw new SecurityException(ambiguous);
        if (!IsAuthenticated(entry.Paired, entry.Protection))
            throw new SecurityException("Association présente, mais le chiffrement avec authentification n’est pas confirmé.");
        if (entry.CachedProductServices == 0)
            throw new SecurityException("Association présente, mais le service Personify est absent du cache Windows.");
        if (entry.CachedProductServices > 1)
            throw new SecurityException("Le cache Windows contient plusieurs services Personify correspondants.");
        if (entry.CachedProductServices < 0)
            throw new SecurityException("Le cache de services Windows ne peut pas être vérifié.");
        throw new SecurityException(ambiguous);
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
