using PersonifyFromPC.App;
using PersonifyFromPC.Core;
using Windows.Devices.Bluetooth;

namespace PersonifyFromPC.Tests;

public class RoomMenuTests
{
    private const ulong Address = 0xAABBCC112233;

    private static DiscoveredModule Ad(ulong address = Address, string? name = "Bureau 1", short rssi = -67) =>
        new(address, BluetoothAddressType.Public, name, rssi, DateTimeOffset.UtcNow);

    private sealed record Scan(Action<DiscoveredModule> Seen, Action<string> Failed) : IDisposable
    {
        public bool Stopped { get; private set; }
        public void Dispose() => Stopped = true;
    }

    private sealed class Endpoint(ManualRoom room) : IRoomConnection
    {
        private readonly DispatchGate _gate = new();
        public ManualRoom Room => room;
        public Task BeforeDispatch = Task.CompletedTask;
        public Task Cleanup = Task.CompletedTask;
        public int Writes;
        public int Starts;
        public bool Disposed;
        public event EventHandler<LinkStatus>? StatusChanged;
        public event EventHandler<ModuleState>? StateUpdated { add { } remove { } }
        public void Start() => Starts++;
        public void RetryNow() { }
        public Task AuthenticateAsync() => Task.CompletedTask;
        public void Report(LinkState state) => StatusChanged?.Invoke(this, new(state, "État simulé"));
        public Func<ControlPoint, float?, Task<WriteOutcome>> CaptureWriter() => async (_, _) =>
        {
            await BeforeDispatch;
            return _gate.Begin(() => { Writes++; return WriteOutcome.Ok; }) ?? new(false, "Libérée");
        };
        public ValueTask DisposeAsync()
        {
            _gate.Revoke();
            Disposed = true;
            return new(Cleanup);
        }
    }

    private sealed class Fixture
    {
        public AppSettings Settings { get; }
        public List<Scan> Scans { get; } = [];
        public List<Endpoint> Connections { get; } = [];
        public Scan Scanner => Scans[^1];
        public int Saves;
        public RoomMenuViewModel Menu { get; }
        public MainViewModel Vm { get; }
        public Fixture(AppSettings? settings = null)
        {
            Settings = settings ?? new();
            Menu = new(Settings, (seen, failed) =>
            {
                var scan = new Scan(seen, failed);
                Scans.Add(scan);
                return scan;
            });
            Vm = new(Settings, Menu, a => a(), () => Saves++, room =>
            {
                var endpoint = new Endpoint(room);
                Connections.Add(endpoint);
                return endpoint;
            });
        }
        public Task Choose(params DiscoveredModule[] ads)
        {
            Menu.IsOpen = true;
            foreach (var ad in ads) Scanner.Seen(ad);
            return Vm.SelectRoomAsync(Menu.Rooms[^1]);
        }
    }

    [Fact]
    public async Task Selection_closes_scan_and_keeps_label_even_when_open_is_refused()
    {
        var f = new Fixture(new() { Favorites = [new SavedRoom { Address = Protocol.FormatAddress(Address), Name = "Ancien nom" }] });
        f.Menu.IsOpen = true;
        Assert.Empty(f.Menu.Favorites);
        f.Scanner.Seen(Ad());
        var row = Assert.Single(f.Menu.Favorites);
        f.Scanner.Seen(Ad(name: "Atelier", rssi: -48));
        Assert.Same(row, Assert.Single(f.Menu.Favorites));
        Assert.Equal((short)-48, row.Rssi);
        await f.Vm.SelectRoomAsync(row);
        Assert.Equal("Atelier", f.Vm.RoomName);
        Assert.Equal("Atelier", f.Settings.LastName);
        Assert.Equal(1, f.Saves);
        Assert.False(f.Menu.IsOpen);
        Assert.True(f.Scanner.Stopped);
        var endpoint = Assert.Single(f.Connections);
        Assert.Equal(Address, endpoint.Room.Address);
        Assert.Equal(1, endpoint.Starts);
        Assert.False(f.Vm.IsConnected);
        f.Vm.LightLevel = 75;
        await f.Vm.Light.SetAutoFromUserAsync(true);
        Assert.False(f.Vm.Light.Known);
        Assert.False(f.Vm.LightAuto);

        endpoint.Report(LinkState.Blocked);
        Assert.Equal("Atelier", f.Vm.RoomName);
        Assert.Equal("Connecter", f.Vm.ConnectButtonText);
        Assert.False(f.Vm.IsConnected);
        Assert.True(f.Vm.ShowBanner);
    }

    [Theory]
    [InlineData(null, "Salle sans nom lisible")]
    [InlineData("Bureau 1", "Bureau 1")]
    [InlineData("Burèau-1", "Burèau-1")]
    public async Task Label_RSSI_and_shared_address_do_not_replace_the_clicked_address_type(string? label, string display)
    {
        var f = new Fixture();
        await f.Choose(Ad(rssi: -30), Ad(Address, label, -90) with { AddressType = BluetoothAddressType.Random });
        Assert.Equal(display, f.Vm.RoomName);
        Assert.Equal(display, f.Settings.LastName);
        Assert.False(f.Menu.IsOpen);
        Assert.False(f.Vm.ShowBanner);
        var target = Assert.Single(f.Connections).Room;
        Assert.Equal(Address, target.Address);
        Assert.Equal(BluetoothAddressType.Random, target.AddressType);
    }

