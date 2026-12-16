using System.Globalization;
using System.Security;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

public sealed class MainViewModel : ObservableObject
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    public const double TemperatureStep = 0.5;

    private readonly Action<Action> _post;
    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly Func<ulong, string, ConfirmedRoom?, CancellationToken, Task<ConfirmedRoom>> _resolve;
    private readonly Func<ConfirmedRoom, IRoomConnection> _open;
    private readonly DispatcherTimer _countdown;
    private readonly DispatcherTimer _noticeTimer;
    private IRoomConnection? _client;
    private RoomChoice? _selected;
    private ConfirmedRoom? _pinned;
    private Action? _cancelLookup;
    private Task _released = Task.CompletedTask;
    private readonly string? _rememberedLabel;
    private LinkStatus _status = new(LinkState.Stopped, "Aucun module choisi");
    private string _notice = "";

    public MainViewModel(Dispatcher dispatcher)
        : this(Snapshot.Demo ? DemoData.Settings() : AppSettings.Load(), dispatcher) { }

    private MainViewModel(AppSettings settings, Dispatcher dispatcher)
        : this(settings, new RoomMenuViewModel(settings, dispatcher), action => dispatcher.BeginInvoke(action),
            settings.Save, RoomInventory.ResolveAsync, room => new PersonifyClient(room)) { }

    internal MainViewModel(AppSettings settings, RoomMenuViewModel menu, Action<Action> post, Action save,
        Func<ulong, string, ConfirmedRoom?, CancellationToken, Task<ConfirmedRoom>> resolve, Func<ConfirmedRoom, IRoomConnection> open)
    {
        (_settings, Menu, _post, _save, _resolve, _open) = (settings, menu, post, save, resolve, open);
        _rememberedLabel = RoomRow.ReadLabel(settings.LastName);

        Light = new ControlChannel(Protocol.Light, TimeSpan.FromMilliseconds(250), CaptureSend);
        Blind = new ControlChannel(Protocol.Blind, TimeSpan.FromMilliseconds(250), CaptureSend);
        Temperature = new ControlChannel(Protocol.TemperatureSetpoint, TimeSpan.FromMilliseconds(600), CaptureSend);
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

    public bool HasModule => _selected is not null;
    public string RoomName => _selected?.Name ?? _rememberedLabel ?? "Choisir une pièce";
    public string RoomHint => HasModule ? "Changer de pièce" : "Choisir une pièce à proximité";

    // --- Connexion ---------------------------------------------------------------------------

    public LinkState State => _status.State;
    public bool IsConnected => _client is not null && _status.State == LinkState.Connected;
    public bool IsRunning => _status.State is LinkState.Connecting or LinkState.Connected or LinkState.WaitingRetry;

    public string StatusText => _status.State switch
    {
        LinkState.Connected => "Connecté",
        LinkState.Connecting => "Connexion…",
        LinkState.Blocked => "Connexion bloquée",
        LinkState.WaitingRetry when _status.NextAttempt is { } next =>
            $"Nouvel essai dans {Math.Max(0, (int)Math.Ceiling((next - DateTimeOffset.Now).TotalSeconds))} s",
        LinkState.WaitingRetry => "Nouvel essai…",
        _ => Snapshot.Demo ? "Démonstration · hors ligne" : HasModule ? "Déconnecté"
            : _rememberedLabel is null ? "Aucune pièce sélectionnée" : "Dernier choix · hors ligne",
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
    public string ConnectButtonText => IsRunning ? "Libérer" : "Connecter";
    public string ConnectButtonToolTip => IsRunning
        ? "Couper la connexion pour laisser le téléphone se connecter au module"
        : "Vérifier l’association Windows et connecter uniquement la salle sélectionnée";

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

    public void SelectRoom(RoomRow row)
    {
        var choice = Menu.ChoiceForClick(row);
        if (choice is null)
            return;
        _ = ReleaseAsync(); // révoque immédiatement ; Connecter attendra la fin de la libération
        _selected = choice;
        _pinned = null;
        Notice = "";
        OnPropertiesChanged(nameof(HasModule), nameof(RoomName), nameof(RoomHint), nameof(StatusText));
        Menu.IsOpen = false;
        if (!Snapshot.Demo)
        {
            _settings.LastName = choice.Name; // affichage seulement ; aucune identité restaurée au démarrage
            _settings.LastAddress = _settings.LastAddressType = null;
            _save();
        }
    }

    public async Task ConnectSelectedAsync()
    {
        var choice = _selected;
        if (Snapshot.Demo || choice is null || IsRunning)
            return;
        var released = ReleaseAsync();
        using var request = new CancellationTokenSource();
        Task callbacks = Task.CompletedTask;
        _cancelLookup = () => callbacks = request.CancelAsync();
        ApplyStatus(null, new LinkStatus(LinkState.Connecting, "Vérification de l’association Windows…"));
        try
        {
            await released.WaitAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (choice.ConnectionIssue is { } issue)
                throw new SecurityException(issue);
            var room = await _resolve(choice.Address, choice.Label!, _pinned, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(choice, _selected))
                return;
            if (choice.ConnectionIssue is { } change)
                throw new SecurityException(change);
            _pinned = room;
            Connect(room);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
                ApplyStatus(null, new(LinkState.Blocked, ex is SecurityException ? ex.Message
                    : "Impossible de vérifier l’inventaire Windows ou d’ouvrir la connexion."));
        }
        finally
        {
            if (!request.IsCancellationRequested) _cancelLookup = null;
            // Ne pas faire attendre le clic de sélection aux rappels d’annulation de Windows.
            await callbacks;
        }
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
        Light.SetFromDevice(70);
        Blind.SetFromDevice(0);
        Temperature.SetFromDevice(0.5f);
    }

    private void Connect(ConfirmedRoom confirmed)
    {
        var client = _open(confirmed);
        client.StatusChanged += (_, status) => _post(() => ApplyStatus(client, status));
        client.StateUpdated += (_, state) => _post(() => ApplyState(client, state));
        _client = client;
        ApplyStatus(client, new LinkStatus(LinkState.Connecting, "Connexion au module…"));
        client.Start();
    }

    public Task ReleaseAsync()
    {
        var client = _client;
        _client = null;
        if (client is not null)
            _released = client.DisposeAsync().AsTask();
        var cancel = _cancelLookup;
        _cancelLookup = null;
        cancel?.Invoke();
        ApplyStatus(null, new LinkStatus(LinkState.Stopped, "Déconnecté"));
        Light.Reset();
        Blind.Reset();
        Temperature.Reset();
        return _released;
    }

    private void ApplyStatus(IRoomConnection? source, LinkStatus status)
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

    private void ApplyState(IRoomConnection source, ModuleState state)
    {
        if (!ReferenceEquals(source, _client))
            return;
        Light.SetFromDevice(state.LightAuto ? state.LightFeedback : state.Light, state.LightAuto);
        Blind.SetFromDevice(state.Blind);
        Temperature.SetFromDevice(state.TemperatureAuto ? state.TemperatureFeedback : state.TemperatureSetpoint, state.TemperatureAuto);
    }

    private Func<ControlPoint, float?, Task>? CaptureSend()
    {
        var client = _client;
        if (!IsConnected || client?.CaptureWriter() is not { } write)
            return null;
        return async (point, value) =>
        {
            if (!IsConnected || !ReferenceEquals(client, _client))
                return;
            var outcome = await write(point, value);
            if (!outcome.Success && ReferenceEquals(client, _client))
                ShowNoticeMessage($"Commande non envoyée : {outcome.Message}");
        };
    }

    private void ShowNoticeMessage(string message)
    {
        Notice = message;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }
}
