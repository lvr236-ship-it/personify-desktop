namespace PersonifyFromPC.Core;

/// <summary>État lu sur le module. Une valeur null signifie "n/a" (NaN, non configuré ou tableau trop court).</summary>
public sealed record ModuleState(
    float? Light,
    float? Blind,
    float? TemperatureSetpoint,
    DateTimeOffset ReadAt,
    byte[] TemperatureRaw,
    byte[] LightRaw,
    byte[] BlindRaw)
{
    public static ModuleState FromArrays(byte[] temperature, byte[] light, byte[] blind) => new(
        Protocol.Decode(Protocol.Light, light),
        Protocol.Decode(Protocol.Blind, blind),
        Protocol.Decode(Protocol.TemperatureSetpoint, temperature),
        DateTimeOffset.Now,
        temperature,
        light,
        blind);

    /// <summary>Lumière en mode Auto (consigne NaN).</summary>
    public bool LightAuto => Protocol.IsAuto(Protocol.Light, LightRaw);

    /// <summary>Intensité réellement appliquée (registre de retour, offset 4).</summary>
    public float? LightFeedback => Protocol.DecodeFeedback(Protocol.Light, LightRaw);

    /// <summary>Consigne de température en mode Auto (consigne NaN).</summary>
    public bool TemperatureAuto => Protocol.IsAuto(Protocol.TemperatureSetpoint, TemperatureRaw);

    /// <summary>Consigne réellement appliquée (registre de retour, offset 45) ; souvent n/a.</summary>
    public float? TemperatureFeedback => Protocol.DecodeFeedback(Protocol.TemperatureSetpoint, TemperatureRaw);

    public float? Get(ControlPoint point) =>
        point == Protocol.Light ? Light
        : point == Protocol.Blind ? Blind
        : point == Protocol.TemperatureSetpoint ? TemperatureSetpoint
        : null;
}
