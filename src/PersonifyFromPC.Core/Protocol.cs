using System.Buffers.Binary;
using System.Globalization;

namespace PersonifyFromPC.Core;

/// <summary>
/// Identifiant du "tableau de données live" visé par une commande (octets 0-1 de la trame).
/// Chaque tableau correspond à une caractéristique de lecture du service 0x00020000.
/// </summary>
public enum LiveArray : ushort
{
    Temperature = 0x0200, // 512 -> lu sur 00020001
    Light = 0x0201,       // 513 -> lu sur 00020002
    Blind = 0x0202,       // 514 -> lu sur 00020003
}

/// <summary>
/// Une valeur pilotable : (tableau, offset) en écriture, et la même position en lecture.
/// L'offset est littéralement la position en octets du float32 dans le tableau lu.
/// </summary>
/// <param name="FeedbackOffset">Position du registre de retour (valeur réellement appliquée), lu en mode Auto.</param>
/// <param name="AutoBits">Motif NaN écrit par l'app mobile pour passer ce point en Auto ; null si non pris en charge.</param>
public sealed record ControlPoint(
    string Key, LiveArray Array, ushort Offset, Guid ReadCharacteristic, float Min, float Max,
    ushort? FeedbackOffset = null, uint? AutoBits = null)
{
    public float Clamp(float value) => Math.Clamp(value, Min, Max);

    public bool SupportsAuto => AutoBits.HasValue;
}

/// <summary>
/// Protocole BLE du module (rétro-ingénié et validé en réel, voir docs/CAHIER_DES_CHARGES.md §4-5).
/// </summary>
public static class Protocol
{
    /// <summary>Suffixe commun à tous les UUID du produit.</summary>
    public const string UuidSuffix = "00137e5a8eef";

    /// <summary>Manufacturer ID BLE observé dans les annonces des modules.</summary>
    public const ushort ManufacturerId = 0x0346;

    /// <summary>Taille d'une commande : uint16 tableau + uint16 offset + float32 valeur.</summary>
    public const int CommandLength = 8;

    public static readonly Guid CommandService = Uuid(0x00000000);
    /// <summary>Canal unique d'écriture des commandes (write sans réponse).</summary>
    public static readonly Guid CommandCharacteristic = Uuid(0x00000004);

    public static readonly Guid ConfigService = Uuid(0x00010000);

    public static readonly Guid LiveDataService = Uuid(0x00020000);
    public static readonly Guid TemperatureArray = Uuid(0x00020001);
    public static readonly Guid LightArray = Uuid(0x00020002);
    public static readonly Guid BlindArray = Uuid(0x00020003);

    public static readonly IReadOnlyList<Guid> LiveArrays = [TemperatureArray, LightArray, BlindArray];

    /// <summary>NaN écrit par l'app mobile pour l'Auto lumière/store : float.NaN de .NET (octets 00 00 C0 FF).</summary>
    public const uint NaNBits = 0xFFC00000;

    /// <summary>NaN attendu par le module pour l'Auto température (octets 00 00 C5 7F).</summary>
    public const uint NullDataBits = 0x7FC50000;

    /// <summary>Lumière — intensité globale, 0 à 100 %. Auto = consigne NaN, valeur appliquée lue à l'offset 4.</summary>
    public static readonly ControlPoint Light = new("light", LiveArray.Light, 0, LightArray, 0f, 100f,
        FeedbackOffset: 4, AutoBits: NaNBits);

    /// <summary>Store — niveau, 0 = remonté à fond, 100 = descendu.</summary>
    public static readonly ControlPoint Blind = new("blind", LiveArray.Blind, 0, BlindArray, 0f, 100f);

    /// <summary>
    /// Température — consigne RELATIVE (écart réglé par l'utilisateur, ex. -1, +1.5), pas une température absolue.
    /// La plage ±3 °C est une hypothèse prudente (non documentée par le constructeur).
    /// </summary>
    public static readonly ControlPoint TemperatureSetpoint = new("temperature", LiveArray.Temperature, 14, TemperatureArray, -3f, 3f,
        FeedbackOffset: 45, AutoBits: NullDataBits);

