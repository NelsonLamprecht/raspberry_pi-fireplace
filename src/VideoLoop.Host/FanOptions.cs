namespace VideoLoop.Host;

/// <summary>
/// Fan settings, read from the "Fan" section of appsettings.json. The imager writes them from its FanMode and
/// FanOnTemperatureC settings; the host only acts on them in <see cref="FanMode.ArgonI2c"/> mode (see FanService).
/// </summary>
internal sealed class FanOptions
{
    public const string SectionName = "Fan";

    /// <summary>Gpio is left to the firmware (config.txt), so only ArgonI2c makes the host do anything.</summary>
    public FanMode Mode { get; set; } = FanMode.Off;

    /// <summary>The fan starts (at 50 %) at this temperature in °C. See <see cref="FanCurve"/>.</summary>
    public int OnTemperatureC { get; set; } = 60;

    /// <summary>40 °C: lower would run the fan almost all the time on a Pi at idle (same limit as the imager).</summary>
    public const int MinOnTemperatureC = 40;

    /// <summary>85 °C: the Pi 4 starts throttling at about 80-85 °C, so higher would be too late.</summary>
    public const int MaxOnTemperatureC = 85;
}

/// <summary>How the fan is switched; the same names as the imager's FanMode.</summary>
internal enum FanMode
{
    /// <summary>No fan control.</summary>
    Off,

    /// <summary>The firmware's gpio-fan overlay switches the fan; nothing for the host to do.</summary>
    Gpio,

    /// <summary>The host sets the speed of an Argon ONE case fan over I2C.</summary>
    ArgonI2c,
}
