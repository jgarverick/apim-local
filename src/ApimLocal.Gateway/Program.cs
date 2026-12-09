using ApimLocal.Configuration;
using ApimLocal.Diagnostics;
using ApimLocal.Expressions;
using ApimLocal.Local;
using ApimLocal.Pipeline;
using ApimLocal.Policies;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("Gateway"));
builder.Services.AddHttpForwarder();

builder.Services.AddSingleton<RequestLog>();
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

app.MapManagementEndpoints();
app.MapLocalEndpoints();

// Everything that isn't a /_local endpoint goes through the APIM pipeline.
var pipeline = app.Services.GetRequiredService<GatewayPipeline>();
app.Map("/{**path}", pipeline.HandleAsync);

app.Run();

public partial class Program;
