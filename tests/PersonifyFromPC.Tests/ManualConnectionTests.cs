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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // Seulement la frontière WinRT : aucune décision d'autorisation dans le faux pilote.
    private sealed class Handle(CancellationToken ct) : GattLink(ct)
    {
        internal PeerIdentity Identity = new("opened", Address, Type);
        internal DeviceAccessStatus Grant = DeviceAccessStatus.Allowed;
        internal DeviceAccessStatus CurrentAccess = DeviceAccessStatus.Allowed;
        internal DevicePairingResultStatus PairResult = DevicePairingResultStatus.Paired;
        internal byte? WriteAtt;
        internal Task? HoldWrite;
        internal Action CheckDispatcher = () => { };
        internal Action? OnPair;
        internal bool TransportProtected = true;
        internal bool IsConnected = true;
        internal string? DeniedAt;
        internal List<string> Calls = [];
        internal List<byte[]> Submitted = [];
        internal override PeerIdentity Peer => Identity;
        internal override NativeBond CurrentBond => new(Identity.Id, false, DevicePairingProtectionLevel.None);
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
        internal override Task<DeviceAccessStatus> RequestCommandAccessAsync(CancellationToken token)
        {
            CheckDispatcher();
            Calls.Add("access");
            return Task.FromResult(Grant);
        }
        internal override DeviceAccessStatus CommandAccess => CurrentAccess;
        internal override Task<DevicePairingResultStatus> PairAsync(CancellationToken token)
        {
            CheckDispatcher();
            Calls.Add("pair");
            OnPair?.Invoke();
            return Task.FromResult(PairResult);
        }
        internal override Task<bool> PrepareProtectedCommandAsync(CancellationToken token)
        {
            Calls.Add("protect");
            if (DeniedAt == "protect") throw new UnauthorizedAccessException();
            if (DeniedAt == "auth-discovery") throw new System.Runtime.InteropServices.COMException("ATT", unchecked((int)0x8065000F));
            return Task.FromResult(TransportProtected);
        }
        internal override async Task<(GattCommunicationStatus Status, byte? ProtocolError)> SubmitAsync(byte[] payload, CancellationToken token)
        {
            Submitted.Add(payload);
            if (HoldWrite is { } wait) await wait;
            if (WriteAtt is { } att) return (GattCommunicationStatus.ProtocolError, att);
            return (DeniedAt == "write" ? GattCommunicationStatus.AccessDenied : GattCommunicationStatus.Success, null);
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
    public async Task Unpaired_selection_reads_first_then_one_slider_gesture_submits_one_protected_command()
    {
        var radio = new Radio();
        using var onUi = new ThreadLocal<bool>();
        radio.Configure = h => h.CheckDispatcher = () => Assert.True(onUi.Value);
        Action<DiscoveredModule> seen = null!;
        var settings = new AppSettings();
        var menu = new RoomMenuViewModel(settings, (receive, _) => { seen = receive; return new NoScan(); });
        PersonifyClient client = null!;
        var final = new TaskCompletionSource<LinkState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new MainViewModel(settings, menu, a => a(), () => { }, room => client = radio.Client(room,
            a => { onUi.Value = true; try { a(); } finally { onUi.Value = false; } }));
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
            Assert.Equal(LinkState.Connected, await final.Task.WaitAsync(Timeout));
            Assert.True(vm.IsConnected);
            Assert.True(vm.CanWrite);
            Assert.False(vm.CanAuthenticate);
            await vm.AuthenticateAsync();
            Assert.Equal((Address, Type), Assert.Single(radio.Opens));
            Assert.Equal(new[] { "discover", "read:" + Protocol.TemperatureArray, "read:" + Protocol.LightArray,
                "read:" + Protocol.BlindArray, "access", "protect" }, radio.Link.Calls);
            Assert.NotNull(client.LastState);
            Assert.Empty(radio.Link.Submitted);
            vm.LightLevel = 70;
            await vm.Light.FlushPendingAsync();
            Assert.Equal(Protocol.EncodeCommand(Protocol.Light, 70), Assert.Single(radio.Link.Submitted));
        }
        finally { await vm.ReleaseAsync(); }
    }

    private sealed class NoScan : IDisposable { public void Dispose() { } }

    [Theory]
    [InlineData(DeviceAccessStatus.DeniedByUser, DeviceAccessStatus.Allowed, "utilisateur")]
    [InlineData(DeviceAccessStatus.DeniedBySystem, DeviceAccessStatus.Allowed, "Windows")]
    [InlineData(DeviceAccessStatus.Unspecified, DeviceAccessStatus.Allowed, "ne confirme pas")]
    [InlineData(DeviceAccessStatus.Allowed, DeviceAccessStatus.DeniedByUser, "utilisateur")]
    [InlineData(DeviceAccessStatus.Allowed, DeviceAccessStatus.Unspecified, "ne confirme pas")]
    public async Task Only_a_positive_service_grant_and_current_access_enable_controls(
        DeviceAccessStatus grant, DeviceAccessStatus current, string reason)
    {
        var radio = new Radio { Configure = h => { h.Grant = grant; h.CurrentAccess = current; } };
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.ReadOnly, await StartAsync(client));
        Assert.Contains(reason, client.Status.Message);
        Assert.NotNull(await client.RefreshAsync());
        Assert.Null(client.CaptureWriter());
        Assert.False(client.Status.CanAuthenticate);
        await client.AuthenticateAsync();
        Assert.False((await client.WriteAsync(Protocol.Light, 70)).Success);
        Assert.DoesNotContain("protect", radio.Link.Calls);
        Assert.DoesNotContain("pair", radio.Link.Calls);
        Assert.Single(radio.Link.Calls, c => c == "access");
        Assert.Empty(radio.Link.Submitted);
    }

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
    [InlineData(null)]
    [InlineData(DeviceAccessStatus.DeniedByUser)]
    [InlineData(DeviceAccessStatus.DeniedBySystem)]
    public async Task Automatic_reconnect_requests_access_only_if_first_link_was_lost_before_the_request(DeviceAccessStatus? refusal)
    {
        var radio = new Radio();
        Handle? first = null;
        radio.Configure = h =>
        {
            if (first is not null) return;
            first = h;
            if (refusal is { } denied)
            {
                h.Grant = denied;
                h.CheckDispatcher = () => h.Ended.TrySetResult(null); // coupure pendant la demande remise
            }
        };
        int callbacks = 0;
        await using var client = radio.Client(new(Address, Type), callback =>
        {
            if (Interlocked.Increment(ref callbacks) == 2 && refusal is null)
                first!.IsConnected = false; // après les lectures, avant RequestAccessAsync
            callback();
        });
        var reconnected = new TaskCompletionSource<LinkStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StatusChanged += (_, status) =>
        {
            if (status.State is LinkState.Connected or LinkState.ReadOnly) reconnected.TrySetResult(status);
        };

        Assert.Equal(LinkState.WaitingRetry, await StartAsync(client));
        var final = await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(refusal is null ? LinkState.Connected : LinkState.ReadOnly, final.State);
        Assert.Equal(2, radio.Opens.Count);
        Assert.All(radio.Opens, opened => Assert.Equal((Address, Type), opened));
        Assert.Equal(refusal is null ? 0 : 1, first!.Calls.Count(c => c == "access"));
        Assert.Equal(refusal is null ? 1 : 0, radio.Link.Calls.Count(c => c == "access"));
        Assert.Empty(first.Submitted);
        Assert.Empty(radio.Link.Submitted);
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
    [InlineData("revoked")]
    [InlineData("unknown")]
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
        else link.CurrentAccess = revoke == "unknown" ? DeviceAccessStatus.Unspecified : DeviceAccessStatus.DeniedBySystem;
        Assert.False((await send(Protocol.Light, null)).Success);
        Assert.False((await client.WriteAsync(Protocol.Blind, 50)).Success);
        Assert.Equal(LinkState.ReadOnly, client.Status.State);
        Assert.Null(client.CaptureWriter());
        Assert.Equal(2, link.Submitted.Count);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("disconnected")]
    [InlineData("grant")]
    [InlineData("channel")]
    public async Task Revocation_while_a_write_is_queued_prevents_its_dispatch(string revoke)
    {
        var radio = new Radio();
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.Connected, await StartAsync(client));
        var link = radio.Link;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.HoldWrite = pending.Task;
        var first = client.WriteAsync(Protocol.Light, 50);
        Assert.Single(link.Submitted);
        var write = client.WriteAutoAsync(Protocol.Light);
        Assert.False(write.IsCompleted);
        Task release = Task.CompletedTask;
        if (revoke == "release") release = client.StopAsync();
        else if (revoke == "disconnected") link.IsConnected = false;
        else if (revoke == "grant") link.CurrentAccess = DeviceAccessStatus.DeniedByUser;
        else link.TransportProtected = false;
        pending.SetResult();
        await first.WaitAsync(Timeout);
        Assert.False((await write.WaitAsync(Timeout)).Success);
        await release.WaitAsync(Timeout);
        Assert.Equal(Protocol.EncodeCommand(Protocol.Light, 50), Assert.Single(link.Submitted));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_write_denial_is_terminal_without_pairing_or_unprotected_retry(bool remote)
    {
        var radio = new Radio { Configure = h => { if (remote) h.WriteAtt = 0x08; else h.DeniedAt = "write"; } };
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.Connected, await StartAsync(client));
        var terminal = NextState(client);
        Assert.False((await client.WriteAsync(Protocol.Light, 70)).Success);
        Assert.Equal(LinkState.Blocked, await terminal);
        Assert.Contains(remote ? "périphérique" : "origine non précisée", client.Status.Message);
        await client.AuthenticateAsync();
        Assert.DoesNotContain("pair", radio.Link.Calls);
        Assert.False((await client.WriteAutoAsync(Protocol.Light)).Success);
        Assert.Single(radio.Link.Submitted);
        Assert.Single(radio.Opens);
    }

    [Theory]
    [InlineData(0x05)]
    [InlineData(0x0C)]
    [InlineData(0x0F)]
    public async Task Explicit_ATT_challenge_offers_system_pairing_but_never_replays(int att)
    {
        using var onUi = new ThreadLocal<bool>();
        var radio = new Radio { Configure = h => h.CheckDispatcher = () => Assert.True(onUi.Value) };
        await using var client = radio.Client(new(Address, Type), a =>
        {
            onUi.Value = true;
            try { a(); } finally { onUi.Value = false; }
        });
        Assert.Equal(LinkState.Connected, await StartAsync(client));
        var h = radio.Link;
        var stale = client.CaptureWriter()!;
        h.WriteAtt = (byte)att;
        Assert.False((await stale(Protocol.Light, 80)).Success);
        Assert.Equal(LinkState.ReadOnly, client.Status.State);
        Assert.True(client.Status.CanAuthenticate);
        Assert.DoesNotContain("pair", h.Calls);
        Assert.Null(client.CaptureWriter());
        h.WriteAtt = null;
        await client.AuthenticateAsync();
        Assert.Equal(LinkState.Connected, client.Status.State);
        Assert.Single(h.Calls, c => c == "pair");
        Assert.False((await stale(Protocol.Light, 80)).Success);
        Assert.Single(h.Submitted);
        Assert.True((await client.WriteAsync(Protocol.Light, 25)).Success);
        Assert.Equal(2, h.Submitted.Count);
        Assert.Equal(Protocol.EncodeCommand(Protocol.Light, 25), h.Submitted[1]);
        Assert.Single(radio.Opens);
    }

    [Theory]
    [InlineData("before-pair", 0)]
    [InlineData("cancelled", 1)]
    [InlineData("after-pair", 1)]
    [InlineData("unprotected", 1)]
    public async Task Authentication_never_overrides_refusal_or_missing_protection(string refusal, int pairCount)
    {
        var radio = new Radio { Configure = h => h.DeniedAt = "auth-discovery" };
        await using var client = radio.Client(new(Address, Type));
        Assert.Equal(LinkState.ReadOnly, await StartAsync(client));
        Assert.True(client.Status.CanAuthenticate);
        var h = radio.Link;
        h.DeniedAt = null;
        if (refusal == "before-pair") h.CurrentAccess = DeviceAccessStatus.DeniedByUser;
        if (refusal == "cancelled") h.PairResult = DevicePairingResultStatus.PairingCanceled;
        if (refusal == "after-pair") h.OnPair = () => h.CurrentAccess = DeviceAccessStatus.DeniedBySystem;
        if (refusal == "unprotected") h.OnPair = () => h.TransportProtected = false;
        await client.AuthenticateAsync();
        Assert.Equal(LinkState.ReadOnly, client.Status.State);
        Assert.False(client.Status.CanAuthenticate);
        await client.AuthenticateAsync();
        Assert.Null(client.CaptureWriter());
        Assert.Empty(h.Submitted);
        Assert.Equal(pairCount, h.Calls.Count(c => c == "pair"));
        Assert.Single(radio.Opens);
    }
}
