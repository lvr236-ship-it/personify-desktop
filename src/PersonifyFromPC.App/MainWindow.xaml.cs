using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closingDone;
    private SavedRoom? _candidate;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Coins arrondis Windows 11 malgré l'absence de barre de titre (ignoré sur Windows 10).
        var hwnd = new WindowInteropHelper(this).Handle;
        var preference = DwmRoundCorners;
        _ = DwmSetWindowAttribute(hwnd, DwmWindowCornerPreference, ref preference, sizeof(int));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Snapshot.Demo)
            _vm.ShowDemo();
        else if (!_vm.HasModule)
            Dispatcher.BeginInvoke(() => _vm.Menu.IsOpen = true, DispatcherPriority.ApplicationIdle);

        if (Snapshot.Folder is not null)
        {
            // Mode capture (développement) : écran principal, puis menu des pièces ouvert.
            Snapshot.Schedule(this, "main", 12);
            var open = new DispatcherTimer { Interval = TimeSpan.FromSeconds(13) };
            open.Tick += (_, _) => { open.Stop(); _vm.Menu.IsOpen = true; };
            open.Start();
            Snapshot.Schedule(RoomPopup.Child as FrameworkElement, null, "menu", 18);
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingDone)
            return;
        // Libère proprement la connexion BLE pour que le téléphone puisse reprendre la main.
        e.Cancel = true;
        _closingDone = true;
        _vm.Menu.IsOpen = false;
        Hide();
        try
        {
            await _vm.ReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Fermeture au mieux.
        }
        Close();
    }

    private void OnOpenMenu(object sender, RoutedEventArgs e)
    {
        ClearConfirmation();
        _vm.Menu.IsOpen = true;
    }

    private async void OnSelectRoom(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is RoomRow row)
            await ChooseAsync(row.Room);
    }

    private async Task ChooseAsync(SavedRoom? room)
    {
        _vm.Menu.IsOpen = false;
        ClearConfirmation();
        if (Snapshot.Demo)
            return;
        IsEnabled = false;
        try { await _vm.ReleaseAsync(); }
        finally { IsEnabled = true; }
        if (room is null || _closingDone)
            return;
        _candidate = room;
        Confirmation.Visibility = Visibility.Visible;
        PhysicalId.Focus();
    }

    private void OnConfirmRoom(object sender, RoutedEventArgs e)
    {
        var room = _candidate;
        var physicalId = PhysicalId.Text;
        ClearConfirmation();
        if (room is not null)
            _vm.ConfirmRoom(room, physicalId);
    }

    private void ClearConfirmation()
    {
        _candidate = null;
        PhysicalId.Clear();
        Confirmation.Visibility = Visibility.Collapsed;
    }

    private void OnCancelRoom(object sender, RoutedEventArgs e) => ClearConfirmation();

    private void OnToggleFavorite(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is RoomRow row)
            _vm.Menu.ToggleFavorite(row);
    }

    private void OnOpenRepository(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(MainViewModel.RepositoryUrl) { UseShellExecute = true });

    private void OnMinimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    private async void OnToggleConnection(object sender, RoutedEventArgs e) =>
        await ChooseAsync(_vm.IsRunning ? null : _vm.LastRoom);
    private void OnRetryNow(object sender, RoutedEventArgs e) => _vm.RetryNow();

    private void OnLightOff(object sender, RoutedEventArgs e) => _vm.LightLevel = 0;
    private void OnLightFull(object sender, RoutedEventArgs e) => _vm.LightLevel = 100;
    private void OnBlindUp(object sender, RoutedEventArgs e) => _vm.BlindLevel = 0;
    private void OnBlindDown(object sender, RoutedEventArgs e) => _vm.BlindLevel = 100;
    private void OnTemperatureDown(object sender, RoutedEventArgs e) => _vm.StepTemperature(-1);
    private void OnTemperatureUp(object sender, RoutedEventArgs e) => _vm.StepTemperature(+1);
    private void OnTemperatureReset(object sender, RoutedEventArgs e) => _vm.ResetTemperature();

    private const int DwmWindowCornerPreference = 33;
    private const int DwmRoundCorners = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
