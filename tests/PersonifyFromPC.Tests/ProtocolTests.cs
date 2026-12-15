using PersonifyFromPC.Core;

namespace PersonifyFromPC.Tests;

public class ProtocolTests
{
    [Fact]
    public void Uuids_match_the_gatt_map()
    {
        Assert.Equal(Guid.Parse("00000004-0000-0000-0000-00137e5a8eef"), Protocol.CommandCharacteristic);
        Assert.Equal(Guid.Parse("00020001-0000-0000-0000-00137e5a8eef"), Protocol.TemperatureArray);
        Assert.Equal(Guid.Parse("00020002-0000-0000-0000-00137e5a8eef"), Protocol.LightArray);
        Assert.Equal(Guid.Parse("00020003-0000-0000-0000-00137e5a8eef"), Protocol.BlindArray);
    }

    [Fact]
    public void Light_50_percent_encodes_like_the_validated_prototype()
    {
        // struct.pack("<HHf", 513, 0, 50.0)
        Assert.Equal(Convert.FromHexString("0102000000004842"), Protocol.EncodeCommand(Protocol.Light, 50f));
    }

    [Fact]
    public void Blind_20_percent_encodes_on_array_514_offset_0()
    {
        // struct.pack("<HHf", 514, 0, 20.0)
        Assert.Equal(Convert.FromHexString("02020000" + "0000A041"), Protocol.EncodeCommand(Protocol.Blind, 20f));
    }

    [Fact]
    public void Temperature_plus_one_encodes_on_array_512_offset_14()
    {
        // struct.pack("<HHf", 512, 14, 1.0)
        Assert.Equal(Convert.FromHexString("00020E000000803F"), Protocol.EncodeCommand(Protocol.TemperatureSetpoint, 1f));
    }

    [Fact]
    public void Negative_temperature_setpoint_is_supported()
    {
        // struct.pack("<HHf", 512, 14, -1.5)
        Assert.Equal(Convert.FromHexString("00020E000000C0BF"), Protocol.EncodeCommand(Protocol.TemperatureSetpoint, -1.5f));
    }

    [Theory]
    [InlineData(150f, 100f)]
    [InlineData(-5f, 0f)]
    public void Percentages_are_clamped(float input, float expected)
    {
        var payload = Protocol.EncodeCommand(Protocol.Light, input);
        Assert.Equal(expected, BitConverter.ToSingle(payload, 4));
    }

