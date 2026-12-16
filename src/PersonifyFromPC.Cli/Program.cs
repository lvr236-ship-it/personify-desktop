using System.Globalization;
using PersonifyFromPC.Core;

// Outil de diagnostic en ligne de commande (lecture seule) :
//   personify-cli scan [secondes]     liste les modules Personify à portée
//   personify-cli rooms              liste l'inventaire Windows vérifié
//   personify-cli read [id-Windows]   choix explicite, puis lecture de l'état

Console.OutputEncoding = System.Text.Encoding.UTF8;
var command = args.FirstOrDefault()?.ToLowerInvariant();

switch (command)
{
    case "scan":
        return await ScanAsync(args.Length > 1 && int.TryParse(args[1], out var s) ? s : 10);
    case "rooms" when args.Length == 1:
    case "read" when args.Length <= 2:
        try
        {
            var rooms = await RoomInventory.ListAsync();
            if (rooms.Count == 0)
            {
                Console.Error.WriteLine("Aucune salle vérifiable dans les associations Windows de ce PC.");
                return 2;
            }
            if (args.Length == 1)
            {
                for (int i = 0; i < rooms.Count; i++)
                    Console.WriteLine($"{i + 1}. {rooms[i].Name} · {Protocol.FormatAddress(rooms[i].Address)}\n   ID Windows : {rooms[i].EndpointId}");
                if (command == "rooms")
                    return 0;
                if (Console.IsInputRedirected)
                {
                    Console.Error.WriteLine("Indique l’ID Windows exact de la salle en argument de read.");
                    return 1;
                }
                Console.Write("Numéro de la salle à lire (Entrée pour annuler) : ");
                if (!int.TryParse(Console.ReadLine(), out int n) || n < 1 || n > rooms.Count)
                    return 1;
                return await ReadAsync(rooms[n - 1]);
            }
            var room = rooms.SingleOrDefault(r => string.Equals(r.EndpointId, args[1], StringComparison.OrdinalIgnoreCase));
            if (room is not null)
                return await ReadAsync(room);
            Console.Error.WriteLine("ID Windows absent de l’inventaire vérifié. Utilise rooms ; une adresse radio ne suffit pas.");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 3;
        }
    default:
        Console.WriteLine("Usage :");
        Console.WriteLine("  personify-cli scan [secondes]   liste les modules à portée (nom de pièce, adresse, RSSI)");
        Console.WriteLine("  personify-cli rooms             liste les salles associées et authentifiées de ce PC");
        Console.WriteLine("  personify-cli read              choisir une salle dans la liste pour lire son état");
        Console.WriteLine("  personify-cli read \"<ID Windows>\"   lire la salle indiquée par son ID exact (commande rooms)");
        return 1;
}

static async Task<int> ScanAsync(int seconds)
{
    Console.WriteLine($"Scan BLE pendant {seconds} s… Les annonces et le signal ne prouvent pas l’identité de la salle.");
    try
    {
        var modules = await DeviceScanner.ScanAsync(TimeSpan.FromSeconds(seconds));
        if (modules.Count == 0)
        {
            Console.WriteLine("Aucun module trouvé.");
            return 2;
        }
        foreach (var m in modules)
            Console.WriteLine($"{m.DisplayName,-20} {m.AddressText}  {m.Rssi,4} dBm  ({m.AddressType})");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 3;
    }
}

static async Task<int> ReadAsync(ConfirmedRoom room)
{
    Log.Echo = Console.WriteLine;
    await using var client = new PersonifyClient(room);
    var done = new TaskCompletionSource<ModuleState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var blocked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.StateUpdated += (_, state) => done.TrySetResult(state);
    client.StatusChanged += (_, status) => { if (status.State == LinkState.Blocked) blocked.TrySetResult(status.Message); };
    client.Start();

    var finished = await Task.WhenAny(done.Task, blocked.Task, Task.Delay(TimeSpan.FromSeconds(45)));
    if (finished == blocked.Task)
    {
        Console.Error.WriteLine(await blocked.Task);
        return 2;
    }
    if (finished != done.Task)
    {
        Console.Error.WriteLine($"Pas de lecture en 45 s : {client.Status.Message}");
        return 2;
    }

    var st = done.Task.Result;
    Console.WriteLine();
    Console.WriteLine($"Lumière       : {Format(st.Light)} %{(st.LightAuto ? " (Auto)" : "")}, appliquée : {Format(st.LightFeedback)} %");
    Console.WriteLine($"Store         : {Format(st.Blind)} %");
    Console.WriteLine($"Consigne temp.: {Format(st.TemperatureSetpoint)} (relative){(st.TemperatureAuto ? " (Auto)" : "")}, appliquée : {Format(st.TemperatureFeedback)}");
    Console.WriteLine($"00020001 ({st.TemperatureRaw.Length} o) : {Protocol.ToHex(st.TemperatureRaw)}");
    Console.WriteLine($"00020002 ({st.LightRaw.Length} o) : {Protocol.ToHex(st.LightRaw)}");
    Console.WriteLine($"00020003 ({st.BlindRaw.Length} o) : {Protocol.ToHex(st.BlindRaw)}");
    return 0;
}

static string Format(float? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "n/a";
