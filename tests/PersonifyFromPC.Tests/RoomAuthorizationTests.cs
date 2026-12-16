using System.Security;
using PersonifyFromPC.Core;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Tests;

public class RoomAuthorizationTests
{
    private const ulong Address = 0xAABBCC112233;
    private const DevicePairingProtectionLevel Authenticated = DevicePairingProtectionLevel.EncryptionAndAuthentication;
    private static readonly WindowsAssociation A = new("id-a", "AA:BB:CC:11:22:33", "Bureau 1", true, Authenticated, 1);
    private static readonly WindowsAssociation B = A with { EndpointId = "id-b", AddressText = "AA:BB:CC:11:22:34", Name = "Bureau 2" };

    [Fact]
    public void Explicit_choice_binds_endpoint_address_and_label_not_position()
    {
        var room = ConfirmedRoom.FromInventory([B, A]).Single(r => r.Name == "Bureau 1");
        room.RequirePresent(ConfirmedRoom.FromInventory([A, B]));
        Assert.True(room.AcceptsPeer("id-a", Address, true, Authenticated));
        Assert.False(room.AcceptsPeer("id-b", Address, true, Authenticated));
        Assert.False(room.AcceptsPeer("id-a", Address + 1, true, Authenticated));
        Assert.False(room.AcceptsPeer("id-a", Address, false, Authenticated));
        Assert.False(room.AcceptsPeer("id-a", Address, true, DevicePairingProtectionLevel.Encryption));
    }

    [Theory]
    [InlineData("00:00:00:00:00:00")]
    [InlineData("FF:FF:FF:FF:FF:FF")]
    [InlineData("A:ABB:CC:11:22:33")]
    [InlineData(null)]
    public void Missing_or_malformed_address_is_not_a_room(string? address) =>
        Assert.Empty(ConfirmedRoom.FromInventory([A with { AddressText = address }]));

    [Theory]
    [InlineData("  bureau  1 ")]
    [InlineData("Bureau\u00a01")]
    [InlineData("Bureau １")]
    [InlineData("Burèau-1")]
    public void Indistinguishable_labels_hide_both_rows_even_if_one_has_no_product_service(string alias) =>
        Assert.Empty(ConfirmedRoom.FromInventory([A, B with { Name = alias, CachedProductServices = 0 }]));

    [Fact]
    public void Duplicate_endpoint_or_address_denies_both_rows_even_when_one_is_weak()
    {
        Assert.Empty(ConfirmedRoom.FromInventory([A, B with { EndpointId = "ID-A" }]));
        Assert.Empty(ConfirmedRoom.FromInventory([A, B with { AddressText = "aabbcc112233", Protection = DevicePairingProtectionLevel.Encryption }]));
        Assert.Empty(ConfirmedRoom.FromInventory([A, A]));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("Bureau\u202e1")]
    [InlineData("A\nB")]
    public void No_blank_or_misleading_display_labels(string label) =>
        Assert.Empty(ConfirmedRoom.FromInventory([A with { Name = label }]));

    [Fact]
    public void Missing_endpoint_or_missing_or_ambiguous_cached_product_is_not_selectable()
    {
        Assert.Empty(ConfirmedRoom.FromInventory([A with { EndpointId = " " }]));
        Assert.Empty(ConfirmedRoom.FromInventory([A with { CachedProductServices = 0 }]));
        Assert.Empty(ConfirmedRoom.FromInventory([A with { CachedProductServices = 2 }]));
    }

    [Fact]
    public void Fresh_inventory_cannot_substitute_relabel_or_downgrade_the_original_selection()
    {
        var selected = Assert.Single(ConfirmedRoom.FromInventory([A]));
        foreach (var now in new[] { B, A with { EndpointId = B.EndpointId }, A with { Name = B.Name },
            A with { AddressText = B.AddressText }, A with { Paired = false }, A with { Protection = DevicePairingProtectionLevel.Encryption } })
            Assert.Throws<SecurityException>(() => selected.RequirePresent(ConfirmedRoom.FromInventory([now])));
        Assert.Throws<SecurityException>(() => selected.RequirePresent(ConfirmedRoom.FromInventory([])));
        Assert.Throws<SecurityException>(() => selected.RequirePresent(ConfirmedRoom.FromInventory([A, B with { Name = A.Name }])));
    }

