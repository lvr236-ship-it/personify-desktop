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
        Console.WriteLine("  personify-cli read <adresse>    lit l'état d'un module, ex. read AA:BB:CC:11:22:33");
        return 1;
}

static async Task<int> ScanAsync(int seconds)
{
    Console.WriteLine($"Scan BLE pendant {seconds} s…");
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
    if (!Protocol.TryParseAddress(addressText, out var address))
    {
        Console.Error.WriteLine("Adresse invalide.");
        return 1;
    }

    Log.Echo = Console.WriteLine;
    await using var client = new PersonifyClient(address);
    var done = new TaskCompletionSource<ModuleState>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.StateUpdated += (_, state) => done.TrySetResult(state);
    client.Start();

    var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(45)));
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
