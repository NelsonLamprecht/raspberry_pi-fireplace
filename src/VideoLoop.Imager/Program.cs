using VideoLoop.Imager;

// The command-line Video Loop imager. Runs on Windows only, as administrator.
// Options: see ImagerArguments.Usage. Settings: imager.json (copy imager.example.json).
// Exit codes: 0 done, 1 error, 2 stopped with Ctrl+C.

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Let the current write stop cleanly between chunks instead of killing the process mid-write.
    e.Cancel = true;
    cancel.Cancel();
};

try
{
    return await RunAsync(args, cancel.Token);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("\nStopped. If a card was being written, write it again before using it.");
    return 2;
}
catch (PlatformNotSupportedException e) when (!OperatingSystem.IsWindows())
{
    // From DiskPlatform.Current: not a fault to trace, so no stack trace.
    Console.Error.WriteLine($"Error: {e.Message}");
    return 1;
}
catch (Exception e)
{
    Console.Error.WriteLine($"\nError: {e.Message}");

    // Where it failed, so a report like this one can be traced straight to the line.
    Console.Error.WriteLine(e.StackTrace);
    return 1;
}

static async Task<int> RunAsync(string[] args, CancellationToken cancel)
{
    ImagerArguments options;
    try
    {
        options = ImagerArguments.Parse(args);
    }
    catch (ArgumentException e)
    {
        Console.Error.WriteLine($"Error: {e.Message}");
        Console.Error.WriteLine();
        Console.Error.WriteLine(ImagerArguments.Usage);
        return 1;
    }

    if (options.Help)
    {
        Console.WriteLine(ImagerArguments.Usage);
        return 0;
    }

    // Which build is running goes first in the output, so a pasted log always says which imager made the cards.
    Console.WriteLine($"Video Loop imager {Provenance.ImagerVersion().Informational}");

    var settings = LoadSettings(options.ConfigPath);
    if (settings is null)
    {
        return 1;
    }

    if (options.Video is not null)
    {
        settings.VideoPath = Path.GetFullPath(options.Video);
    }

    if (options.OsImage is not null)
    {
        // A URL is used as given; a file path is made absolute against the folder the imager was started in.
        settings.ImagePath = OsImage.IsHttpUrl(options.OsImage) ? options.OsImage : Path.GetFullPath(options.OsImage);
    }

    if (options.ImageTag is not null)
    {
        settings.ImageTag = options.ImageTag;
    }

    if (options.FanControl is not null)
    {
        settings.FanControl = options.FanControl.Value;
    }

    if (options.FanGpioPin is not null)
    {
        settings.FanGpioPin = options.FanGpioPin.Value;
    }

    if (options.FanOnTemperatureC is not null)
    {
        settings.FanOnTemperatureC = options.FanOnTemperatureC.Value;
    }

    if (options.FanSelfTest is not null)
    {
        settings.FanSelfTest = options.FanSelfTest.Value;
    }

    if (options.ShutdownButton is not null)
    {
        settings.ShutdownButton = options.ShutdownButton.Value;
    }

    if (options.ShutdownButtonGpioPin is not null)
    {
        settings.ShutdownButtonGpioPin = options.ShutdownButtonGpioPin.Value;
    }

    settings.AllowUnverifiedImage = options.AllowUnverified;

    var platform = DiskPlatform.Current;
    if (options.List)
    {
        ShowDisks(platform.List(settings));
        return 0;
    }

    if (!platform.IsElevated)
    {
        Console.Error.WriteLine(platform.ElevationHint);
        return 1;
    }

    // List the disks once now, so a problem there shows up before the long download, not after it.
    platform.List(settings);

    // Everything that could fail is checked before any card is touched.
    var job = new ImagerJob(settings);
    await job.PrepareAsync(cancel);

    // Secrets: asked once per run, kept only in memory, written only to the cards and only in hashed form.
    var wifiPsk = AskWifi(settings);
    var password = settings.AskForPassword ? AskNewPassword(settings.UserName) : null;
    var keys = job.ReadSshKeys();
    if (keys.Count == 0 && password is null)
    {
        Console.Error.WriteLine("Warning: no SSH key and no password, so nobody can log in to the Pi (the video still plays).");
    }

    var cardNumber = 1;
    do
    {
        var disk = PickDisk(platform, settings);
        if (disk is null)
        {
            break;
        }

        var hostname = AskHostname(job, cardNumber);
        var answers = new CardAnswers(hostname, password is null ? null : Sha512Crypt.Hash(password), keys, wifiPsk);
        job.WriteCard(disk, answers, cancel);
        cardNumber++;
    }
    while (AskYesNo("Write another card?", defaultYes: true));

    return 0;
}

