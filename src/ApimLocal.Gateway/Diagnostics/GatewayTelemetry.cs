using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ApimLocal.Diagnostics;

/// <summary>
/// The gateway's OpenTelemetry signals: one activity source for request and policy spans, and one
/// meter for request, policy, and reload metrics. Both are cheap when nothing listens, so the gateway
/// records them unconditionally; <see cref="AddGatewayTelemetry"/> exports them only when an OTLP
/// endpoint is configured.
/// </summary>
public static class GatewayTelemetry
{
    public const string Name = "ApimLocal.Gateway";
    public const string DefaultServiceName = "apim-local";

    public static readonly string Version =
        typeof(GatewayTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static readonly ActivitySource Source = new(Name, Version);
    public static readonly Meter Meter = new(Name, Version);

    /// <summary>Requests that reached the gateway's APIM pipeline, tagged with API, operation, and status.</summary>
    public static readonly Counter<long> Requests = Meter.CreateCounter<long>(
        "apim_local.requests", "{request}", "Requests handled by the gateway's APIM pipeline.");

    public static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>(
        "apim_local.request.duration", "s", "Time from receiving a request to writing its response.");

    public static readonly Histogram<double> PolicyDuration = Meter.CreateHistogram<double>(
        "apim_local.policy.duration", "s", "Time each policy statement takes to run.");

    public static readonly Counter<long> PolicyErrors = Meter.CreateCounter<long>(
        "apim_local.policy.errors", "{error}", "Policy statements that threw, tagged with the policy and the error reason.");

    public static readonly Counter<long> Reloads = Meter.CreateCounter<long>(
        "apim_local.config.reloads", "{reload}", "Configuration loads, tagged with whether they succeeded.");

    /// <summary>The OTLP endpoint the standard OpenTelemetry variable sets, if any.</summary>
    public static string? OtlpEndpoint(IConfiguration configuration) =>
        configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] is { Length: > 0 } endpoint ? endpoint : null;

    /// <summary>Removes URL credentials, query, and fragment before a URL is emitted to telemetry.</summary>
    public static string SafeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "[redacted]";
        var builder = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
        return builder.Uri.ToString();
    }

    public static string ErrorReason(Exception exception) =>
        exception is ApimLocal.Context.PolicyErrorException policy ? policy.Reason : exception.GetType().Name;

    public static TracerProviderBuilder AddGatewayTracing(this TracerProviderBuilder tracing, bool includeLocal = false) => tracing
        .AddSource(Name)
        .AddAspNetCoreInstrumentation(options =>
        {
            options.Filter = http => includeLocal || !http.Request.Path.StartsWithSegments("/_local");
            options.RecordException = false;
        })
        .AddHttpClientInstrumentation(options => options.RecordException = false)
        .AddProcessor(new SafeUrlProcessor());

    private sealed class SafeUrlProcessor : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity)
        {
            // .NET 10's HTTP client emits exception events even with RecordException disabled.
            // Activity events are immutable; do not export a framework span containing one.
            if (activity.Kind is ActivityKind.Client or ActivityKind.Server &&
                activity.Events.Any(e => e.Name == "exception"))
            {
                activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
                return;
            }
            foreach (var key in new[] { "url.full", "http.url" })
                if (activity.GetTagItem(key) is string url) activity.SetTag(key, SafeUrl(url));
            if (activity.GetTagItem("url.query") is not null) activity.SetTag("url.query", "[redacted]");
            if (activity.Kind is ActivityKind.Client or ActivityKind.Server && activity.Status == ActivityStatusCode.Error)
                activity.SetStatus(ActivityStatusCode.Error);
        }
    }

    /// <summary>
    /// Sends traces, metrics, and logs over OTLP when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, using the
    /// standard <c>OTEL_*</c> variables for the protocol, headers, and service name. Without the variable,
    /// nothing is registered and the gateway runs as before.
    /// </summary>
    public static WebApplicationBuilder AddGatewayTelemetry(this WebApplicationBuilder builder)
    {
        if (OtlpEndpoint(builder.Configuration) is null) return builder;

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(builder.Configuration["OTEL_SERVICE_NAME"] ?? DefaultServiceName, serviceVersion: Version))
            .WithTracing(tracing => tracing.AddGatewayTracing())
            .WithMetrics(metrics => metrics
                .AddMeter(Name)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation())
            .UseOtlpExporter();

        return builder;
    }
}
