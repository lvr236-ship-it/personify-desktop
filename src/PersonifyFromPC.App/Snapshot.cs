using System.IO;
using PersonifyFromPC.Core;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PersonifyFromPC.App;

/// <summary>
/// Outil de développement : lancé avec <c>--snapshot &lt;dossier&gt;</c>, l'appli enregistre un rendu PNG
/// de ses vues quelques secondes après l'ouverture (captures pour la doc / vérifications).
/// </summary>
public static class Snapshot
{
    public static string? Folder { get; } = ReadFolder();

    /// <summary>Avec <c>--demo</c> (en plus de <c>--snapshot</c>) : données fictives, aucun accès Bluetooth.</summary>
    public static bool Demo { get; } = Folder is not null && Environment.GetCommandLineArgs().Contains("--demo");

    private static string? ReadFolder()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--snapshot");
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    public static void Schedule(Window window, string name, double delaySeconds) =>
        Schedule(window.Content as FrameworkElement, window.Background, name, delaySeconds);

    public static void Schedule(FrameworkElement? element, Brush? background, string name, double delaySeconds)
    {
        if (Folder is null || element is null)
            return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delaySeconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Save(element, background, name);
        };
        timer.Start();
    }

    private static void Save(FrameworkElement root, Brush? background, string name)
    {
        if (root.ActualWidth < 1)
            return;
        // Rendu direct de l'élément : son décalage (marge) est conservé, on l'ajoute des deux côtés.
        // Au moins 2x, quelle que soit la mise à l'échelle de l'écran : captures nettes dans le README.
        var scale = Math.Max(2.0, VisualTreeHelper.GetDpi(root).DpiScaleX);
        var offset = VisualTreeHelper.GetOffset(root);
        var width = root.ActualWidth + 2 * offset.X;
        var height = root.ActualHeight + 2 * offset.Y;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        if (background is not null)
        {
            var fill = new DrawingVisual();
            using (var dc = fill.RenderOpen())
                dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
            bitmap.Render(fill);
        }
        bitmap.Render(root);

        Directory.CreateDirectory(Folder!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Folder!, name + ".png"));
        encoder.Save(file);
    }
}

/// <summary>Pièces fictives pour les captures de la documentation (adresses factices).</summary>
public static class DemoData
{
    public static AppSettings Settings() => new()
    {
        LastAddress = "AA:BB:CC:00:00:01",
        LastAddressType = "Random",
        LastName = "Bureau 1",
        Favorites =
        [
            new SavedRoom { Address = "AA:BB:CC:00:00:01", AddressType = "Random", Name = "Bureau 1" },
            new SavedRoom { Address = "AA:BB:CC:00:00:02", AddressType = "Random", Name = "Salle de réunion" },
        ],
    };

    public static IReadOnlyList<DiscoveredModule> Nearby() =>
    [
        Module(1, "Bureau 1", -55),
        Module(3, "Bureau 2", -68),
        Module(4, "Open Space", -74),
        Module(5, "Bureau 3", -79),
        Module(6, "Espace détente", -88),
    ];

    private static DiscoveredModule Module(int id, string name, short rssi) =>
        new(0xAABBCC000000UL + (ulong)id, Windows.Devices.Bluetooth.BluetoothAddressType.Random, name, rssi, DateTimeOffset.Now);
}
