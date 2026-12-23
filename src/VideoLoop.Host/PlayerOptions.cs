namespace VideoLoop.Host;

/// <summary>
/// Settings for the player, read from the "Player" section of appsettings.json. Any of them can be changed
/// without rebuilding: edit /opt/videoloop/appsettings.json, or set an environment variable in the service
/// file such as <c>Player__Volume=60</c> (two underscores stand for the colon in the setting name).
/// </summary>
internal sealed class PlayerOptions
{
    public const string SectionName = "Player";

    /// <summary>The video to loop.</summary>
    public string VideoPath { get; set; } = "/opt/videoloop/video.mkv";

    /// <summary>The mpv program. /usr/bin/mpv is where "apt install mpv" puts it.</summary>
    public string MpvPath { get; set; } = "/usr/bin/mpv";

    /// <summary>
    /// mpv's name for the sound output. "alsa/hdmi:CARD=vc4hdmi0,DEV=0" is HDMI port 0 of a Raspberry Pi 4 (the
    /// micro-HDMI connector next to the USB-C power port); use vc4hdmi1 for the other one.
    /// Run "mpv --audio-device=help" on the Pi to list what is available. Empty = mpv's default.
    /// </summary>
    public string AudioDevice { get; set; } = "alsa/hdmi:CARD=vc4hdmi0,DEV=0";

    /// <summary>Player volume, 0 to 100 (mpv's own scale; 100 = the file's own level). The TV's volume is the other control.</summary>
    public int Volume { get; set; } = 100;

    /// <summary>
    /// mpv video output. "gpu" with "--gpu-context=drm" in <see cref="ExtraArguments"/> (what appsettings.json sets)
    /// lets the GPU draw straight to the screen with no desktop. "drm" also needs no desktop, but converts and
    /// copies every frame on the CPU, which can drop frames at 1080p60. Other values are for testing, for example
    /// "null" (draw nothing) or "x11" on a desktop.
    /// </summary>
    public string VideoOutput { get; set; } = "drm";

    /// <summary>
    /// How mpv decodes video: one method, or a comma-separated list tried in order. "auto-safe" uses the Pi's
    /// hardware decoder when mpv can and falls back to the CPU otherwise (1080p30 H.264 is easy for the Pi 4's four
    /// cores). "drm,auto-safe" (what appsettings.json sets) tries "drm" first, which hands frames to the GPU without
    /// a copy, and uses "auto-safe" for clips it cannot decode, such as H.264. "no" forces the CPU.
    /// </summary>
    public string HardwareDecoding { get; set; } = "auto-safe";

    /// <summary>mpv's audio output driver override; empty = mpv chooses (alsa on the Pi). "null" = silent, for testing.</summary>
    public string AudioOutput { get; set; } = "";

    /// <summary>Show the picture full screen. Turn off only when testing in a window.</summary>
    public bool Fullscreen { get; set; } = true;

    /// <summary>Extra mpv options, each as a separate entry, for example "--video-sync=display-resample".</summary>
    public string[] ExtraArguments { get; set; } = [];

    /// <summary>
    /// Where mpv listens for commands. A systemd service with RuntimeDirectory=videoloop gets /run/videoloop,
    /// which is created fresh at start, owned by the service user, and removed at stop.
    /// </summary>
    public string SocketPath { get; set; } = "/run/videoloop/mpv.sock";

    // ---------------------------------------------------------------- watching mpv

    /// <summary>How often to ask mpv whether it is alive and playing, in seconds.</summary>
    public double HealthCheckSeconds { get; set; } = 5;

    /// <summary>How long to wait for mpv to answer one question, in seconds, before counting it as missed.</summary>
    public double ReplyTimeoutSeconds { get; set; } = 3;

    /// <summary>
    /// How many checks in a row may fail before mpv is declared stuck and restarted. A "failure" is no answer,
    /// or an answer saying the playback position has not moved. 3 checks at 5 s apart = about 15 seconds.
    /// </summary>
    public int MaxMissedChecks { get; set; } = 3;

    /// <summary>
    /// How long mpv gets after starting to open its control socket and begin playing, in seconds. Opening a
    /// video, and the screen switching mode, can take a few seconds on a Pi.
    /// </summary>
    public double StartupGraceSeconds { get; set; } = 20;

    // ---------------------------------------------------------------- restarting mpv

    /// <summary>Wait this long, in seconds, before the first restart.</summary>
    public double RestartDelaySeconds { get; set; } = 1;

    /// <summary>Each further failed restart doubles the wait (1, 2, 4, 8 ...) up to this many seconds.</summary>
    public double MaxRestartDelaySeconds { get; set; } = 60;

    /// <summary>
    /// If mpv ran at least this many seconds before it failed, the problem is probably new, so the wait goes back
    /// to the first value instead of continuing to grow.
    /// </summary>
    public double StableAfterSeconds { get; set; } = 60;

    // ---------------------------------------------------------------- event log

    /// <summary>
    /// The power-cut-proof event log (see EventLog), on the boot partition so a PC can read it. Empty = off.
    /// systemd opens this exact path (OpenFile= in videoloop.service); any other must be writable by videoloop.
    /// </summary>
    public string EventsLogPath { get; set; } = "/boot/firmware/videoloop/events.log";

    /// <summary>
    /// Rotate events.log to events.log.1 past this size. 256 KiB is several thousand lines, months of normal running.
    /// </summary>
    public long EventsLogMaxBytes { get; set; } = 256 * 1024;

    // ---------------------------------------------------------------- diagnostics log

    /// <summary>
    /// Playback diagnostics (see DiagnosticsReporter): decoder, dropped frames, temperature and clock, one line at a
    /// time while the video plays. Empty = off. Opened by systemd in the same way as EventsLogPath.
    /// </summary>
    public string DiagnosticsLogPath { get; set; } = "/boot/firmware/videoloop/diagnostics.log";

    /// <summary>
    /// Rotate diagnostics.log to diagnostics.log.1 past this size. 256 KiB is about 1000 lines: at one line every
    /// 5 minutes, over 3 days in each of the two files.
    /// </summary>
    public long DiagnosticsLogMaxBytes { get; set; } = 256 * 1024;

    /// <summary>Seconds between two lines. 300 = 5 minutes, so the card gets only a few small writes an hour.</summary>
    public double DiagnosticsIntervalSeconds { get; set; } = 300;
}
