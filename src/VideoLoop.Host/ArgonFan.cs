using System.Runtime.InteropServices;
using System.Text;

namespace VideoLoop.Host;

/// <summary>One device on an I2C bus that bytes can be written to. Throws <see cref="IOException"/> on failure.</summary>
internal interface II2cDevice : IDisposable
{
    void Write(byte[] data);
}

/// <summary>
/// The fan controller of an Argon ONE case, at I2C address 0x1a on the header's I2C bus. Newer firmware takes the
/// speed as a register write (0x80, speed); older firmware takes the speed as a single byte. Like Argon's argononed,
/// the register form is tried first and the single byte if that fails; whichever works is used from then on.
/// </summary>
internal sealed class ArgonFan : IDisposable
{
    /// <summary>The Argon ONE fan controller's I2C address.</summary>
    public const int Address = 0x1a;

    /// <summary>The register that holds the fan speed in newer Argon firmware.</summary>
    public const byte SpeedRegister = 0x80;

    private readonly II2cDevice _device;

    public ArgonFan(II2cDevice device)
    {
        _device = device;
    }

    /// <summary>The form that worked: null until the first successful write.</summary>
    public bool? UsesRegister { get; private set; }

    /// <summary>Sets the speed, 0 to 100 percent. Throws <see cref="IOException"/> when no form works.</summary>
    public void SetSpeed(int percent)
    {
        // The controller takes 0-100.
        var speed = (byte)Math.Clamp(percent, 0, 100);
        if (UsesRegister == true)
        {
            _device.Write([SpeedRegister, speed]);
            return;
        }

        if (UsesRegister == false)
        {
            _device.Write([speed]);
            return;
        }

        try
        {
            _device.Write([SpeedRegister, speed]);
            UsesRegister = true;
        }
        catch (IOException)
        {
            _device.Write([speed]);
            UsesRegister = false;
        }
    }

    public void Dispose()
    {
        _device.Dispose();
    }
}

/// <summary>
/// An I2C device through the kernel's i2c-dev interface (/dev/i2c-N), with plain libc calls so no package is needed:
/// open the bus, pick the device's address with ioctl(I2C_SLAVE), then each write() is one I2C write.
/// </summary>
internal sealed class LinuxI2cDevice : II2cDevice
{
    /// <summary>open() flag for reading and writing.</summary>
    private const int O_RDWR = 2;

    /// <summary>ioctl request from linux/i2c-dev.h: use this address for the following reads and writes.</summary>
    private const nuint I2C_SLAVE = 0x0703;

    private int _fd;

    private LinuxI2cDevice(int fd)
    {
        _fd = fd;
    }

    /// <summary>Opens <paramref name="busPath"/> (for example /dev/i2c-1) for the device at <paramref name="address"/>.</summary>
    public static LinuxI2cDevice Open(string busPath, int address)
    {
        // libc wants a NUL-terminated path.
        var fd = open(Encoding.UTF8.GetBytes(busPath + "\0"), O_RDWR);
        if (fd < 0)
        {
            throw new IOException($"cannot open {busPath}: {ErrorText()}");
        }

        if (ioctl(fd, I2C_SLAVE, address) < 0)
        {
            var error = ErrorText();
            close(fd);
            throw new IOException($"cannot select I2C address 0x{address:x2} on {busPath}: {error}");
        }

        return new LinuxI2cDevice(fd);
    }

    public void Write(byte[] data)
    {
        // A device that is not there does not acknowledge, and write() fails (usually "Remote I/O error").
        var written = write(_fd, data, data.Length);
        if (written != data.Length)
        {
            throw new IOException(written < 0 ? ErrorText() : $"only {written} of {data.Length} bytes written");
        }
    }

    public void Dispose()
    {
        if (_fd >= 0)
        {
            close(_fd);
            _fd = -1;
        }
    }

    private static string ErrorText()
    {
        return $"{Marshal.GetLastPInvokeErrorMessage()} (errno {Marshal.GetLastPInvokeError()})";
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open(byte[] path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, nuint request, nint argument);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, byte[] buffer, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
