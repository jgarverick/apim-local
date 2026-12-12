using ApimLocal.Configuration;
using ApimLocal.Diagnostics;
using ApimLocal.Expressions;
using ApimLocal.Local;
using ApimLocal.Pipeline;
using ApimLocal.Policies;

// apim-local validate [options]: check the configuration and exit, without listening.
var validate = ValidateCommand.TryTake(ref args);

// Load appsettings.json from the gateway's own folder, not the current folder, so the .NET tool and
// editors that start the gateway from your workspace get the same logging and defaults as dotnet run.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });

// Short options for the settings tools pass most. The long --Gateway:* forms keep working.
builder.Configuration.AddCommandLine(args, new Dictionary<string, string>
{
    ["--artifacts"] = "Gateway:ConfigPath",
    ["--settings"] = "Gateway:LocalSettingsPath",
    ["--overrides"] = "Gateway:OverridesPath",
    ["--generated"] = "Gateway:GeneratedPath",
    ["--key"] = "Gateway:ManagementKey",
});

// --port binds to the loopback address only. 0 lets the OS pick a free port; the ready line reports it.
var portIndex = Array.IndexOf(args, "--port");
if (portIndex >= 0 && portIndex + 1 < args.Length && int.TryParse(args[portIndex + 1], out var port))
    builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

if (validate) ValidateCommand.Configure(builder);

// OpenTelemetry over OTLP, only when OTEL_EXPORTER_OTLP_ENDPOINT is set.
// YARP logs raw destination URLs and exceptions, which can include backend credentials.
builder.Logging.AddFilter("Yarp.ReverseProxy.Forwarder", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.AddGatewayTelemetry();

builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("Gateway"));
builder.Services.AddHttpForwarder();

builder.Services.AddSingleton<RequestLog>();
builder.Services.AddSingleton<UiSessions>();
builder.Services.AddSingleton<RuntimeToggles>();
builder.Services.AddSingleton<ExpressionCompiler>();
builder.Services.AddSingleton<ConfigLoader>();
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ConfigStore>());

builder.Services.AddSingleton<BackendForwarder>();
builder.Services.AddSingleton<RateLimitStore>();
builder.Services.AddSingleton<OpenIdConfigurationCache>();
builder.Services.AddSingleton<ValueCache>();
builder.Services.AddSingleton<PolicyHttpClient>();
builder.Services.AddSingleton<PolicyRuntime>();
builder.Services.AddSingleton<GatewayPipeline>();

var app = builder.Build();
if (validate) return ValidateCommand.Run(app.Services, Console.Out, Console.Error);

app.UseMiddleware<ManagementKeyMiddleware>();
app.MapManagementEndpoints();
app.MapLocalEndpoints();

// Everything that isn't a /_local endpoint goes through the APIM pipeline.
var pipeline = app.Services.GetRequiredService<GatewayPipeline>();
app.Map("/{**path}", pipeline.HandleAsync);

// One machine-readable line once the gateway is listening, for tools that start it.
app.Lifetime.ApplicationStarted.Register(() =>
{
    var urls = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
        .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses.ToArray() ?? Array.Empty<string>();
    var ready = new Newtonsoft.Json.Linq.JObject
    {
        ["url"] = urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.Ordinal)) ?? urls.FirstOrDefault(),
        ["urls"] = new Newtonsoft.Json.Linq.JArray(urls),
        ["pid"] = Environment.ProcessId,
        ["apiVersion"] = ManagementEndpoints.ApiVersion,
        ["configLoaded"] = app.Services.GetRequiredService<ConfigStore>().LoadErrors.Count == 0,
    };
    Console.Out.WriteLine("APIM-LOCAL-READY " + ready.ToString(Newtonsoft.Json.Formatting.None));
    Console.Out.Flush();
});

app.Run();
return 0;

public partial class Program;
