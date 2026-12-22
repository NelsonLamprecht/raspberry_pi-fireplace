namespace VideoLoop.Imager;

/// <summary>
/// The imager's command line. Unknown arguments are errors: a silently skipped typo ("--os-imgae") would write
/// cards with an image or video nobody chose.
/// </summary>
public sealed class ImagerArguments
{
    /// <summary>The usage text shown by --help and after a command-line error.</summary>
    public const string Usage = """
        Usage: videoloop-imager [options]

          --video <file>         loop this video (overrides VideoPath in the settings)
          --os-image <path|url>  write this .img/.img.xz (a local file or an https:// URL) instead of a release image;
                                 it must have a <image>.sha256 next to it
          --allow-unverified     write an --os-image that has no .sha256 (recorded in each card's provenance.json)
          --image-tag <tag>      write the image from this exact GitHub release, for example image-v1.2.0
                                 (overrides ImageTag in the settings; default: the newest release)
          --fan / --no-fan       switch automatic fan control on or off (overrides FanControl; default: on)
          --fan-pin <gpio>       BCM GPIO pin of the fan, 2 to 27 (overrides FanGpioPin; default: 12, the
                                 NComputing RX420 case; the official Pi 4 case fan uses 14)
          --fan-temp <celsius>   temperature the fan switches on at, 40 to 85 (overrides FanOnTemperatureC;
                                 default: 70; the fan switches off about 10 °C lower)
          --fan-self-test / --no-fan-self-test
                                 spin the fan for 5 s at every boot to show it works, or not (overrides
                                 FanSelfTest; default: on)
          --shutdown-button / --no-shutdown-button
                                 switch the clean-shutdown button on or off (overrides ShutdownButton;
                                 default: on)
          --shutdown-pin <gpio>  BCM GPIO pin of the shutdown button, 2 to 27 (overrides ShutdownButtonGpioPin;
                                 default: 3, the only pin that can also wake a halted Pi)
          --config <file>        use this settings file (default: imager.json; it must exist when given)
          --list                 only show the disks and whether each may be written
          --help                 show this help
        """;

    /// <summary>The settings file named with --config, or null when the option was not given.</summary>
    public string? ConfigPath { get; private set; }

    /// <summary>The video named with --video, or null.</summary>
    public string? Video { get; private set; }

    /// <summary>The image named with --os-image, or null.</summary>
    public string? OsImage { get; private set; }

    /// <summary>The release tag named with --image-tag, or null.</summary>
    public string? ImageTag { get; private set; }

    /// <summary>--allow-unverified: write an --os-image without a .sha256 to check it against.</summary>
    public bool AllowUnverified { get; private set; }

    /// <summary>--fan (true) or --no-fan (false), or null when neither was given.</summary>
    public bool? FanControl { get; private set; }

    /// <summary>The pin named with --fan-pin, or null.</summary>
    public int? FanGpioPin { get; private set; }

    /// <summary>The temperature named with --fan-temp, or null.</summary>
    public int? FanOnTemperatureC { get; private set; }

    /// <summary>--fan-self-test (true) or --no-fan-self-test (false), or null when neither was given.</summary>
    public bool? FanSelfTest { get; private set; }

    /// <summary>--shutdown-button (true) or --no-shutdown-button (false), or null when neither was given.</summary>
    public bool? ShutdownButton { get; private set; }

    /// <summary>The pin named with --shutdown-pin, or null.</summary>
    public int? ShutdownButtonGpioPin { get; private set; }

    /// <summary>--list: show the disks and stop.</summary>
    public bool List { get; private set; }

    /// <summary>--help (or -h): show the usage and stop.</summary>
    public bool Help { get; private set; }

    /// <summary>
    /// Reads the arguments. Throws <see cref="ArgumentException"/> for an unknown argument, an option given
    /// twice, an option whose value is missing or not a whole number where one is needed, --fan with --no-fan,
    /// --fan-self-test with --no-fan-self-test, or --shutdown-button with --no-shutdown-button. The pin and temperature ranges are checked later, with the settings (<see cref="ImagerSettings.Check"/>).
    /// </summary>
    public static ImagerArguments Parse(IReadOnlyList<string> args)
    {
        var result = new ImagerArguments();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];

            // "-h" is the usual short form of --help; it is the only short option.
            var name = arg == "-h" ? "--help" : arg;
            if (!seen.Add(name))
            {
                throw new ArgumentException($"{name} is given more than once.");
            }

            switch (name)
            {
                case "--list":
                    result.List = true;
                    break;

                case "--help":
                    result.Help = true;
                    break;

                case "--allow-unverified":
                    result.AllowUnverified = true;
                    break;

                case "--config":
                    result.ConfigPath = Value(args, ref i, name);
                    break;

                case "--video":
                    result.Video = Value(args, ref i, name);
                    break;

                case "--os-image":
                    result.OsImage = Value(args, ref i, name);
                    break;

                case "--image-tag":
                    result.ImageTag = Value(args, ref i, name);
                    break;

                case "--fan":
                case "--no-fan":
                    if (result.FanControl is not null)
                    {
                        throw new ArgumentException("--fan and --no-fan cannot both be given.");
                    }

                    result.FanControl = name == "--fan";
                    break;

                case "--fan-pin":
                    result.FanGpioPin = IntValue(args, ref i, name);
                    break;

                case "--fan-temp":
                    result.FanOnTemperatureC = IntValue(args, ref i, name);
                    break;

                case "--fan-self-test":
                case "--no-fan-self-test":
                    if (result.FanSelfTest is not null)
                    {
                        throw new ArgumentException("--fan-self-test and --no-fan-self-test cannot both be given.");
                    }

                    result.FanSelfTest = name == "--fan-self-test";
                    break;

                case "--shutdown-button":
                case "--no-shutdown-button":
                    if (result.ShutdownButton is not null)
                    {
                        throw new ArgumentException("--shutdown-button and --no-shutdown-button cannot both be given.");
                    }

                    result.ShutdownButton = name == "--shutdown-button";
                    break;

                case "--shutdown-pin":
                    result.ShutdownButtonGpioPin = IntValue(args, ref i, name);
                    break;

                default:
                    throw new ArgumentException($"Unknown argument '{arg}'.");
            }
        }

        return result;
    }

    /// <summary>
    /// The value after option <paramref name="name"/>, moving <paramref name="i"/> past it. A missing value, or
    /// one that is itself an option ("--video --list"), is an error rather than being taken as a file name.
    /// </summary>
    private static string Value(IReadOnlyList<string> args, ref int i, string name)
    {
        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) || args[i + 1].Trim().Length == 0)
        {
            throw new ArgumentException($"{name} needs a value.");
        }

        i++;
        return args[i];
    }

    /// <summary>Like <see cref="Value"/>, for an option whose value must be a whole number.</summary>
    private static int IntValue(IReadOnlyList<string> args, ref int i, string name)
    {
        var text = Value(args, ref i, name);
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            throw new ArgumentException($"{name} needs a whole number, not '{text}'.");
        }

        return number;
    }
}
