using System.Text.Json;
using PersonifyFromPC.Core;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace PersonifyFromPC.Tests;

public class RoomAuthorizationTests
{
    private const string Candidate = "AA:BB:CC:11:22:33";
    private const ulong Address = 0xAABBCC112233;
    private const DevicePairingProtectionLevel Authenticated = DevicePairingProtectionLevel.EncryptionAndAuthentication;

    [Theory]
    [InlineData("aa:bb:cc:11:22:33")]
    [InlineData("aabbcc112233")]
    [InlineData("AA-BB-CC-11-22-33")]
    public void Full_independent_id_confirms_only_the_matching_room(string physicalId)
    {
        var room = Assert.IsType<ConfirmedRoom>(ConfirmedRoom.Confirm(Candidate, physicalId));
        Assert.True(room.AcceptsPeer(Address, true, Authenticated));
        Assert.False(room.AcceptsPeer(Address + 1, true, Authenticated));
        Assert.Null(ConfirmedRoom.Confirm("AA:BB:CC:11:22:34", physicalId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bureau 1")]
    [InlineData("11:22:33")]
    [InlineData("AA:BB:CC:11:22:34")]
    [InlineData("A:ABB:CC:11:22:33")]
    [InlineData("AA:BB-CC:11:22:33")]
    [InlineData("AA:BB:CC:11:22:3G")]
    public void Missing_partial_mismatched_or_malformed_id_denies_confirmation(string? physicalId) =>
        Assert.Null(ConfirmedRoom.Confirm(Candidate, physicalId));

    [Theory]
    [InlineData("00:00:00:00:00:00")]
    [InlineData("FF:FF:FF:FF:FF:FF")]
    [InlineData("A:ABB:CC:11:22:33")]
    public void Invalid_ids_do_not_authorize_even_when_the_strings_match(string invalid) =>
        Assert.Null(ConfirmedRoom.Confirm(invalid, invalid));

    [Fact]
    public void Legacy_last_room_and_favorite_are_only_candidates()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""
            {"LastAddress":"AA:BB:CC:11:22:33","Favorites":[{"Address":"AA:BB:CC:11:22:33","Name":"Bureau 1"}]}
            """)!;
        Assert.Null(ConfirmedRoom.Confirm(settings.LastAddress, null));
        Assert.Null(ConfirmedRoom.Confirm(Assert.Single(settings.Favorites).Address, null));
        Assert.Throws<ArgumentNullException>(() => new PersonifyClient(null!));
    }

    [Theory]
    [InlineData(false, Authenticated)]
    [InlineData(true, DevicePairingProtectionLevel.Default)]
    [InlineData(true, DevicePairingProtectionLevel.None)]
    [InlineData(true, DevicePairingProtectionLevel.Encryption)]
    [InlineData(true, (DevicePairingProtectionLevel)99)]
    public void Physical_confirmation_does_not_replace_authenticated_pairing(bool paired, DevicePairingProtectionLevel level)
    {
        var room = ConfirmedRoom.Confirm(Candidate, Candidate)!;
        Assert.False(room.AcceptsPeer(Address, paired, level));
    }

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
        await using var client = new PersonifyClient(ConfirmedRoom.Confirm(Candidate, Candidate)!);
        Assert.False((await client.WriteAsync(Protocol.Light, 0)).Success);
        Assert.False((await client.WriteAutoAsync(Protocol.Light)).Success);
    }
}
