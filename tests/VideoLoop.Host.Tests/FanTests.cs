using Microsoft.Extensions.Logging.Abstractions;
using VideoLoop.Host;
using Xunit;

namespace VideoLoop.Host.Tests;

public class FanCurveTests
{
    // On at 60 °C: 50 % from 60, 75 % from 65, 100 % from 70.
    [Theory]
    [InlineData(40.0, 0)]
    [InlineData(59.9, 0)]
    [InlineData(60.0, 50)]
    [InlineData(64.9, 50)]
    [InlineData(65.0, 75)]
    [InlineData(70.0, 100)]
    [InlineData(90.0, 100)]
    public void RisingFromOffFollowsTheSteps(double celsius, int expected)
    {
        Assert.Equal(expected, FanCurve.Speed(celsius, 0, 60));
    }

    [Theory]
    [InlineData(50, 57.0, 50)]
    [InlineData(50, 55.0, 50)]
    [InlineData(50, 54.9, 0)]
    [InlineData(75, 61.0, 75)]
    [InlineData(75, 59.9, 50)]
    [InlineData(100, 66.0, 100)]
    [InlineData(100, 64.0, 75)]
    [InlineData(100, 50.0, 0)]
    public void CoolingDownLeavesAStepOnlyFiveDegreesBelowIt(int current, double celsius, int expected)
    {
        Assert.Equal(expected, FanCurve.Speed(celsius, current, 60));
    }

    [Fact]
    public void ASpeedTheCurveDoesNotUseNeverGoesUpWhileCooling()
    {
        // 60 % (set by hand, say) at 66 °C: the curve gives 75 rising, but a falling check must not raise it.
        Assert.Equal(75, FanCurve.Speed(66, 60, 60));
        Assert.Equal(60, FanCurve.Speed(64, 60, 60));
    }

    [Theory]
    [InlineData("48312\n", 48.312)]
    [InlineData("  60000 ", 60.0)]
    [InlineData("-5000", -5.0)]
    public void TheThermalZoneHoldsMillidegrees(string text, double expected)
    {
        Assert.Equal(expected, FanCurve.ParseThermalZone(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hot")]
    [InlineData("48.3")]
    public void ATemperatureThatIsNotANumberIsNull(string text)
    {
        Assert.Null(FanCurve.ParseThermalZone(text));
    }
}

/// <summary>Records writes; fails the 2-byte register form when told to, or every write.</summary>
internal sealed class FakeI2c : II2cDevice
{
    public List<byte[]> Writes { get; } = [];

    public bool RegisterFails { get; set; }

    public bool AllFail { get; set; }

    public bool Disposed { get; private set; }

    public void Write(byte[] data)
    {
        if (AllFail || (RegisterFails && data.Length == 2))
        {
            throw new IOException("Remote I/O error");
        }

        Writes.Add(data);
    }

    public void Dispose()
    {
        Disposed = true;
    }
}

public class ArgonFanTests
{
    [Fact]
    public void NewerFirmwareGetsTheSpeedRegister()
    {
        var device = new FakeI2c();
        var fan = new ArgonFan(device);

        fan.SetSpeed(50);
        fan.SetSpeed(100);

        Assert.True(fan.UsesRegister);
        Assert.Equal([new byte[] { 0x80, 50 }, new byte[] { 0x80, 100 }], device.Writes);
    }

    [Fact]
    public void OlderFirmwareFallsBackToASingleByteAndKeepsUsingIt()
    {
        var device = new FakeI2c { RegisterFails = true };
        var fan = new ArgonFan(device);

        fan.SetSpeed(75);
        device.RegisterFails = false;
        fan.SetSpeed(0);

        Assert.False(fan.UsesRegister);
        Assert.Equal([new byte[] { 75 }, new byte[] { 0 }], device.Writes);
    }

    [Fact]
    public void NoAnswerAtAllIsAnError()
    {
        var fan = new ArgonFan(new FakeI2c { AllFail = true });

        Assert.Throws<IOException>(() => fan.SetSpeed(50));
        Assert.Null(fan.UsesRegister);
    }

    [Fact]
    public void AMissingBusIsAnIOExceptionNamingIt()
    {
        // libc's open() is only there on Linux and macOS; elsewhere there is nothing to check.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var error = Assert.Throws<IOException>(() => LinuxI2cDevice.Open("/nonexistent/i2c-9", ArgonFan.Address));
        Assert.Contains("cannot open /nonexistent/i2c-9", error.Message);
        Assert.Contains("errno 2", error.Message);
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(150, 100)]
    public void TheSpeedIsKeptWithinZeroToAHundred(int percent, byte expected)
    {
        var device = new FakeI2c();

        new ArgonFan(device).SetSpeed(percent);

        Assert.Equal(new byte[] { 0x80, expected }, device.Writes.Single());
    }
}

public class FanServiceTests
{
    private readonly FakeI2c device = new();

    private string temperature = "45000";

    private FanService Service(FanMode mode = FanMode.ArgonI2c, int onTemperatureC = 60, Func<II2cDevice>? open = null)
    {
        var options = new FanOptions { Mode = mode, OnTemperatureC = onTemperatureC };
        return new FanService(NullLogger.Instance, () => options, open ?? (() => device), () => temperature);
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Gpio")]
    public void OnlyArgonModeTouchesTheBus(string mode)
    {
        var opened = false;

        var fan = Service(Enum.Parse<FanMode>(mode), open: () =>
        {
            opened = true;
            return device;
        }).Start();

        Assert.Null(fan);
        Assert.False(opened);
    }

    [Fact]
    public void StartWritesTheFirstSpeedEvenWhenItIsOff()
    {
        var service = Service();

        Assert.NotNull(service.Start());
        Assert.Equal(new byte[] { 0x80, 0 }, device.Writes.Single());
        Assert.Equal(0, service.Written);
    }

    [Fact]
    public void OnlyAChangeIsWritten()
    {
        var service = Service();
        var fan = service.Start()!;

        service.Update(fan);
        temperature = "61000";
        service.Update(fan);
        service.Update(fan);
        temperature = "71500";
        service.Update(fan);

        Assert.Equal([0, 50, 100], device.Writes.Select(w => (int)w[1]));
    }

    [Fact]
    public void AnUnreadableTemperatureRunsTheFanAtFullSpeed()
    {
        temperature = "garbage";
        var service = Service();

        service.Start();

        Assert.Equal(100, service.Written);
    }

    [Fact]
    public void AMissingBusStopsOnlyTheFanControl()
    {
        var service = Service(open: () => throw new IOException("cannot open /dev/i2c-1: No such file or directory"));

        Assert.Null(service.Start());
    }

    [Fact]
    public void NoFanAnsweringAtStartClosesTheBusAndStops()
    {
        device.AllFail = true;

        Assert.Null(Service().Start());
        Assert.True(device.Disposed);
    }

    [Fact]
    public void AWriteFailureLaterIsRetriedAtTheNextCheck()
    {
        var service = Service();
        var fan = service.Start()!;

        temperature = "62000";
        device.AllFail = true;
        service.Update(fan);
        Assert.Equal(0, service.Written);

        device.AllFail = false;
        service.Update(fan);
        Assert.Equal(50, service.Written);
    }

    [Theory]
    [InlineData(39)]
    [InlineData(86)]
    public void AnOnTemperatureOutOfRangeLeavesTheFanAlone(int onTemperatureC)
    {
        Assert.Null(Service(onTemperatureC: onTemperatureC).Start());
        Assert.Empty(device.Writes);
    }
}
