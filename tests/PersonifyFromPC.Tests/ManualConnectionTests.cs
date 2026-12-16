using System.Security;
using PersonifyFromPC.App;
using PersonifyFromPC.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Tests;

public class ManualConnectionTests
{
    private const ulong Address = 0xAABBCC112233;
    private const BluetoothAddressType Type = BluetoothAddressType.Random;
    private static readonly NativeBond Strong = new("opened", true, DevicePairingProtectionLevel.EncryptionAndAuthentication);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // Seulement la frontière WinRT : aucune décision d'autorisation dans le faux pilote.
    private sealed class Handle(CancellationToken ct) : GattLink(ct)
    {
        internal PeerIdentity Identity = new("opened", Address, Type);
        internal NativeBond Snapshot = Strong;
        internal Func<Task<NativeBond?>> Query = () => Task.FromResult<NativeBond?>(Strong);
        internal bool TransportProtected = true;
        internal bool IsConnected = true;
        internal string? DeniedAt;
        internal List<string> Calls = [];
        internal List<byte[]> Submitted = [];
        internal override PeerIdentity Peer => Identity;
        internal override NativeBond CurrentBond => Snapshot;
        internal override bool Connected => IsConnected;
        internal override bool CommandProtected => TransportProtected;
        internal override Task<string?> DiscoverAsync(bool protectedReads, CancellationToken token)
        {
            Calls.Add(protectedReads ? "cli" : "discover");
            if (DeniedAt == "discover") throw new SecurityException("Accès GATT refusé");
            return Task.FromResult<string?>(null);
        }
        internal override Task<byte[]?> ReadArrayAsync(Guid uuid, CancellationToken token)
        {
            Calls.Add("read:" + uuid);
            if (DeniedAt == "read") throw new UnauthorizedAccessException();
            return Task.FromResult<byte[]?>(new byte[64]);
        }
        internal override Task<NativeBond?> ReadBondAsync(CancellationToken token)
        {
            Calls.Add("bond");
            return Query();
        }
        internal override Task<bool> PrepareProtectedCommandAsync(CancellationToken token)
        {
            Calls.Add("protect");
            if (DeniedAt == "protect") throw new UnauthorizedAccessException();
            return Task.FromResult(TransportProtected);
        }
        internal override Task<GattCommunicationStatus> SubmitAsync(byte[] payload, CancellationToken token)
        {
            Submitted.Add(payload);
            return Task.FromResult(DeniedAt == "write" ? GattCommunicationStatus.AccessDenied : GattCommunicationStatus.Success);
        }
        public override void Dispose() => Ended.TrySetResult(null);
    }

    private sealed class Radio
    {
        internal Handle Link = null!;
        internal Action<Handle>? Configure;
        internal bool DenyOpen;
        internal List<(ulong, BluetoothAddressType)> Opens = [];
        internal PersonifyClient Client(ManualRoom room, Action<Action>? post = null) =>
            new(room, post ?? (a => a()), (address, type, token) =>
            {
                Opens.Add((address, type));
                if (DenyOpen) throw new UnauthorizedAccessException();
                Link = new(token);
                Configure?.Invoke(Link);
                return Task.FromResult<GattLink?>(Link);
            }, _ => Task.FromResult<string?>(null)) { PollInterval = TimeSpan.FromHours(1) };
    }

