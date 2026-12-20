using VideoLoop.Host;

// The host: a long-running program that systemd starts at boot. Its only job is to keep mpv playing the
// video, so there are no web pages or APIs here; the supervisor below does all the work.
var builder = Host.CreateApplicationBuilder(args);

// Under systemd (Type=notify): signals readiness and tags log lines with journald severities. No-op elsewhere.
builder.Services.AddSystemd();

// Settings: appsettings.json, then environment variables, then the command line (see PlayerOptions).
// ValidateOnStart: impossible values (see PlayerOptionsValidator) stop the host at start with a clear message.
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

// Argon ONE case fan speed over I2C (Fan section; only in ArgonI2c mode). Not validated at start on purpose: a bad
// fan setting is logged by FanService and must never stop the video.
builder.Services.Configure<FanOptions>(builder.Configuration.GetSection(FanOptions.SectionName));
builder.Services.AddHostedService<FanService>();

await builder.Build().RunAsync();