    public static Guid Uuid(uint first) => new($"{first:x8}-0000-0000-0000-{UuidSuffix}");

    /// <summary>Vrai si l'UUID appartient à la famille du produit (suffixe ...00137e5a8eef).</summary>
    public static bool IsProductUuid(Guid uuid) =>
        uuid.ToString("D").EndsWith(UuidSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Construit la trame de 8 octets pour écrire <paramref name="value"/> sur un point (valeur bornée).</summary>
    public static byte[] EncodeCommand(ControlPoint point, float value)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "La valeur doit être un nombre fini.");
        return EncodeCommand((ushort)point.Array, point.Offset, point.Clamp(value));
    }

    /// <summary>Trame brute : uint16 LE tableau, uint16 LE offset, float32 LE valeur.</summary>
    public static byte[] EncodeCommand(ushort arrayId, ushort offset, float value)
    {
        var buffer = new byte[CommandLength];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), arrayId);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), offset);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(4, 4), value);
        return buffer;
    }

    /// <summary>
    /// Trame qui passe le point en mode Auto : même (tableau, offset) qu'une consigne, valeur NaN
    /// (cahier des charges §5.3). Pour revenir en manuel, il suffit d'écrire une valeur numérique.
    /// </summary>
    public static byte[] EncodeAuto(ControlPoint point)
    {
        if (point.AutoBits is not { } bits)
            throw new ArgumentException($"Le point « {point.Key} » n'a pas de mode Auto.", nameof(point));
        var buffer = new byte[CommandLength];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), (ushort)point.Array);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), point.Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), bits);
        return buffer;
    }

    /// <summary>
    /// Vrai si la consigne relue est NaN, ce que l'app mobile interprète comme le mode Auto
    /// (pour un point qui le prend en charge).
    /// </summary>
    public static bool IsAuto(ControlPoint point, ReadOnlySpan<byte> arrayData)
    {
        if (!point.SupportsAuto || arrayData.Length < point.Offset + 4)
            return false;
        return float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(arrayData.Slice(point.Offset, 4)));
    }

    /// <summary>Valeur réellement appliquée par le module (registre de retour), null si absente.</summary>
    public static float? DecodeFeedback(ControlPoint point, ReadOnlySpan<byte> arrayData) =>
        point.FeedbackOffset is { } offset ? DecodeFloat(arrayData, offset) : null;

    /// <summary>
    /// Lit un float32 little-endian à l'offset donné. Renvoie null si le tableau est trop court
    /// ou si la valeur n'est pas disponible (NaN, ex. motif 0xffc00000, ou infini).
    /// </summary>
    public static float? DecodeFloat(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || data.Length < offset + 4)
            return null;
        var value = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));
        return float.IsFinite(value) ? value : null;
    }

    public static float? Decode(ControlPoint point, ReadOnlySpan<byte> arrayData) => DecodeFloat(arrayData, point.Offset);

    /// <summary>Adresse BLE 48 bits -> "AA:BB:CC:11:22:33".</summary>
    public static string FormatAddress(ulong address) =>
        string.Join(':', Enumerable.Range(0, 6).Select(i => ((address >> (8 * (5 - i))) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>Six octets hexadécimaux, contigus ou séparés uniformément par « : » ou « - ».</summary>
    public static bool TryParseAddress(string? text, out ulong address)
    {
        address = 0;
        if (text is null || text.Length is not (12 or 17))
            return false;
        ulong value = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text.Length == 17 && i % 3 == 2)
            {
                if (text[i] != text[2] || text[i] is not (':' or '-'))
                    return false;
                continue;
            }
            if (!char.IsAsciiHexDigit(text[i]))
                return false;
            value = (value << 4) | (uint)Uri.FromHex(text[i]);
        }
        if (value is 0 or 0xFFFFFFFFFFFFUL)
            return false;
        address = value;
        return true;
    }

    public static string ToHex(ReadOnlySpan<byte> data) => Convert.ToHexString(data);
}