    private static Task<LinkState> NextState(PersonifyClient client)
    {
        var result = new TaskCompletionSource<LinkState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? _, LinkStatus status)
        {
            if (status.State is LinkState.Connecting or LinkState.Stopped) return;
            client.StatusChanged -= Observe;
            result.TrySetResult(status.State);
        }
        client.StatusChanged += Observe;
        return result.Task.WaitAsync(Timeout);
    }

    private static async Task<LinkState> StartAsync(PersonifyClient client)
    {
        var next = NextState(client);
        client.Start();
        return await next;
    }

    [Fact]
    public async Task Click_without_inventory_reaches_typed_native_open_and_reads_before_checking_authority()
    {
        var radio = new Radio { Configure = h => h.Query = () => Task.FromResult<NativeBond?>(null) };
        Action<DiscoveredModule> seen = null!;
        var settings = new AppSettings();
        var menu = new RoomMenuViewModel(settings, (receive, _) => { seen = receive; return new NoScan(); });
        PersonifyClient client = null!;
        var final = new TaskCompletionSource<LinkState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new MainViewModel(settings, menu, a => a(), () => { }, room => client = radio.Client(room));
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.StatusText) && vm.State is not (LinkState.Connecting or LinkState.Stopped))
                final.TrySetResult(vm.State);
        };
        menu.IsOpen = true;
        seen(new(Address, BluetoothAddressType.Public, "Même salle", -26, DateTimeOffset.UtcNow));
        seen(new(Address, Type, "Même salle", -98, DateTimeOffset.UtcNow));
        try
        {
            await vm.SelectRoomAsync(menu.Rooms[1]);
            Assert.Equal(LinkState.ReadOnly, await final.Task.WaitAsync(Timeout));
            Assert.True(vm.IsConnected);
            Assert.False(vm.CanWrite);
            Assert.Contains("Libérer et resélectionnez la même salle", vm.BannerText);
            Assert.Equal((Address, Type), Assert.Single(radio.Opens));
            Assert.Equal(new[] { "discover", "read:" + Protocol.TemperatureArray, "read:" + Protocol.LightArray,
                "read:" + Protocol.BlindArray, "bond" }, radio.Link.Calls);
            Assert.NotNull(client.LastState);
            Assert.Null(client.CaptureWriter());
            Assert.False((await client.WriteAsync(Protocol.Light, 10)).Success);
            Assert.False((await client.WriteAutoAsync(Protocol.TemperatureSetpoint)).Success);
            Assert.Empty(radio.Link.Submitted);
        }
        finally { await vm.ReleaseAsync(); }
    }

    private sealed class NoScan : IDisposable { public void Dispose() { } }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Denied_or_insufficient_command_channel_preserves_granted_reads_without_retry(bool denied)
    {
        var radio = new Radio { Configure = h => { h.TransportProtected = false; if (denied) h.DeniedAt = "protect"; } };
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.ReadOnly, await StartAsync(client));
        Assert.NotNull(await client.RefreshAsync());
        Assert.False((await client.WriteAsync(Protocol.Light, 50)).Success);
        Assert.Single(radio.Link.Calls, c => c == "protect");
        Assert.Empty(radio.Link.Submitted);
    }

    [Fact]
    public async Task Release_before_UI_dispatch_never_invokes_the_native_open()
    {
        var radio = new Radio();
        var queued = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = radio.Client(new(Address, Type), scheduled => queued.SetResult(scheduled));
        client.Start();
        var callback = await queued.Task.WaitAsync(Timeout);
        var releasing = client.StopAsync();
        callback();
        await releasing.WaitAsync(Timeout);
        Assert.Empty(radio.Opens);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("discover")]
    [InlineData("read")]
    public async Task Access_denied_is_terminal_without_an_alternate_open_read_or_write(string where)
    {
        var radio = new Radio { DenyOpen = where == "open", Configure = h => h.DeniedAt = where };
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.Blocked, await StartAsync(client));
        client.RetryNow();
        Assert.Single(radio.Opens);
        if (where == "open") return;
        Assert.Equal(where == "discover" ? 1 : 2, radio.Link.Calls.Count);
        Assert.Empty(radio.Link.Submitted);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("type")]
    [InlineData("endpoint")]
    public async Task Wrong_native_identity_cannot_read_or_retarget_a_selection(string change)
    {
        var radio = new Radio();
        var room = new ManualRoom(Address, Type);
        await using (var first = radio.Client(room))
        {
            Assert.Equal(LinkState.Connected, await StartAsync(first));
        }
        radio.Configure = h => h.Identity = change switch
        {
            "address" => h.Identity with { Address = Address + 1 },
            "type" => h.Identity with { Type = BluetoothAddressType.Public },
            _ => h.Identity with { Id = "replacement" }
        };
        await using var second = radio.Client(room);
        Assert.Equal(LinkState.Blocked, await StartAsync(second));
        Assert.Empty(radio.Link.Calls);
    }

    [Theory]
    [InlineData("weak")]
    [InlineData("unpaired")]
    [InlineData("different-id")]
    [InlineData("lost-protection")]
    public async Task Every_manual_and_auto_write_requires_fresh_authority_and_transport(string revoke)
    {
        var radio = new Radio();
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.Connected, await StartAsync(client));
        var link = radio.Link;
        var send = client.CaptureWriter()!;
        Assert.True((await send(Protocol.Light, 70)).Success);
        Assert.True((await send(Protocol.TemperatureSetpoint, null)).Success);
        Assert.Equal(Protocol.EncodeCommand(Protocol.Light, 70), link.Submitted[0]);
        Assert.Equal(Protocol.EncodeAuto(Protocol.TemperatureSetpoint), link.Submitted[1]);
        if (revoke == "lost-protection") link.TransportProtected = false;
        else link.Query = () => Task.FromResult<NativeBond?>(revoke switch
        {
            "weak" => Strong with { Protection = DevicePairingProtectionLevel.Encryption },
            "unpaired" => Strong with { Paired = false },
            _ => Strong with { EndpointId = "other" }
        });
        Assert.False((await send(Protocol.Light, null)).Success);
        Assert.False((await client.WriteAsync(Protocol.Blind, 50)).Success);
        Assert.Equal(LinkState.ReadOnly, client.Status.State);
        Assert.Null(client.CaptureWriter());
        Assert.Equal(2, link.Submitted.Count);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("disconnected")]
    [InlineData("bond")]
    [InlineData("channel")]
    public async Task Revocation_while_fresh_Windows_check_is_pending_prevents_dispatch(string revoke)
    {
        var radio = new Radio();
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.Connected, await StartAsync(client));
        var link = radio.Link;
        var pending = new TaskCompletionSource<NativeBond?>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Query = () => pending.Task;
        var write = client.WriteAutoAsync(Protocol.Light);
        Assert.False(write.IsCompleted);
        Task release = Task.CompletedTask;
        if (revoke == "release") release = client.StopAsync();
        else if (revoke == "disconnected") link.IsConnected = false;
        else if (revoke == "bond") link.Snapshot = Strong with { Paired = false };
        else link.TransportProtected = false;
        pending.SetResult(Strong);
        Assert.False((await write.WaitAsync(Timeout)).Success);
        await release.WaitAsync(Timeout);
        Assert.Empty(link.Submitted);
    }

    [Fact]
    public async Task Native_write_denial_is_terminal_without_an_unprotected_retry()
    {
        var radio = new Radio { Configure = h => h.DeniedAt = "write" };
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.Connected, await StartAsync(client));
        var terminal = NextState(client);
        Assert.False((await client.WriteAsync(Protocol.Light, 70)).Success);
        Assert.Equal(LinkState.Blocked, await terminal);
        Assert.False((await client.WriteAutoAsync(Protocol.Light)).Success);
        Assert.Single(radio.Link.Submitted);
        Assert.Single(radio.Opens);
    }
}
