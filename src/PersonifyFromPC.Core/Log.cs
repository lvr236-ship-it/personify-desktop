namespace PersonifyFromPC.Core;

/// <summary>
/// Journal texte minimal dans %APPDATA%\PersonifyFromPC\log.txt (utile pour diagnostiquer
/// les connexions BLE). Ne lève jamais d'exception.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private const long MaxBytes = 512 * 1024;

    public static string FilePath => Path.Combine(AppSettings.Folder, "log.txt");

    /// <summary>Copie optionnelle vers la console (utilisée par l'outil en ligne de commande).</summary>
    public static Action<string>? Echo { get; set; }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERR ", ex is null ? message : $"{message} — {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}";
        Echo?.Invoke(line);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Journalisation au mieux : ne jamais casser l'application pour un log.
        }
    }
}
