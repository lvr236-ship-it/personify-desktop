using System.Text.Json;

namespace PersonifyFromPC.Core;

/// <summary>Une pièce mémorisée (pièce courante ou favori).</summary>
public sealed class SavedRoom
{
    /// <summary>Adresse BLE, ex. "AA:BB:CC:11:22:33" (non affichée dans l'interface).</summary>
    public string Address { get; set; } = "";

    /// <summary>Type d'adresse BLE vu au scan ("Public" ou "Random"), aide Windows à se connecter.</summary>
    public string? AddressType { get; set; }

    /// <summary>Nom publicitaire BLE du module (= nom de la pièce), ex. "Bureau 1".</summary>
    public string? Name { get; set; }

    public static SavedRoom From(DiscoveredModule module) => new()
    {
        Address = module.AddressText,
        AddressType = module.AddressType.ToString(),
        Name = module.Name,
    };
}

/// <summary>Préférences persistées dans %APPDATA%\PersonifyFromPC\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>Adresse du dernier module choisi, ex. "AA:BB:CC:11:22:33".</summary>
    public string? LastAddress { get; set; }

    /// <summary>Type d'adresse BLE vu au scan ("Public" ou "Random").</summary>
    public string? LastAddressType { get; set; }

    /// <summary>Nom publicitaire BLE du dernier module choisi.</summary>
    public string? LastName { get; set; }

    /// <summary>Pièces favorites, affichées en tête du menu même hors de portée.</summary>
    public List<SavedRoom> Favorites { get; set; } = [];

    public bool IsFavorite(string address) =>
        Favorites.Any(f => string.Equals(f.Address, address, StringComparison.OrdinalIgnoreCase));

    /// <summary>Ajoute ou retire un favori ; renvoie le nouvel état.</summary>
    public bool ToggleFavorite(SavedRoom room)
    {
        var existing = Favorites.FirstOrDefault(f => string.Equals(f.Address, room.Address, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Favorites.Remove(existing);
            return false;
        }
        Favorites.Add(room);
        return true;
    }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PersonifyFromPC");

    public static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Warn($"Lecture des préférences impossible : {ex.Message}");
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Warn($"Écriture des préférences impossible : {ex.Message}");
        }
    }
}