    [Fact]
    public void Non_finite_values_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Protocol.EncodeCommand(Protocol.Light, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Protocol.EncodeCommand(Protocol.Light, float.PositiveInfinity));
    }

    [Fact]
    public void Decode_reads_float_at_byte_offset_and_round_trips_with_encode()
    {
        var array = new byte[82];
        var command = Protocol.EncodeCommand(Protocol.TemperatureSetpoint, 1.5f);
        command.AsSpan(4, 4).CopyTo(array.AsSpan(14));
        Assert.Equal(1.5f, Protocol.Decode(Protocol.TemperatureSetpoint, array));
    }

    [Fact]
    public void Decode_returns_null_for_nan_pattern_ffc00000()
    {
        var array = new byte[104];
        // 0xffc00000 en little-endian
        array[0] = 0x00; array[1] = 0x00; array[2] = 0xC0; array[3] = 0xFF;
        Assert.Null(Protocol.Decode(Protocol.Light, array));
    }

    [Fact]
    public void Decode_returns_null_when_array_is_too_short()
    {
        Assert.Null(Protocol.DecodeFloat(new byte[16], 14));
        Assert.Null(Protocol.DecodeFloat([], 0));
    }

    [Fact]
    public void Module_state_decodes_all_three_arrays()
    {
        var temperature = new byte[82];
        BitConverter.GetBytes(-1f).CopyTo(temperature, 14);
        var light = new byte[104];
        BitConverter.GetBytes(40f).CopyTo(light, 0);
        var blind = new byte[144];
        BitConverter.GetBytes(20f).CopyTo(blind, 0);

        var state = ModuleState.FromArrays(temperature, light, blind);

        Assert.Equal(40f, state.Light);
        Assert.Equal(20f, state.Blind);
        Assert.Equal(-1f, state.TemperatureSetpoint);
        Assert.Equal(40f, state.Get(Protocol.Light));
    }

    [Fact]
    public void Light_auto_frame_matches_the_mobile_app()
    {
        // (513, 0, NaN), float.NaN = 0xFFC00000
        Assert.Equal(Convert.FromHexString("01020000" + "0000C0FF"), Protocol.EncodeAuto(Protocol.Light));
    }

    [Fact]
    public void Temperature_auto_frame_matches_the_mobile_app()
    {
        // (512, 14) avec le NaN 0x7FC50000 -> ..., 0, 0, 197, 127
        Assert.Equal(Convert.FromHexString("00020E00" + "0000C57F"), Protocol.EncodeAuto(Protocol.TemperatureSetpoint));
    }

    [Fact]
    public void Auto_frames_carry_a_nan_and_cannot_come_from_EncodeCommand()
    {
        Assert.True(float.IsNaN(BitConverter.ToSingle(Protocol.EncodeAuto(Protocol.Light), 4)));
        Assert.True(float.IsNaN(BitConverter.ToSingle(Protocol.EncodeAuto(Protocol.TemperatureSetpoint), 4)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Protocol.EncodeCommand(Protocol.TemperatureSetpoint, float.NaN));
    }

    [Fact]
    public void Blind_has_no_auto_mode_in_the_app()
    {
        Assert.False(Protocol.Blind.SupportsAuto);
        Assert.Throws<ArgumentException>(() => Protocol.EncodeAuto(Protocol.Blind));
    }

    [Fact]
    public void Auto_is_read_as_a_nan_setpoint()
    {
        var light = new byte[104];
        Protocol.EncodeAuto(Protocol.Light).AsSpan(4, 4).CopyTo(light.AsSpan(0));
        BitConverter.GetBytes(100f).CopyTo(light, 4);
        Assert.True(Protocol.IsAuto(Protocol.Light, light));
        Assert.Null(Protocol.Decode(Protocol.Light, light));
        Assert.Equal(100f, Protocol.DecodeFeedback(Protocol.Light, light));

        BitConverter.GetBytes(66f).CopyTo(light, 0);
        Assert.False(Protocol.IsAuto(Protocol.Light, light));
        Assert.False(Protocol.IsAuto(Protocol.Light, new byte[2]));
    }

    [Fact]
    public void Module_state_exposes_auto_and_feedback()
    {
        var temperature = new byte[82];
        Protocol.EncodeAuto(Protocol.TemperatureSetpoint).AsSpan(4, 4).CopyTo(temperature.AsSpan(14));
        BitConverter.GetBytes(float.NaN).CopyTo(temperature, 45);
        var light = new byte[104];
        BitConverter.GetBytes(66f).CopyTo(light, 0);
        BitConverter.GetBytes(100f).CopyTo(light, 4);

        var state = ModuleState.FromArrays(temperature, light, new byte[144]);

        Assert.True(state.TemperatureAuto);
        Assert.Null(state.TemperatureSetpoint);
        Assert.Null(state.TemperatureFeedback);
        Assert.False(state.LightAuto);
        Assert.Equal(66f, state.Light);
        Assert.Equal(100f, state.LightFeedback);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-00137e5a8eef", true)]
    [InlineData("00020002-0000-0000-0000-00137E5A8EEF", true)]
    [InlineData("0000180f-0000-1000-8000-00805f9b34fb", false)]
    public void Product_uuid_detection(string uuid, bool expected)
    {
        Assert.Equal(expected, Protocol.IsProductUuid(Guid.Parse(uuid)));
    }

    [Fact]
    public void Address_formatting_round_trips()
    {
        Assert.True(Protocol.TryParseAddress("AA:BB:CC:11:22:33", out var address));
        Assert.Equal(0xAABBCC112233UL, address);
        Assert.Equal("AA:BB:CC:11:22:33", Protocol.FormatAddress(address));
        Assert.False(Protocol.TryParseAddress("pas une adresse", out _));
    }
}
