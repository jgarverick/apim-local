using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using ApimLocal.Configuration;
using ApimLocal.Expressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Local;

/// <summary>
/// The management API contract that tools such as the VS Code extension depend on: discovery,
/// identity, and lifecycle. Change a response shape here only together with <see cref="ApiVersion"/>.
/// </summary>
public static class ManagementEndpoints
{
    /// <summary>
    /// Version of the management API contract. Increase it only for changes that break clients, such as a
    /// removed or renamed field. Adding a field or an endpoint doesn't change it.
    /// </summary>
    public const int ApiVersion = 1;

    private static readonly DateTime StartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime();

    public static void MapManagementEndpoints(this WebApplication app)
    {
        // Liveness only. Never requires a management key, so tools can find a gateway before they have one.
        app.MapGet("/_local/health", () => Json(new JObject { ["status"] = "ok" }));

        app.MapGet("/_local/api/info", (ConfigStore store, ExpressionCompiler compiler, IServer server, IOptions<GatewayOptions> options) =>
        {
            var sources = store.ResolveSources();
            var gateway = options.Value;
            var assembly = typeof(ManagementEndpoints).Assembly;
            return Json(new JObject
            {
                ["name"] = "apim-local",
                ["version"] = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                              ?? assembly.GetName().Version?.ToString(),
                ["apiVersion"] = ApiVersion,
                ["processId"] = Environment.ProcessId,
                ["runtime"] = RuntimeInformation.FrameworkDescription,
                ["os"] = RuntimeInformation.OSDescription,
                ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                ["inContainer"] = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase),
                ["urls"] = new JArray(server.Features.Get<IServerAddressesFeature>()?.Addresses ?? Array.Empty<string>()),
                ["paths"] = new JObject
                {
                    ["artifacts"] = sources.ArtifactsRoot,
                    ["localSettings"] = sources.LocalSettingsPath,
                    ["overrides"] = sources.OverridesPath,
                    ["generated"] = compiler.GeneratedRoot,
                },
                ["debugExpressions"] = gateway.DebugExpressions,
                ["expressionSourceMapping"] = compiler.MapToPolicy ? "policy" : "generated",
                ["startedAt"] = StartedAt,
            });
        });

        // A session for an embedded control surface, so the key itself never reaches page script.
        app.MapPost("/_local/api/ui-session", (UiSessions sessions) =>
        {
            var session = sessions.Create();
            return Json(new JObject
            {
                ["session"] = session,
                ["path"] = "/_local/ui?" + UiSessions.QueryName + "=" + session,
            });
        });

        // Every compiled expression, with its policy location and its generated method, for breakpoints and navigation.
        app.MapGet("/_local/api/expressions", (ConfigStore store) =>
        {
            var assembly = store.Current.Expressions;
            var sources = store.ResolveSources();
            return Json(new JObject
            {
                ["generation"] = assembly?.Generation,
                ["expressions"] = new JArray((assembly?.Expressions ?? Array.Empty<ExpressionInfo>()).Select(e => new JObject
                {
                    ["location"] = e.Location,
                    ["file"] = e.SourceFile,
                    ["path"] = Path.IsPathRooted(e.SourceFile) ? e.SourceFile : Path.GetFullPath(Path.Combine(sources.ArtifactsRoot, e.SourceFile)),
                    ["line"] = e.SourceLine,
                    ["codeLine"] = e.CodeLine,
                    ["section"] = e.Section,
                    ["policy"] = e.Policy,
                    ["generatedFile"] = e.GeneratedFile,
                    ["generatedLine"] = e.GeneratedLine,
                    ["method"] = e.Method,
                    ["isBlock"] = e.IsBlock,
                })),
            });
        });

        // Clean stop. The response goes out first, then the host shuts down, which finishes in-flight requests.
        app.MapPost("/_local/api/shutdown", (HttpContext http, IHostApplicationLifetime lifetime, ILoggerFactory loggers) =>
        {
            loggers.CreateLogger("ApimLocal.Management").LogInformation("Shutdown requested through the management API");
            http.Response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Text(new JObject { ["stopping"] = true }.ToString(Formatting.None), "application/json", statusCode: StatusCodes.Status202Accepted);
        });
    }

    private static IResult Json(JToken token) => Results.Text(token.ToString(Formatting.None), "application/json");
}