    [Theory]
    [InlineData(false, Authenticated)]
    [InlineData(true, DevicePairingProtectionLevel.Default)]
    [InlineData(true, DevicePairingProtectionLevel.None)]
    [InlineData(true, DevicePairingProtectionLevel.Encryption)]
    [InlineData(true, (DevicePairingProtectionLevel)99)]
    public void A_name_address_and_service_do_not_replace_authenticated_pairing(bool paired, DevicePairingProtectionLevel level) =>
        Assert.Empty(ConfirmedRoom.FromInventory([A with { Paired = paired, Protection = level }]));

    [Theory]
    [InlineData(GattCharacteristicProperties.WriteWithoutResponse, GattProtectionLevel.EncryptionAndAuthenticationRequired, true)]
    [InlineData(GattCharacteristicProperties.Read, GattProtectionLevel.EncryptionAndAuthenticationRequired, false)]
    [InlineData(GattCharacteristicProperties.WriteWithoutResponse, GattProtectionLevel.Plain, false)]
    [InlineData(GattCharacteristicProperties.WriteWithoutResponse, GattProtectionLevel.EncryptionRequired, false)]
    [InlineData(GattCharacteristicProperties.WriteWithoutResponse, GattProtectionLevel.AuthenticationRequired, false)]
    public void Commands_require_the_existing_write_mode_and_full_protection(
        GattCharacteristicProperties properties, GattProtectionLevel protection, bool allowed) =>
        Assert.Equal(allowed, ConfirmedRoom.AcceptsCommand(properties, protection));

    [Fact]
    public async Task Confirmed_room_without_a_validated_link_cannot_write_manual_or_auto()
    {
        Assert.Throws<ArgumentNullException>(() => new PersonifyClient(null!));
        await using var client = new PersonifyClient(Assert.Single(ConfirmedRoom.FromInventory([A])));
        Assert.False((await client.WriteAsync(Protocol.Light, 0)).Success);
        Assert.False((await client.WriteAutoAsync(Protocol.Light)).Success);
    }

    [Theory]
    [InlineData("missing", "Aucune association")]
    [InlineData("unknown", "non identifiable")]
    [InlineData("weak", "authentification n’est pas confirmé")]
    [InlineData("cache", "absent du cache")]
    [InlineData("unread", "ne peut pas être vérifié")]
    [InlineData("services", "plusieurs services")]
    [InlineData("duplicate", "ambiguë")]
    [InlineData("alias", "ambiguë")]
    [InlineData("renamed", "divergente")]
    public void Local_diagnosis_is_negative_only_and_does_not_disclose_identifiers(string condition, string reason)
    {
        WindowsAssociation[] entries = condition switch
        {
            "missing" => [B],
            "unknown" => [A with { AddressText = null }],
            "weak" => [A with { Protection = DevicePairingProtectionLevel.Encryption, CachedProductServices = -1 }],
            "cache" => [A with { CachedProductServices = 0 }],
            "unread" => [A with { CachedProductServices = -1 }],
            "services" => [A with { CachedProductServices = 2 }],
            "duplicate" => [A, B with { AddressText = A.AddressText, CachedProductServices = 0 }],
            "alias" => [A, B with { Name = "Burèau-1", CachedProductServices = 0 }],
            _ => [A with { Name = "Autre salle" }]
        };
        var refusal = Assert.Throws<SecurityException>(() => ConfirmedRoom.Resolve(entries, Address, A.Name!, null));
        Assert.Contains(reason, refusal.Message);
        Assert.DoesNotContain(A.AddressText!, refusal.Message);
        Assert.DoesNotContain(A.Name!, refusal.Message);
        Assert.DoesNotContain(A.EndpointId, refusal.Message);
    }
}