    [Fact]
    public async Task Preferences_never_connect_and_explicit_reopen_keeps_the_same_pin()
    {
        var f = new Fixture(new() { LastName = "Bureau 2", LastAddress = Protocol.FormatAddress(Address + 1) });
        Assert.Equal("Bureau 2", f.Vm.RoomName);
        await f.Vm.ConnectSelectedAsync();
        Assert.Empty(f.Connections);
        await f.Choose(Ad(Address + 1, "Bureau 2", -30), Ad(name: " bureau   1 ", rssi: -84));
        var endpoint = Assert.Single(f.Connections);
        Assert.Equal(Address, endpoint.Room.Address);
        Assert.Equal(1, endpoint.Starts);
        Assert.False(f.Vm.IsConnected);
        endpoint.Report(LinkState.ReadOnly);
        Assert.True(f.Vm.IsConnected);
        Assert.False(f.Vm.CanWrite);
        Assert.Contains("lecture seule", f.Vm.StatusText);
        f.Vm.BlindLevel = 50;
        await f.Vm.Blind.FlushPendingAsync();
        await f.Vm.Light.SetAutoFromUserAsync(true);
        Assert.Equal(0, endpoint.Writes);
        await f.Vm.ReleaseAsync();
        Assert.Equal("bureau 1", f.Vm.RoomName);
        Assert.False(f.Vm.IsConnected);
        await f.Vm.ConnectSelectedAsync();
        Assert.Same(endpoint.Room, f.Connections[1].Room);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pending_selection_cannot_start_after_release_or_newer_selection(bool reselect)
    {
        var f = new Fixture();
        await f.Choose(Ad());
        var cleanup = new TaskCompletionSource();
        f.Connections[0].Cleanup = cleanup.Task;
        var obsolete = f.Choose(Ad(Address + 1, "Bureau 2"));
        var latest = reselect ? f.Choose(Ad(Address + 2, "Bureau 3")) : f.Vm.ReleaseAsync();
        Assert.Single(f.Connections);
        cleanup.SetResult();
        await Task.WhenAll(obsolete, latest);
        Assert.Equal(reselect ? 2 : 1, f.Connections.Count);
        if (reselect) Assert.Equal(Address + 2, f.Connections[1].Room.Address);
        Assert.Equal(reselect ? "Bureau 3" : "Bureau 2", f.Vm.RoomName);
    }

    [Fact]
    public async Task Reselect_revokes_inflight_Auto_and_debounce_before_old_release_finishes()
    {
        var f = new Fixture();
        await f.Choose(Ad());
        var old = Assert.Single(f.Connections);
        old.Report(LinkState.Connected);
        var checkedWrite = new TaskCompletionSource();
        var cleanup = new TaskCompletionSource();
        old.BeforeDispatch = checkedWrite.Task;
        old.Cleanup = cleanup.Task;
        f.Vm.LightLevel = 23;
        var inFlight = f.Vm.Temperature.SetAutoFromUserAsync(true);
        Assert.False(inFlight.IsCompleted);

        var connectB = f.Choose(Ad(Address + 1, "Bureau 2"));
        Assert.True(old.Disposed);
        Assert.False(f.Menu.IsOpen);
        Assert.Equal("Bureau 2", f.Vm.RoomName);
        old.Report(LinkState.Connected);
        Assert.False(f.Vm.IsConnected);
        Assert.False(f.Vm.Light.Known);
        Assert.False(f.Vm.TemperatureAuto);
        Assert.Single(f.Connections);
        cleanup.SetResult();
        await connectB;
        var next = f.Connections[1];
        next.Report(LinkState.Connected);
        await f.Vm.Light.FlushPendingAsync();
        checkedWrite.SetResult();
        await inFlight;
        Assert.Equal(0, old.Writes);
        Assert.Equal(0, next.Writes);
        Assert.False(f.Vm.ShowNotice);
    }

    [Fact]
    public void Closing_during_scanner_start_still_disposes_that_session()
    {
        var scanner = new Scan(_ => { }, _ => { });
        RoomMenuViewModel? menu = null;
        menu = new(new(), (_, _) => { menu!.IsOpen = false; return scanner; });
        menu.IsOpen = true;
        Assert.False(menu.IsOpen);
        Assert.True(scanner.Stopped);
    }

    [Fact]
    public async Task Closing_stops_the_scanner_and_discards_late_events_and_stale_row_clicks()
    {
        var f = new Fixture();
        f.Menu.IsOpen = true;
        var oldScan = f.Scanner;
        oldScan.Seen(Ad());
        var oldRow = Assert.Single(f.Menu.Rooms);
        f.Menu.IsOpen = false;
        Assert.True(oldScan.Stopped);
        f.Menu.IsOpen = true;
        oldScan.Seen(Ad());
        oldScan.Failed("Erreur périmée");
        Assert.Empty(f.Menu.Rooms);
        Assert.DoesNotContain("périmée", f.Menu.Hint);
        f.Scanner.Seen(Ad());
        await f.Vm.SelectRoomAsync(oldRow);
        Assert.True(f.Menu.IsOpen);
        Assert.False(f.Vm.HasModule);
        Assert.Equal(0, f.Saves);
        Assert.Empty(f.Connections);
    }
}
