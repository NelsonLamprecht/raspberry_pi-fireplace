using VideoLoop.Host;

// The host: a long-running program that systemd starts at boot. Its only job is to keep mpv playing the
// video, so there are no web pages or APIs here; the supervisor below does all the work.
var builder = Host.CreateApplicationBuilder(args);

// When started by systemd (Type=notify in the service file) this tells systemd "I am ready" once the host is up,
// and makes the log lines carry the severity that journalctl understands. Outside systemd it does nothing,
// so the same program also runs by hand in a terminal for testing.
builder.Services.AddSystemd();

// Settings come from appsettings.json (next to the program), then environment variables, then the command
// line, so any of them can be changed without rebuilding. See PlayerOptions for the list.
// ValidateOnStart: impossible values (see PlayerOptionsValidator) stop the host at start with a clear message,
// instead of turning up later as a busy loop or a player that is restarted every few milliseconds.
builder.Services.AddOptions<PlayerOptions>()
    .Bind(builder.Configuration.GetSection(PlayerOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<PlayerOptions>, PlayerOptionsValidator>();

// Player starts, restarts and failures, also written to a small file on the boot partition that survives power
// cuts (the journal is kept in RAM). See EventLog.
builder.Services.AddSingleton<EventLog>();

// One record per start in the log: host version, image commit, settings, and the video's size and SHA-256.
builder.Services.AddHostedService<StartupReport>();
builder.Services.AddHostedService<MpvSupervisor>();

await builder.Build().RunAsync();
