using PersonifyFromPC.App;
using PersonifyFromPC.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Tests;

public class RoomMenuTests
{
    private const ulong Address = 0xAABBCC112233;
    private static readonly WindowsAssociation A = new("id-a", Protocol.FormatAddress(Address), "Bureau 1",
        true, DevicePairingProtectionLevel.EncryptionAndAuthentication, 1);
    private static readonly WindowsAssociation B = A with
        { EndpointId = "id-b", AddressText = Protocol.FormatAddress(Address + 1), Name = "Bureau 2" };

    private static DiscoveredModule Ad(ulong address = Address, string? name = "Bureau 1", short rssi = -67) =>
        new(address, BluetoothAddressType.Public, name, rssi, DateTimeOffset.UtcNow);

    private sealed record Scan(Action<DiscoveredModule> Seen, Action<string> Failed) : IDisposable
    {
        public bool Stopped { get; private set; }
        public void Dispose() => Stopped = true;
    }

    private sealed class Endpoint(ConfirmedRoom room) : IRoomConnection
    {
        private readonly DispatchGate _gate = new();
        public ConfirmedRoom Room => room;
        public Task BeforeDispatch = Task.CompletedTask;
        public Task Cleanup = Task.CompletedTask;
        public int Writes;
        public int Starts;
        public bool Disposed;
        public event EventHandler<LinkStatus>? StatusChanged;
        public event EventHandler<ModuleState>? StateUpdated { add { } remove { } }
        public void Start() => Starts++;
        public void RetryNow() { }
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
        public int Reads, Saves;
        public Func<CancellationToken, Task<WindowsAssociation[]>> Inventory = _ => Task.FromResult(new[] { A, B });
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
            Vm = new(Settings, Menu, a => a(), () => Saves++, async (address, label, pinned, ct) =>
            {
                Reads++;
                return ConfirmedRoom.Resolve(await Inventory(ct), address, label, pinned);
            }, room =>
            {
                var endpoint = new Endpoint(room);
                Connections.Add(endpoint);
                return endpoint;
            });
        }
        public void Choose(params DiscoveredModule[] ads)
        {
            Menu.IsOpen = true;
            foreach (var ad in ads) Scanner.Seen(ad);
            Vm.SelectRoom(Menu.Rooms[^1]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Selection_updates_header_preferences_and_closes_without_reading_Windows(bool fails)
    {
        var f = new Fixture(new() { Favorites = [new SavedRoom { Address = A.AddressText!, Name = "Ancien nom" }] });
        f.Inventory = _ => fails ? Task.FromException<WindowsAssociation[]>(new InvalidOperationException("private"))
            : Task.FromResult(Array.Empty<WindowsAssociation>());
        f.Menu.IsOpen = true;
        Assert.Empty(f.Menu.Favorites);
        f.Scanner.Seen(Ad());
        var row = Assert.Single(f.Menu.Favorites);
        f.Scanner.Seen(Ad(name: "Atelier", rssi: -48));
        Assert.Same(row, Assert.Single(f.Menu.Favorites));
        Assert.Equal((short)-48, row.Rssi);
        f.Vm.SelectRoom(row);
        Assert.Equal("Atelier", f.Vm.RoomName);
        Assert.Equal("Atelier", f.Settings.LastName);
        Assert.Equal(1, f.Saves);
        Assert.False(f.Menu.IsOpen);
        Assert.True(f.Scanner.Stopped);
        Assert.Equal(0, f.Reads);
        Assert.Empty(f.Connections);
        Assert.False(f.Vm.IsConnected);
        f.Vm.LightLevel = 75;
        await f.Vm.Light.SetAutoFromUserAsync(true);
        Assert.False(f.Vm.Light.Known);
        Assert.False(f.Vm.LightAuto);

        await f.Vm.ConnectSelectedAsync();
        Assert.Equal(1, f.Reads);
        Assert.Contains(fails ? "inventaire" : "Aucune association", f.Vm.BannerText);
        Assert.DoesNotContain("private", f.Vm.BannerText);
        Assert.Equal("Atelier", f.Vm.RoomName);
        Assert.Equal("Connecter", f.Vm.ConnectButtonText);
        Assert.False(f.Vm.IsConnected);
        Assert.Empty(f.Connections);
    }

    [Theory]
    [InlineData(null, "Salle sans nom lisible", "nom lisible")]
    [InlineData("Bureau 1", "Bureau 1", "semblables")]
    [InlineData("Burèau-1", "Burèau-1", "semblables")]
    public async Task Unnamed_or_similar_rows_can_be_chosen_but_cannot_authorize(string? label, string display, string reason)
    {
        var f = new Fixture();
        f.Choose(Ad(), Ad(Address + 1, label));
        Assert.Equal(display, f.Vm.RoomName);
        Assert.Equal(display, f.Settings.LastName);
        Assert.False(f.Menu.IsOpen);
        Assert.False(f.Vm.ShowBanner);
        Assert.Equal(0, f.Reads);
        await f.Vm.ConnectSelectedAsync();
        Assert.Contains(reason, f.Vm.BannerText);
        Assert.Equal(display, f.Vm.RoomName);
        Assert.Empty(f.Connections);
    }

    [Fact]
    public async Task Only_Connecter_opens_the_exact_verified_endpoint_and_a_restored_label_cannot_connect()
    {
        var f = new Fixture(new() { LastName = "Bureau 2", LastAddress = B.AddressText });
        Assert.Equal("Bureau 2", f.Vm.RoomName);
        await f.Vm.ConnectSelectedAsync();
        Assert.Equal(0, f.Reads);
        f.Choose(Ad(Address + 1, "Bureau 2", -30), Ad(name: " bureau   1 ", rssi: -84));
        Assert.Empty(f.Connections);
        await f.Vm.ConnectSelectedAsync();
        var endpoint = Assert.Single(f.Connections);
        Assert.Equal(A.EndpointId, endpoint.Room.EndpointId);
        Assert.Equal(1, endpoint.Starts);
        Assert.False(f.Vm.IsConnected);
        endpoint.Report(LinkState.Connected);
        f.Vm.BlindLevel = 50;
        await f.Vm.Blind.FlushPendingAsync();
        Assert.Equal(1, endpoint.Writes);
        await f.Vm.ReleaseAsync();
        Assert.Equal("bureau 1", f.Vm.RoomName);
        Assert.False(f.Vm.IsConnected);
        f.Inventory = _ => Task.FromResult(new[] { A with { EndpointId = "replacement" } });
        await f.Vm.ConnectSelectedAsync();
        Assert.Single(f.Connections);
        Assert.Equal(LinkState.Blocked, f.Vm.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_lookup_after_release_or_reselection_cannot_start_or_retarget(bool reselect)
    {
        var f = new Fixture();
        var slow = new TaskCompletionSource<WindowsAssociation[]>();
        CancellationToken old = default;
        f.Inventory = ct => { old = ct; return slow.Task; };
        f.Choose(Ad());
        var obsolete = f.Vm.ConnectSelectedAsync();
        if (reselect) f.Choose(Ad(Address + 1, "Bureau 2"));
        else await f.Vm.ReleaseAsync();
        Assert.True(old.IsCancellationRequested);
        Assert.Empty(f.Connections);
        f.Inventory = _ => Task.FromResult(new[] { A, B });
        await f.Vm.ConnectSelectedAsync();
        slow.SetResult([A]);
        await obsolete;
        Assert.Equal(reselect ? B.EndpointId : A.EndpointId, Assert.Single(f.Connections).Room.EndpointId);
        Assert.Equal(reselect ? B.Name : A.Name, f.Vm.RoomName);
    }

    [Fact]
    public async Task Reselect_revokes_inflight_Auto_and_debounce_before_old_release_finishes()
    {
        var f = new Fixture();
        f.Choose(Ad());
        await f.Vm.ConnectSelectedAsync();
        var old = Assert.Single(f.Connections);
        old.Report(LinkState.Connected);
        var checkedWrite = new TaskCompletionSource();
        var cleanup = new TaskCompletionSource();
        old.BeforeDispatch = checkedWrite.Task;
        old.Cleanup = cleanup.Task;
        f.Vm.LightLevel = 23;
        var inFlight = f.Vm.Temperature.SetAutoFromUserAsync(true);
        Assert.False(inFlight.IsCompleted);

        f.Choose(Ad(Address + 1, "Bureau 2"));
        Assert.True(old.Disposed);
        Assert.False(f.Menu.IsOpen);
        Assert.Equal(B.Name, f.Vm.RoomName);
        old.Report(LinkState.Connected);
        Assert.False(f.Vm.IsConnected);
        Assert.False(f.Vm.Light.Known);
        Assert.False(f.Vm.TemperatureAuto);
        var connectB = f.Vm.ConnectSelectedAsync();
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_observed_label_or_address_collision_during_verification_blocks_only_connection(bool rename)
    {
        var f = new Fixture();
        var pending = new TaskCompletionSource<WindowsAssociation[]>();
        f.Inventory = _ => pending.Task;
        f.Choose(Ad());
        var verify = f.Vm.ConnectSelectedAsync();
        f.Menu.IsOpen = true;
        f.Scanner.Seen(Ad(name: "Bureau 3") with
            { AddressType = rename ? BluetoothAddressType.Public : BluetoothAddressType.Random });
        f.Scanner.Seen(Ad());
        pending.SetResult([A]);
        await verify;
        Assert.Empty(f.Connections);
        Assert.Equal("Bureau 1", f.Vm.RoomName);
        Assert.Equal(LinkState.Blocked, f.Vm.State);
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
    public void Closing_stops_the_scanner_and_discards_late_events_and_stale_row_clicks()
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
        f.Vm.SelectRoom(oldRow);
        Assert.True(f.Menu.IsOpen);
        Assert.False(f.Vm.HasModule);
        Assert.Equal(0, f.Saves);
        Assert.Equal(0, f.Reads);
    }
}