// Null (after printing why) when --config named a file that does not exist.
static ImagerSettings? LoadSettings(string? explicitPath)
{
    var configPath = explicitPath ?? "imager.json";

    // Look in the current folder, then next to the program.
    var found = new[] { Path.GetFullPath(configPath), Path.Combine(AppContext.BaseDirectory, configPath) }.FirstOrDefault(File.Exists);
    if (found is null)
    {
        if (explicitPath is not null)
        {
            // Asked for by name: carrying on with the defaults would write cards nobody configured.
            Console.Error.WriteLine($"Error: the settings file given with --config was not found: {Path.GetFullPath(configPath)}");
            return null;
        }

        Console.WriteLine($"No {configPath} found; using the defaults (see imager.example.json).");
        return new ImagerSettings();
    }

    Console.WriteLine($"Settings: {found}");
    return ImagerSettings.Load(found);
}

static void ShowDisks(List<DiskInfo> disks)
{
    foreach (var disk in disks)
    {
        var status = disk.CanWrite ? "can be written" : $"refused: {disk.RefusedBecause}";
        Console.WriteLine($"  {disk.Describe()}  [{status}]");
    }
}

// Shows every disk, offers only the allowed ones, and makes the user type the disk's name back.
static DiskInfo? PickDisk(DiskPlatform platform, ImagerSettings settings)
{
    while (true)
    {
        Console.WriteLine();
        Console.WriteLine("Disks:");
        var disks = platform.List(settings);
        ShowDisks(disks);
        var allowed = disks.Where(d => d.CanWrite).ToList();
        if (allowed.Count == 0)
        {
            Console.Write("No SD card found. Insert one and press Enter (or type q to quit): ");
            if (Console.ReadLine()?.Trim().Equals("q", StringComparison.OrdinalIgnoreCase) == true)
            {
                return null;
            }

            continue;
        }

        Console.Write($"Disk to ERASE and write ({string.Join(", ", allowed.Select(d => d.Id))}, or q to quit): ");
        var input = Console.ReadLine()?.Trim() ?? "q";
        if (input.Equals("q", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var disk = allowed.FirstOrDefault(d => d.Id == input);
        if (disk is null)
        {
            Console.WriteLine("That is not one of the disks that can be written.");
            continue;
        }

        Console.WriteLine($"Everything on {disk.Describe()} will be erased.");
        Console.Write($"Type ERASE {disk.Id} to continue: ");
        if (Console.ReadLine()?.Trim() == $"ERASE {disk.Id}")
        {
            return disk;
        }

        Console.WriteLine("Not confirmed; nothing was written.");
    }
}

static string AskHostname(ImagerJob job, int cardNumber)
{
    var suggested = job.SuggestHostname(cardNumber);
    while (true)
    {
        Console.Write($"Hostname [{suggested}]: ");
        var name = Console.ReadLine()?.Trim().ToLowerInvariant();
        name = string.IsNullOrEmpty(name) ? suggested : name;
        if (ImagerJob.IsValidHostname(name))
        {
            return name;
        }

        Console.WriteLine("Use letters, digits and hyphens only (at most 63).");
    }
}

static string? AskWifi(ImagerSettings settings)
{
    if (string.IsNullOrEmpty(settings.WifiSsid))
    {
        Console.WriteLine("No WifiSsid in the settings: the Pis will use wired Ethernet, if any (the video needs no network).");
        return null;
    }

    while (true)
    {
        var passphrase = ReadSecret($"Wi-Fi password for \"{settings.WifiSsid}\": ");
        if (passphrase.Length is >= WifiPsk.MinPassphrase and <= WifiPsk.MaxPassphrase)
        {
            return WifiPsk.Derive(settings.WifiSsid, passphrase);
        }

        Console.WriteLine($"A WPA2 password is {WifiPsk.MinPassphrase} to {WifiPsk.MaxPassphrase} characters.");
    }
}

static string AskNewPassword(string user)
{
    while (true)
    {
        var first = ReadSecret($"Password for '{user}': ");
        var second = ReadSecret("Again: ");
        if (first.Length > 0 && first == second)
        {
            return first;
        }

        Console.WriteLine("They did not match (or were empty). Try again.");
    }
}

// Reads a line without showing it, printing * for each character.
static string ReadSecret(string prompt)
{
    Console.Write(prompt);
    var text = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return text.ToString();
        }

        if (key.Key == ConsoleKey.Backspace)
        {
            if (text.Length > 0)
            {
                text.Length--;
                Console.Write("\b \b"); // back, overwrite the * with a space, back again
            }

            continue;
        }

        if (!char.IsControl(key.KeyChar))
        {
            text.Append(key.KeyChar);
            Console.Write('*');
        }
    }
}

static bool AskYesNo(string question, bool defaultYes)
{
    Console.Write($"{question} [{(defaultYes ? "Y/n" : "y/N")}]: ");
    var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
    return string.IsNullOrEmpty(answer) ? defaultYes : answer.StartsWith('y');
}
