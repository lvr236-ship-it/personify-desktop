using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

public sealed class MainViewModel : ObservableObject
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    public const double TemperatureStep = 0.5;

    private readonly Dispatcher _dispatcher;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _countdown;
    private readonly DispatcherTimer _noticeTimer;
    private PersonifyClient? _client;
    private ConfirmedRoom? _selected;
    private LinkStatus _status = new(LinkState.Stopped, "Aucun module choisi");
    private string _notice = "";

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = Snapshot.Demo ? DemoData.Settings() : AppSettings.Load();
        Menu = new RoomMenuViewModel(_settings, () => _selected?.EndpointId);

        Light = new ControlChannel(Protocol.Light, TimeSpan.FromMilliseconds(250), SendAsync, SendAutoAsync);
        Blind = new ControlChannel(Protocol.Blind, TimeSpan.FromMilliseconds(250), SendAsync);
        Temperature = new ControlChannel(Protocol.TemperatureSetpoint, TimeSpan.FromMilliseconds(600), SendAsync, SendAutoAsync);
        Light.Changed += () => OnPropertiesChanged(nameof(LightLevel), nameof(LightText), nameof(LightAuto));
        Blind.Changed += () => OnPropertiesChanged(nameof(BlindLevel), nameof(BlindText));
        Temperature.Changed += () => OnPropertiesChanged(nameof(TemperatureText), nameof(TemperatureAuto),
            nameof(CanDecreaseTemperature), nameof(CanIncreaseTemperature));

        _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) => OnPropertyChanged(nameof(StatusText));
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); Notice = ""; };
    }

    public const string RepositoryUrl = "https://github.com/lvr236-ship-it/personify-desktop";

    public RoomMenuViewModel Menu { get; }
    public ControlChannel Light { get; }
    public ControlChannel Blind { get; }
    public ControlChannel Temperature { get; }

    // --- Pièce -------------------------------------------------------------------------------

    public bool HasModule => _selected is not null || Snapshot.Demo;
    public string RoomName => _selected?.Name ?? (Snapshot.Demo ? "Bureau 1" : "Choisir une pièce");
    public string RoomHint => _selected is { } r ? $"{r.Name} · {Protocol.FormatAddress(r.Address)}\nChanger de pièce" : "Choisir une pièce";

    // --- Connexion ---------------------------------------------------------------------------

    public LinkState State => _status.State;
    public bool IsConnected => _status.State == LinkState.Connected;
    public bool IsRunning => _status.State is LinkState.Connecting or LinkState.Connected or LinkState.WaitingRetry;

    public string StatusText => _status.State switch
    {
        LinkState.Connected => "Connecté",
        LinkState.Connecting => "Connexion…",
        LinkState.Blocked => "Connexion bloquée",
        LinkState.WaitingRetry when _status.NextAttempt is { } next =>
            $"Nouvel essai dans {Math.Max(0, (int)Math.Ceiling((next - DateTimeOffset.Now).TotalSeconds))} s",
        LinkState.WaitingRetry => "Nouvel essai…",
        _ => HasModule ? "Déconnecté" : "Aucune pièce sélectionnée",
    };

    public Brush StatusBrush => (Brush)Application.Current.FindResource(_status.State switch
    {
        LinkState.Connected => "StatusOk",
        LinkState.Connecting => "StatusBusy",
        LinkState.WaitingRetry or LinkState.Blocked => "StatusError",
        _ => "StatusIdle",
    });

    public bool IsBusy => _status.State is LinkState.Connecting or LinkState.WaitingRetry;

    public bool ShowBanner => _status.State is LinkState.WaitingRetry or LinkState.Blocked;
    public bool CanRetry => _status.State == LinkState.WaitingRetry;
    public string BannerText => _status.Message;
    public string ConnectButtonText => IsRunning ? "Libérer" : "Choisir";
    public string ConnectButtonToolTip => IsRunning
        ? "Couper la connexion pour laisser le téléphone se connecter au module"
        : "Afficher les salles associées à ce PC";

    public string Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value))
                OnPropertyChanged(nameof(ShowNotice));
        }
    }

    public bool ShowNotice => !string.IsNullOrEmpty(_notice);

    // --- Valeurs -----------------------------------------------------------------------------

    public double LightLevel
    {
        get => Light.Value;
        set => Light.SetFromUser(Math.Round(value));
    }

    public string LightText => Light.IsAuto
        ? (Light.Known ? $"Auto · {Light.Value:0} %" : "Auto")
        : Light.Known ? $"{Light.Value:0} %" : "n/a";

    /// <summary>Interrupteur Auto de la lumière (cocher = consigne NaN, décocher = repasser en manuel).</summary>
    public bool LightAuto
    {
        get => Light.IsAuto;
        set => _ = Light.SetAutoFromUserAsync(value);
    }

    public double BlindLevel
    {
        get => Blind.Value;
        set => Blind.SetFromUser(Math.Round(value));
    }

    public string BlindText => !Blind.Known ? "n/a"
        : Blind.Value <= 0 ? "Remonté"
        : Blind.Value >= 100 ? "Descendu"
        : $"{Blind.Value:0} %";

    public string TemperatureText => Temperature.IsAuto
        ? (Temperature.Known ? "Auto · " + FormatSigned(Temperature.Value) + " °C" : "Auto")
        : Temperature.Known ? FormatSigned(Temperature.Value) + " °C" : "n/a";

    /// <summary>Interrupteur Auto de la consigne de température.</summary>
    public bool TemperatureAuto
    {
        get => Temperature.IsAuto;
        set => _ = Temperature.SetAutoFromUserAsync(value);
    }
    public bool CanDecreaseTemperature => IsConnected && (!Temperature.Known || Temperature.Value > Protocol.TemperatureSetpoint.Min);
    public bool CanIncreaseTemperature => IsConnected && (!Temperature.Known || Temperature.Value < Protocol.TemperatureSetpoint.Max);

    public static string FormatSigned(double value)
    {
        var rounded = Math.Round(value * 2, MidpointRounding.AwayFromZero) / 2; // pas de 0,5
        if (Math.Abs(rounded) < 0.01)
            return "0";
        var text = Math.Abs(rounded).ToString("0.#", French);
        return rounded > 0 ? "+" + text : "−" + text;
    }

    // --- Actions -----------------------------------------------------------------------------

    public void SelectRoom(ConfirmedRoom room)
    {
        if (Snapshot.Demo || _client is not null)
            return;
        _selected = room;
        Log.Info($"Pièce choisie : {room.Name} ({Protocol.FormatAddress(room.Address)})");
        Notice = "";
        OnPropertiesChanged(nameof(HasModule), nameof(RoomName), nameof(RoomHint));
        Connect(room);
    }

    public void RetryNow() => _client?.RetryNow();

    public void StepTemperature(int direction)
    {
        var current = Temperature.Known ? Temperature.Value : 0;
        Temperature.SetFromUser(current + direction * TemperatureStep);
    }

    public void ResetTemperature() => Temperature.SetFromUser(0);

    /// <summary>Captures de la documentation : affiche un état fictif sans toucher au Bluetooth.</summary>
    public void ShowDemo()
    {
        ApplyStatus(null, new LinkStatus(LinkState.Connected, "Connecté"));
        Light.SetFromDevice(70);
        Blind.SetFromDevice(0);
        Temperature.SetFromDevice(0.5f);
    }

    private void Connect(ConfirmedRoom confirmed)
    {
        var client = new PersonifyClient(confirmed);
        client.StatusChanged += (_, status) => _dispatcher.BeginInvoke(() => ApplyStatus(client, status));
        client.StateUpdated += (_, state) => _dispatcher.BeginInvoke(() => ApplyState(client, state));
        _client = client;
        ApplyStatus(client, new LinkStatus(LinkState.Connecting, "Connexion au module…"));
        client.Start();
    }

    public async Task ReleaseAsync()
    {
        var client = _client;
        _client = null;
        _selected = null;
        OnPropertiesChanged(nameof(HasModule), nameof(RoomName), nameof(RoomHint));
        Light.Reset();
        Blind.Reset();
        Temperature.Reset();
        ApplyStatus(null, new LinkStatus(LinkState.Stopped, "Déconnecté"));
        if (client is not null)
            await client.DisposeAsync();
    }

    private void ApplyStatus(PersonifyClient? source, LinkStatus status)
    {
        if (source is not null && !ReferenceEquals(source, _client))
            return; // événement d'une ancienne connexion
        _status = status;
        if (status.State == LinkState.WaitingRetry)
            _countdown.Start();
        else
            _countdown.Stop();
        OnPropertiesChanged(nameof(State), nameof(IsConnected), nameof(IsRunning), nameof(StatusText), nameof(StatusBrush),
            nameof(ShowBanner), nameof(CanRetry), nameof(BannerText), nameof(IsBusy), nameof(ConnectButtonText), nameof(ConnectButtonToolTip),
            nameof(CanDecreaseTemperature), nameof(CanIncreaseTemperature));
    }

    private void ApplyState(PersonifyClient source, ModuleState state)
    {
        if (!ReferenceEquals(source, _client))
            return;
        Light.SetFromDevice(state.LightAuto ? state.LightFeedback : state.Light, state.LightAuto);
        Blind.SetFromDevice(state.Blind);
        Temperature.SetFromDevice(state.TemperatureAuto ? state.TemperatureFeedback : state.TemperatureSetpoint, state.TemperatureAuto);
    }

    private async Task SendAsync(ControlPoint point, float value)
    {
        var client = _client;
        if (client is null)
            return;
        var outcome = await client.WriteAsync(point, value);
        if (!outcome.Success)
            ShowNoticeMessage($"Commande non envoyée : {outcome.Message}");
    }

    private async Task SendAutoAsync(ControlPoint point)
    {
        var client = _client;
        if (client is null)
            return;
        var outcome = await client.WriteAutoAsync(point);
        if (!outcome.Success)
            ShowNoticeMessage($"Mode Auto non envoyé : {outcome.Message}");
    }

    private void ShowNoticeMessage(string message)
    {
        Notice = message;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }
}
