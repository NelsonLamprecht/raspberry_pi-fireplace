using Microsoft.Extensions.Options;

namespace VideoLoop.Host;

/// <summary>
/// Sets the speed of an Argon ONE case fan from the CPU temperature (Fan:Mode = ArgonI2c; any other mode does
/// nothing here). The fan's controller sits on the I2C bus, which the imager switches on in config.txt
/// (dtparam=i2c_arm=on). Nothing here may disturb the video: when the fan cannot be reached the service logs why
/// once and stops, and the player carries on. At shutdown the fan keeps its last speed.
/// </summary>
internal sealed class FanService : BackgroundService
{
    /// <summary>The I2C bus on header pins 3 (SDA) and 5 (SCL), where the Argon ONE's fan board connects.</summary>
    private const string BusPath = "/dev/i2c-1";

    /// <summary>The CPU temperature in millidegrees Celsius.</summary>
    private const string ThermalZonePath = "/sys/class/thermal/thermal_zone0/temp";

    /// <summary>10 s: a Pi's temperature changes over tens of seconds, and each check costs next to nothing.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly ILogger _log;
    private readonly Func<FanOptions> _options;
    private readonly Func<II2cDevice> _openDevice;
    private readonly Func<string> _readTemperature;

    private FanOptions _o = new();
    private bool _readFailing;
    private bool _writeFailing;

    public FanService(ILogger<FanService> log, IOptions<FanOptions> options)
        : this(log, () => options.Value, () => LinuxI2cDevice.Open(BusPath, ArgonFan.Address), () => File.ReadAllText(ThermalZonePath))
    {
    }

    /// <summary>For tests: a fake I2C device and temperature.</summary>
    /// <remarks>The options are read in <see cref="Start"/>, so an unreadable Fan section (Mode "Fast") is only logged.</remarks>
    internal FanService(ILogger log, Func<FanOptions> options, Func<II2cDevice> openDevice, Func<string> readTemperature)
    {
        _log = log;
        _options = options;
        _openDevice = openDevice;
        _readTemperature = readTemperature;
    }

    /// <summary>The speed last written to the fan, or null before the first write.</summary>
    internal int? Written { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Any failure in here must not reach the host: an unhandled exception in a hosted service stops the player too.
        try
        {
            using var fan = Start();
            if (fan is null)
            {
                return;
            }

            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stop))
            {
                Update(fan);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down: the fan keeps its last speed.
        }
        catch (Exception e)
        {
            _log.LogError("Fan control stopped: {Message}. The video is not affected.", e.Message);
        }
    }

    /// <summary>
    /// Opens the fan and sets its first speed, or logs why it cannot and returns null. Only a fan that has answered
    /// once is kept; later write failures are retried at the next check.
    /// </summary>
    internal ArgonFan? Start()
    {
        _o = _options();
        if (_o.Mode != FanMode.ArgonI2c)
        {
            _log.LogInformation("Fan control by the host: off (Fan:Mode is {Mode}).", _o.Mode);
            return null;
        }

        if (_o.OnTemperatureC < FanOptions.MinOnTemperatureC || _o.OnTemperatureC > FanOptions.MaxOnTemperatureC)
        {
            _log.LogError("Fan control off: Fan:OnTemperatureC is {Temperature}, but it must be from {Min} to {Max} °C.",
                _o.OnTemperatureC, FanOptions.MinOnTemperatureC, FanOptions.MaxOnTemperatureC);
            return null;
        }

        ArgonFan fan;
        try
        {
            fan = new ArgonFan(_openDevice());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            _log.LogError("Fan control off: {Message}. Is dtparam=i2c_arm=on in config.txt and the i2c-dev module loaded?", e.Message);
            return null;
        }

        try
        {
            Update(fan, throwOnWriteFailure: true);
        }
        catch (IOException e)
        {
            fan.Dispose();
            _log.LogError("Fan control off: no Argon ONE fan answered at I2C address 0x{Address:x2} on {Bus}: {Message}. " +
                "For a fan on a GPIO pin, write the card with --fan gpio.", ArgonFan.Address, BusPath, e.Message);
            return null;
        }

        _log.LogInformation("Fan control: Argon ONE fan at I2C address 0x{Address:x2} ({Form}), on from {Temperature} °C.",
            ArgonFan.Address, fan.UsesRegister == true ? "register 0x80" : "single-byte", _o.OnTemperatureC);
        return fan;
    }

    /// <summary>
    /// One check: reads the temperature and writes a new speed when it differs from the last one. A temperature that
    /// cannot be read runs the fan at full speed, the safe choice. Problems are logged once until they clear.
    /// </summary>
    internal void Update(ArgonFan fan, bool throwOnWriteFailure = false)
    {
        var celsius = ReadCelsius();
        var next = celsius is null ? FanCurve.FullPercent : FanCurve.Speed(celsius.Value, Written ?? 0, _o.OnTemperatureC);
        if (next == Written)
        {
            return;
        }

        try
        {
            fan.SetSpeed(next);
        }
        catch (IOException e) when (!throwOnWriteFailure)
        {
            if (!_writeFailing)
            {
                _log.LogWarning("Fan: could not set the speed to {Speed} %: {Message}. Retrying every check.", next, e.Message);
                _writeFailing = true;
            }

            return;
        }

        _writeFailing = false;
        Written = next;
        _log.LogInformation("Fan: {Speed} % at {Temperature}.", next, celsius is null ? "unknown temperature" : $"{celsius:0.0} °C");
    }

    private double? ReadCelsius()
    {
        double? celsius;
        string problem;
        try
        {
            celsius = FanCurve.ParseThermalZone(_readTemperature());
            problem = "it is not a number";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            celsius = null;
            problem = e.Message;
        }

        if (celsius is null && !_readFailing)
        {
            _log.LogWarning("Fan: cannot read the temperature from {Path} ({Problem}); running the fan at full speed.", ThermalZonePath, problem);
        }

        _readFailing = celsius is null;
        return celsius;
    }
}
