using System.Windows;
using System.Windows.Threading;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Log.Info($"Démarrage v{typeof(App).Assembly.GetName().Version}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Tâche non observée", args.Exception);
            args.SetObserved();
        };
        base.OnStartup(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error($"Exception non gérée : {e.Exception}");
        MessageBox.Show(
            $"Une erreur inattendue s'est produite :\n{e.Exception.Message}\n\nDétails dans {Log.FilePath}",
            "PersonifyFromPC", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
