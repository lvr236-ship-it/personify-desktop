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

    private sealed class MenuFixture
    {
        public List<Scan> Scans { get; } = [];
        public List<ConfirmedRoom> Chosen { get; } = [];
        public int Reads { get; private set; }
        public RoomMenuViewModel Menu { get; }
        public Scan Scanner => Scans[^1];

        public MenuFixture(Func<CancellationToken, Task<IReadOnlyList<ConfirmedRoom>>> read, AppSettings? settings = null)
        {
            Menu = new RoomMenuViewModel(settings ?? new(), (seen, failed) =>
            {
                var scan = new Scan(seen, failed);
                Scans.Add(scan);
                return scan;
            }, ct => { Reads++; return read(ct); });
            Menu.IsOpen = true;
        }

        public Task Click(RoomRow row) =>
            Menu.SelectOnClickAsync(row, room => { Chosen.Add(room); return Task.CompletedTask; });
    }

    [Theory]
    [InlineData(false, "Aucune association")]
    [InlineData(true, "Inventaire Windows indisponible")]
    public async Task Discovery_and_signal_survive_empty_or_failed_inventory_even_for_a_favorite(bool fails, string reason)
    {
        var f = new MenuFixture(_ => fails
            ? Task.FromException<IReadOnlyList<ConfirmedRoom>>(new InvalidOperationException())
            : Task.FromResult<IReadOnlyList<ConfirmedRoom>>([]),
            new AppSettings { Favorites = [new SavedRoom { Address = A.AddressText!, Name = "Ancien nom" }] });
        Assert.Empty(f.Menu.Favorites);
        f.Scanner.Seen(Ad());
        var row = Assert.Single(f.Menu.Favorites);
        Assert.Equal("Bureau 1", row.Name);
        Assert.Equal(0, f.Reads);
        Assert.Empty(f.Chosen);

        await f.Click(row);
        Assert.Equal(1, f.Reads);
        Assert.Empty(f.Chosen);
        Assert.True(f.Menu.IsOpen);
        f.Scanner.Seen(Ad(name: "Atelier", rssi: -48));
        Assert.Same(row, Assert.Single(f.Menu.Favorites));
        Assert.Equal("Atelier", row.Name);
        Assert.Equal((short)-48, row.Rssi);
        Assert.Contains(reason, f.Menu.Hint);
    }

    [Fact]
    public async Task Only_the_clicked_matching_inventory_object_is_delivered()
    {
        var inventory = ConfirmedRoom.FromInventory([B, A]);
        var f = new MenuFixture(_ => Task.FromResult(inventory));
        f.Scanner.Seen(Ad(Address + 1, "Bureau 2", -33));
        f.Scanner.Seen(Ad(name: " bureau   1 ", rssi: -80));
        Assert.Empty(f.Chosen);
        Assert.Equal(0, f.Reads);
        await f.Click(f.Menu.Rooms[1]);
        Assert.Same(inventory.Single(r => r.EndpointId == A.EndpointId), Assert.Single(f.Chosen));
    }

    [Fact]
    public async Task Address_and_label_must_both_agree_and_an_ambiguous_endpoint_is_not_selected()
    {
        var approved = Assert.Single(ConfirmedRoom.FromInventory([A]));
        var inventory = new List<ConfirmedRoom> { approved };
        var f = new MenuFixture(_ => Task.FromResult<IReadOnlyList<ConfirmedRoom>>(inventory));
        f.Scanner.Seen(Ad(Address + 1)); // bon libellé, mauvaise adresse
        await f.Click(Assert.Single(f.Menu.Rooms));
        Assert.Empty(f.Chosen);
        f.Menu.IsOpen = false;
        f.Menu.IsOpen = true;
        f.Scanner.Seen(Ad(name: "Bureau 2")); // bonne adresse, mauvais libellé
        var row = Assert.Single(f.Menu.Rooms);
        await f.Click(row);
        Assert.Empty(f.Chosen);
        f.Scanner.Seen(Ad());
        inventory.Add(approved);
        await f.Click(row);
        Assert.Empty(f.Chosen);
    }

    [Fact]
    public async Task Unnamed_and_indistinguishable_rooms_stay_visible_without_becoming_targets()
    {
        var f = new MenuFixture(_ => Task.FromResult(ConfirmedRoom.FromInventory([A])));
        f.Scanner.Seen(Ad(name: null));
        var row = Assert.Single(f.Menu.Rooms);
        Assert.Equal("Salle sans nom lisible", row.Name);
        await f.Click(row);
        Assert.Contains("nom lisible", f.Menu.Hint);
        f.Scanner.Seen(Ad());
        Assert.Same(row, Assert.Single(f.Menu.Rooms));
        f.Scanner.Seen(Ad(Address + 1, "Burèau-1", -30));
        Assert.Equal(2, f.Menu.Rooms.Count);
        await f.Click(row);
        await f.Click(f.Menu.Rooms[1]);
        Assert.Contains("semblables", f.Menu.Hint);
        Assert.Empty(f.Chosen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Change_of_label_or_address_collision_during_lookup_blocks_handoff(bool rename)
    {
        var pending = new TaskCompletionSource<IReadOnlyList<ConfirmedRoom>>();
        var f = new MenuFixture(_ => pending.Task);
        f.Scanner.Seen(Ad());
        var click = f.Click(Assert.Single(f.Menu.Rooms));
        if (rename)
        {
            f.Scanner.Seen(Ad(name: "Bureau 3"));
            f.Scanner.Seen(Ad());
        }
        else
            f.Scanner.Seen(Ad(name: "Bureau 3") with { AddressType = BluetoothAddressType.Random });
        pending.SetResult(ConfirmedRoom.FromInventory([A]));
        await click;
        Assert.Empty(f.Chosen);
        Assert.True(f.Menu.IsOpen);
    }

    [Fact]
    public void Closing_during_scanner_start_still_disposes_that_session()
    {
        var scanner = new Scan(_ => { }, _ => { });
        RoomMenuViewModel? menu = null;
        menu = new RoomMenuViewModel(new AppSettings(), (_, _) =>
        {
            menu!.IsOpen = false;
            return scanner;
        }, _ => throw new InvalidOperationException());
        menu.IsOpen = true;
        Assert.False(menu.IsOpen);
        Assert.True(scanner.Stopped);
    }

    [Fact]
    public async Task Closing_stops_the_scanner_and_discards_late_events_and_results_after_reopen()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<ConfirmedRoom>>();
        CancellationToken token = default;
        var f = new MenuFixture(ct => { token = ct; return pending.Task; });
        var previous = f.Scanner;
        previous.Seen(Ad());
        var oldRow = Assert.Single(f.Menu.Rooms);
        var click = f.Click(oldRow);
        f.Menu.IsOpen = false;
        Assert.True(previous.Stopped);
        Assert.True(token.IsCancellationRequested);
        f.Menu.IsOpen = true;
        previous.Seen(Ad());
        previous.Failed("Erreur périmée");
        Assert.Empty(f.Menu.Rooms);
        Assert.DoesNotContain("périmée", f.Menu.Hint);
        f.Scanner.Seen(Ad());
        await f.Click(oldRow);
        Assert.Equal(1, f.Reads);
        pending.SetResult(ConfirmedRoom.FromInventory([A]));
        await click;
        Assert.Empty(f.Chosen);
        Assert.NotSame(oldRow, Assert.Single(f.Menu.Rooms));
    }

    [Fact]
    public async Task A_newer_room_click_wins_even_if_the_old_read_completes_last()
    {
        var inventory = ConfirmedRoom.FromInventory([A, B]);
        var first = new TaskCompletionSource<IReadOnlyList<ConfirmedRoom>>();
        bool slow = true;
        var f = new MenuFixture(_ => slow ? first.Task : Task.FromResult(inventory));
        f.Scanner.Seen(Ad());
        f.Scanner.Seen(Ad(Address + 1, "Bureau 2"));
        var obsolete = f.Click(f.Menu.Rooms[0]);
        slow = false;
        await f.Click(f.Menu.Rooms[1]);
        first.SetResult(inventory);
        await obsolete;
        Assert.Equal(B.EndpointId, Assert.Single(f.Chosen).EndpointId);
    }
}
