using System.Globalization;
using PersonifyFromPC.Core;

// Outil de diagnostic en ligne de commande (lecture seule) :
//   personify-cli scan [secondes]     liste les modules Personify à portée
//   personify-cli read <adresse>      se connecte et affiche l'état + les tableaux bruts

Console.OutputEncoding = System.Text.Encoding.UTF8;
var command = args.FirstOrDefault()?.ToLowerInvariant();

switch (command)
{
    case "scan":
        return await ScanAsync(args.Length > 1 && int.TryParse(args[1], out var s) ? s : 10);
    case "read" when args.Length > 1:
        return await ReadAsync(args[1]);
    default:
        Console.WriteLine("Usage :");
        Console.WriteLine("  personify-cli scan [secondes]   liste les modules à portée (nom de pièce, adresse, RSSI)");
        Console.WriteLine("  personify-cli read <adresse>    demande une confirmation physique puis lit l'état du module");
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

static async Task<int> ReadAsync(string addressText)
{
    if (!Protocol.TryParseAddress(addressText, out _))
    {
        Console.Error.WriteLine("Adresse invalide.");
        return 1;
    }

    if (Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Confirmation interactive de la salle requise. Aucune connexion.");
        return 1;
    }
    Console.Write("Saisis l’adresse BLE complète de la salle depuis son étiquette ou l’inventaire autorisé, jamais depuis le scan : ");
    var room = ConfirmedRoom.Confirm(addressText, Console.ReadLine());
    if (room is null)
    {
        Console.Error.WriteLine("Salle non confirmée. Aucune connexion.");
        return 1;
    }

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
