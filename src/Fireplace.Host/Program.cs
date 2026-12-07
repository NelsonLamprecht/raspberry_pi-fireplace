using Fireplace.Host;

// The host: a long-running program that systemd starts at boot. Its only job is to keep mpv playing the
// fireplace video, so there are no web pages or APIs here; the supervisor below does all the work.
var builder = Host.CreateApplicationBuilder(args);

// When started by systemd (Type=notify in the service file) this tells systemd "I am ready" once the host is up,
// and makes the log lines carry the severity that journalctl understands. Outside systemd it does nothing,
// so the same program also runs by hand in a terminal for testing.
builder.Services.AddSystemd();

// Settings come from appsettings.json (next to the program), then environment variables, then the command
// line, so any of them can be changed without rebuilding. See PlayerOptions for the list.
builder.Services.Configure<PlayerOptions>(builder.Configuration.GetSection(PlayerOptions.SectionName));

builder.Services.AddHostedService<MpvSupervisor>();

await builder.Build().RunAsync();
