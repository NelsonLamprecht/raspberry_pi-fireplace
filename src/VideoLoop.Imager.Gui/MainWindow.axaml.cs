using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace VideoLoop.Imager.Gui;

/// <summary>
/// The imager's window. All the real work is in the core library (ImagerJob); this file only copies the
/// form into an ImagerSettings, runs the job on a background thread and shows its messages and progress.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>Settings (no secrets) are remembered between runs here, in the user's own settings folder.</summary>
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VideoLoopImager", "settings.json");

    private ImagerSettings settings;

    /// <summary>The prepared job (image and packages fetched) and the inputs it was prepared for, reused for the next card.</summary>
    private (ImagerJob Job, string Key)? prepared;

    private CancellationTokenSource? running;

    private int cardNumber = 1;

    public MainWindow()
    {
        InitializeComponent();
        settings = File.Exists(SettingsPath) ? ImagerSettings.Load(SettingsPath) : new ImagerSettings();
        ShowSettings();

        Report.Message = text => Dispatcher.UIThread.Post(() => Log(text));
        Report.Warning = text => Dispatcher.UIThread.Post(() => Log("Warning: " + text));
        Report.Progress = (label, done, total) => Dispatcher.UIThread.Post(() => ShowProgress(label, done, total));
        Report.ProgressDone = () => { };

        RefreshButton.Click += (_, _) => RefreshDisks();
        WriteButton.Click += OnWrite;
        DiskBox.SelectionChanged += (_, _) => UpdateWriteButton();
        ConfirmBox.TextChanged += (_, _) => UpdateWriteButton();
        VideoBrowse.Click += async (_, _) => await BrowseFile(VideoBox, "Choose the video to loop");
        ImageBrowse.Click += async (_, _) => await BrowseFile(ImageBox, "Choose a Raspberry Pi OS image (.img or .img.xz)");
        PublishBrowse.Click += async (_, _) => await BrowseFolder(PublishBox, "Choose the player build folder (artifacts/pi)");

        if (!DiskPlatform.Current.IsElevated)
        {
            Log(DiskPlatform.Current.ElevationHint);
        }

        RefreshDisks();
    }

    private void ShowSettings()
    {
        VideoBox.Text = settings.VideoPath;
        PublishBox.Text = settings.PublishFolder;
        ImageBox.Text = settings.ImagePath;
        BundleBox.IsChecked = settings.BundlePackages;
        VerifyBox.IsChecked = settings.VerifyAfterWrite;
        HostBox.Text = settings.HostnamePattern.Replace("{n}", cardNumber.ToString());
        UserBox.Text = settings.UserName;
        KeyBox.Text = settings.SshPublicKeyFiles.FirstOrDefault() ?? "";
        SshBox.IsChecked = settings.EnableSsh;
        SsidBox.Text = settings.WifiSsid;
        CountryBox.Text = settings.WifiCountry;
        HiddenBox.IsChecked = settings.WifiHidden;
        TimezoneBox.Text = settings.Timezone;
        KeyboardBox.Text = settings.KeyboardLayout;
        HdmiBox.SelectedIndex = Math.Clamp(settings.HdmiPort, 0, 1);
        VolumeSlider.Value = settings.Volume;
        AudioBox.IsChecked = settings.Audio;
        QuietBox.IsChecked = settings.QuietBoot;
        BluetoothBox.IsChecked = settings.DisableBluetooth;
        UpdatesBox.IsChecked = settings.AutoUpdates;
    }

    private void ReadSettings()
    {
        settings.VideoPath = VideoBox.Text?.Trim() ?? "";
        settings.PublishFolder = PublishBox.Text?.Trim() ?? "";
        settings.ImagePath = ImageBox.Text?.Trim() ?? "";
        settings.BundlePackages = BundleBox.IsChecked == true;
        settings.VerifyAfterWrite = VerifyBox.IsChecked == true;
        settings.UserName = UserBox.Text?.Trim() is { Length: > 0 } user ? user : "pi";
        settings.AskForPassword = !string.IsNullOrEmpty(PasswordBox.Text);
        settings.SshPublicKeyFiles = KeyBox.Text?.Trim() is { Length: > 0 } key ? [key] : new ImagerSettings().SshPublicKeyFiles;
        settings.EnableSsh = SshBox.IsChecked == true;
        settings.SshPasswordLogin = settings.AskForPassword;
        settings.WifiSsid = SsidBox.Text?.Trim() ?? "";
        settings.WifiCountry = (CountryBox.Text?.Trim() ?? "US").ToUpperInvariant();
        settings.WifiHidden = HiddenBox.IsChecked == true;
        settings.Timezone = TimezoneBox.Text?.Trim() ?? "";
        settings.KeyboardLayout = KeyboardBox.Text?.Trim() ?? "";
        settings.HdmiPort = Math.Max(0, HdmiBox.SelectedIndex);
        settings.Volume = (int)VolumeSlider.Value;
        settings.Audio = AudioBox.IsChecked == true;
        settings.QuietBoot = QuietBox.IsChecked == true;
        settings.DisableBluetooth = BluetoothBox.IsChecked == true;
        settings.AutoUpdates = UpdatesBox.IsChecked == true;
    }

    private void RefreshDisks()
    {
        try
        {
            var disks = DiskPlatform.Current.List(settings);
            var writable = disks.Where(d => d.CanWrite).ToList();
            DiskBox.ItemsSource = writable;
            DiskBox.SelectedIndex = writable.Count == 1 ? 0 : -1;

            // Show why every other disk is not offered, so a missing card reader is easy to diagnose.
            var refused = disks.Where(d => !d.CanWrite).Select(d => $"{d.Describe()} (not offered: {d.RefusedBecause})");
            DiskNote.Text = writable.Count == 0
                ? "No SD card found. Insert one and press Refresh.\n" + string.Join("\n", refused)
                : string.Join("\n", refused);
        }
        catch (Exception e)
        {
            DiskNote.Text = "Could not list disks: " + e.Message;
        }

        UpdateWriteButton();
    }

    private void UpdateWriteButton()
    {
        WriteButton.IsEnabled = running is null && DiskBox.SelectedItem is DiskInfo && ConfirmBox.Text?.Trim() == "ERASE";
    }

    private async void OnWrite(object? sender, RoutedEventArgs e)
    {
        if (DiskBox.SelectedItem is not DiskInfo disk)
        {
            return;
        }

        ReadSettings();
        var hostname = HostBox.Text?.Trim().ToLowerInvariant() ?? "";
        var wifiPassword = WifiPasswordBox.Text ?? "";
        if (!ImagerJob.IsValidHostname(hostname))
        {
            Log("The hostname may only use letters, digits and hyphens (at most 63).");
            return;
        }

        if (settings.WifiSsid.Length > 0 && wifiPassword.Length is < WifiPsk.MinPassphrase or > WifiPsk.MaxPassphrase)
        {
            Log($"A WPA2 Wi-Fi password is {WifiPsk.MinPassphrase} to {WifiPsk.MaxPassphrase} characters.");
            return;
        }

        // Remember the form for next time. Passwords are not part of the settings, so they are never saved.
        settings.Save(SettingsPath);

        running = new CancellationTokenSource();
        UpdateWriteButton();
        ConfirmBox.Text = "";
        var password = PasswordBox.Text;
        try
        {
            await Task.Run(async () =>
            {
                var job = await PrepareAsync(running.Token);
                var answers = new CardAnswers(
                    hostname,
                    string.IsNullOrEmpty(password) ? null : Sha512Crypt.Hash(password),
                    job.ReadSshKeys(),
                    settings.WifiSsid.Length > 0 ? WifiPsk.Derive(settings.WifiSsid, wifiPassword) : null);
                job.WriteCard(disk, answers, running.Token);
            });

            cardNumber++;
            HostBox.Text = settings.HostnamePattern.Replace("{n}", cardNumber.ToString());
            Log("Insert the next card and press Refresh to write another.");
        }
        catch (Exception ex)
        {
            Log("Error: " + ex.Message);
        }
        finally
        {
            running = null;
            RefreshDisks();
        }
    }

    /// <summary>Gets the image and packages once, and again only when an input that affects them changes.</summary>
    private async Task<ImagerJob> PrepareAsync(CancellationToken cancel)
    {
        var key = string.Join("|", settings.ImagePath, settings.BundlePackages, settings.PublishFolder, settings.VideoPath);
        if (prepared is { } p && p.Key == key)
        {
            // The job holds this same settings object, so form changes such as Wi-Fi or volume still apply.
            return p.Job;
        }

        var job = new ImagerJob(settings);
        await job.PrepareAsync(cancel);
        prepared = (job, key);
        return job;
    }

    private void ShowProgress(string label, long done, long total)
    {
        const double MiB = 1024 * 1024;
        Bar.Value = total > 0 ? 100.0 * done / total : 0;
        ProgressText.Text = total > 0 ? $"{label}: {done / MiB:0} of {total / MiB:0} MiB" : $"{label}: {done / MiB:0} MiB";
    }

    private void Log(string text)
    {
        LogBox.Text += text + Environment.NewLine;
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    private async Task BrowseFile(TextBox target, string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
        {
            target.Text = path;
        }
    }

    private async Task BrowseFolder(TextBox target, string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            target.Text = path;
        }
    }
}
