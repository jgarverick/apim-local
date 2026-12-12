using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ApimLocal.Configuration;
using ApimLocal.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

namespace ApimLocal.Tests;

/// <summary>
/// A real gateway on a loopback port, so it can forward to its own echo backend, with spans captured
/// in memory and log records captured by a test logger. Settings come from configuration, as Aspire
/// sets them, which also exercises <see cref="ConfigurationSettings"/>.
/// </summary>
public sealed class GatewayHost : IAsyncDisposable
{
    public const string SubscriptionKey = "test-key";
    public const string SubscriptionName = "tests";

    private readonly WebApplicationFactory<Program> _factory;

    public GatewayHost(string? artifacts = null, IDictionary<string, string?>? settings = null, bool captureTelemetry = true)
    {
        Artifacts = artifacts ?? CopyArtifacts();
        Port = FreePort();
        BaseUrl = $"http://127.0.0.1:{Port}";

        var all = new Dictionary<string, string?>
        {
            ["Gateway:ConfigPath"] = Artifacts,
            ["Gateway:GeneratedPath"] = Path.Combine(Artifacts, "..", "generated"),
            ["Gateway:WatchConfig"] = "false",
            ["ApimLocal:Apis:0:Name"] = "telemetry",
            ["ApimLocal:Apis:0:ServiceUrl"] = $"{BaseUrl}/_local/echo/telemetry",
            ["ApimLocal:Subscriptions:0:Name"] = SubscriptionName,
            ["ApimLocal:Subscriptions:0:Key"] = SubscriptionKey,
            ["ApimLocal:Subscriptions:0:Scope"] = "all",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) all[key] = value;

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            foreach (var (key, value) in all) web.UseSetting(key, value);
            // appsettings.json sets Urls to localhost:8080; this replaces it.
            web.UseSetting("Urls", BaseUrl);
            web.ConfigureLogging(logging => logging.AddProvider(Logs));
            if (captureTelemetry)
                web.ConfigureTestServices(services => services.AddOpenTelemetry().WithTracing(tracing => tracing
                    .AddGatewayTracing(includeLocal: true)
                    .AddInMemoryExporter(Spans)));
        });
        _factory.UseKestrel();
        _factory.StartServer();
        // The test process listens to System.Net.Http too, so without this the client's own span would
        // replace the traceparent that SendAsync sets.
        Client = new HttpClient(new SocketsHttpHandler { ActivityHeadersPropagator = null }) { BaseAddress = new Uri(BaseUrl) };
    }

    public string Artifacts { get; }
    public int Port { get; }
    public string BaseUrl { get; }
    public HttpClient Client { get; }
    public List<Activity> Spans { get; } = new();
    public CapturingLoggerProvider Logs { get; } = new();
    public IServiceProvider Services => _factory.Services;

    /// <summary>Sends a request in a new trace, and returns the response with that trace's ID.</summary>
    public async Task<(HttpResponseMessage Response, ActivityTraceId TraceId)> SendAsync(HttpRequestMessage request)
    {
        var traceId = ActivityTraceId.CreateRandom();
        request.Headers.TryAddWithoutValidation("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01");
        var response = await Client.SendAsync(request);
        return (response, traceId);
    }

    /// <summary>The finished spans of one trace. Spans end after the response is written, so this waits briefly for them.</summary>
    public async Task<IReadOnlyList<Activity>> TraceAsync(ActivityTraceId traceId, Func<IReadOnlyList<Activity>, bool> complete)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            List<Activity> spans;
            lock (Spans) spans = Spans.Where(s => s.TraceId == traceId).ToList();
            if (complete(spans)) return spans;
            await Task.Delay(100);
        }
        lock (Spans) return Spans.Where(s => s.TraceId == traceId).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
    }

    /// <summary>Copies the test artifacts to a new temporary folder, so a test can change them.</summary>
    public static string CopyArtifacts()
    {
        var root = Path.Combine(Path.GetTempPath(), "apim-local-tests", Guid.NewGuid().ToString("n"));
        var target = Path.Combine(root, "artifacts");
        var source = Path.Combine(AppContext.BaseDirectory, "Artifacts");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        return target;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Properties, bool HasCurrentActivity, Exception? Exception)> Records { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Records);

    public void Dispose() { }

    private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, string, IReadOnlyDictionary<string, object?>, bool, Exception?)> records) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            records.Enqueue((category, logLevel, formatter(state, exception), properties, Activity.Current is not null, exception));
        }
    }
}
