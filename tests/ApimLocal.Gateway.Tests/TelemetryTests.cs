using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using ApimLocal.Diagnostics;
using ApimLocal.Policies;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

// Meters are process-wide, so tests that call /telemetry/signals run one at a time.
[Collection("telemetry signals")]
public sealed class TelemetryTests : IAsyncLifetime
{
    private GatewayHost _gateway = null!;

    public ValueTask InitializeAsync()
    {
        _gateway = new GatewayHost();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    [Fact]
    public async Task Request_has_section_and_statement_spans_under_one_trace_with_the_backend()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/telemetry/items/7");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);

        var (response, traceId) = await _gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The backend is the gateway's own echo endpoint, so its server span shows that traceparent reached it.
        var spans = await _gateway.TraceAsync(traceId, s => s.Count(x => x.Kind == ActivityKind.Server) >= 2 && s.Any(x => x.DisplayName == "outbound"));
        var server = Assert.Single(spans, s => s.Kind == ActivityKind.Server && s.GetTagItem("apim_local.api.id") is not null);
        Assert.Equal("telemetry", server.GetTagItem("apim_local.api.id"));
        Assert.Equal("get-item", server.GetTagItem("apim_local.operation.id"));
        Assert.Equal(GatewayHost.SubscriptionName, server.GetTagItem("apim_local.subscription.id"));

        var inbound = Assert.Single(spans, s => s.DisplayName == "inbound");
        var backend = Assert.Single(spans, s => s.DisplayName == "backend");
        Assert.Single(spans, s => s.DisplayName == "outbound");
        Assert.Equal(server.SpanId, inbound.ParentSpanId);

        var setHeader = Assert.Single(spans, s => s.DisplayName == "set-header");
        Assert.Equal(inbound.SpanId, setHeader.ParentSpanId);
        Assert.Equal("inbound", setHeader.GetTagItem("apim_local.policy.section"));
        Assert.Contains("policy.xml", (string)setHeader.GetTagItem("apim_local.policy.source")!);

        // Statements nested in choose are children of the choose span.
        var choose = Assert.Single(spans, s => s.DisplayName == "choose");
        var setQuery = Assert.Single(spans, s => s.DisplayName == "set-query-parameter");
        Assert.Equal(choose.SpanId, setQuery.ParentSpanId);

        var forward = Assert.Single(spans, s => s.DisplayName == "forward-request");
        Assert.Equal(backend.SpanId, forward.ParentSpanId);
        var echo = Assert.Single(spans, s => s.Kind == ActivityKind.Server && s != server);
        Assert.Equal(traceId, echo.TraceId);
    }

    [Fact]
    public async Task Subscription_key_never_appears_in_span_attributes()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/telemetry/items/1?subscription-key={GatewayHost.SubscriptionKey}");
        var (response, traceId) = await _gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var spans = await _gateway.TraceAsync(traceId, s => s.Any(x => x.DisplayName == "outbound"));
        Assert.NotEmpty(spans);
        foreach (var span in spans)
        foreach (var (key, value) in span.TagObjects)
            Assert.DoesNotContain(GatewayHost.SubscriptionKey, value?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Throwing_expression_records_an_exception_event_on_its_statement()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/telemetry/broken");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);

        var (response, traceId) = await _gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var spans = await _gateway.TraceAsync(traceId, s => s.Any(x => x.DisplayName == "on-error"));
        var statement = Assert.Single(spans, s => s.DisplayName == "set-variable");
        Assert.Equal(ActivityStatusCode.Error, statement.Status);
        Assert.Contains(statement.Events, e => e.Name == "exception");
        Assert.NotNull(statement.GetTagItem("apim_local.error.reason"));
        Assert.Equal(ActivityStatusCode.Error, Assert.Single(spans, s => s.DisplayName == "inbound").Status);
        Assert.Single(spans, s => s.DisplayName == "on-error");
    }

    [Fact]
    public async Task Failed_forwarding_does_not_export_token_in_spans_or_logs()
    {
        const string token = "secret-token-not-for-telemetry";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        await using var gateway = new GatewayHost(settings: new Dictionary<string, string?>
        {
            ["ApimLocal:Apis:0:ServiceUrl"] = $"http://127.0.0.1:{unusedPort}",
            ["Logging:LogLevel:Default"] = "Debug",
        });
        var request = new HttpRequestMessage(HttpMethod.Get, $"/telemetry/items/1?access_token={token}&other={token}");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        var (response, traceId) = await gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        var spans = await gateway.TraceAsync(traceId, s => s.Any(x => x.Kind == ActivityKind.Server && x.GetTagItem("apim_local.api.id") is not null));
        var section = Assert.Single(spans, s => s.DisplayName == "backend");
        var statement = Assert.Single(spans, s => s.DisplayName == "forward-request");
        Assert.Equal(ActivityStatusCode.Error, section.Status);
        Assert.Equal(ActivityStatusCode.Error, statement.Status);
        Assert.Equal("BackendConnectionFailure", statement.GetTagItem("apim_local.error.reason"));
        Assert.Contains(statement.Events, e => e.Name == "exception" && e.Tags.Any(t => t.Key == "exception.type"));
        Assert.DoesNotContain(spans, s => s.Kind == ActivityKind.Client);

        foreach (var span in spans)
        {
            Assert.DoesNotContain(token, span.StatusDescription ?? "", StringComparison.Ordinal);
            foreach (var (_, value) in span.TagObjects)
                Assert.DoesNotContain(token, value?.ToString() ?? "", StringComparison.Ordinal);
            foreach (var evt in span.Events)
            foreach (var (_, value) in evt.Tags)
                Assert.DoesNotContain(token, value?.ToString() ?? "", StringComparison.Ordinal);
        }

        Assert.Contains(gateway.Logs.Records, r => r.Category.Contains("BackendForwarder") && r.Message.Contains("Forwarding"));
        Assert.Contains(gateway.Logs.Records, r => r.Category.Contains("GatewayPipeline") && r.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        foreach (var record in gateway.Logs.Records)
        {
            Assert.DoesNotContain(token, record.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(token, record.Exception?.ToString() ?? "", StringComparison.Ordinal);
            foreach (var value in record.Properties.Values)
                Assert.DoesNotContain(token, value?.ToString() ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Outgoing_http_span_removes_query_from_url()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/telemetry/items/1?unknown=secret-query-value");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        var (response, traceId) = await _gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var spans = await _gateway.TraceAsync(traceId, s => s.Any(x => x.Kind == ActivityKind.Client));
        var client = Assert.Single(spans, s => s.Kind == ActivityKind.Client);
        Assert.Equal($"{_gateway.BaseUrl}/_local/echo/telemetry/items/1", client.GetTagItem("url.full"));
        Assert.DoesNotContain(spans.SelectMany(s => s.TagObjects), t => t.Value?.ToString()?.Contains("secret-query-value", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Safe_url_removes_credentials_and_query()
    {
        var uri = new UriBuilder("https://example.com/path") { UserName = "user", Password = "password", Query = "token=secret", Fragment = "fragment" };
        Assert.Equal("https://example.com/path", GatewayTelemetry.SafeUrl(uri.Uri.ToString()));
        Assert.Equal("[redacted]", GatewayTelemetry.SafeUrl("not a url?token=secret"));
    }

    [Fact]
    public async Task Emit_metric_adds_to_a_counter_and_log_to_eventhub_writes_a_log_record()
    {
        var measurements = new List<(double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == GatewayTelemetry.Name && instrument.Name == "Test_Calls") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            lock (measurements) measurements.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        });
        listener.Start();

        var request = new HttpRequestMessage(HttpMethod.Get, "/telemetry/signals");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        var (response, _) = await _gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        (double Value, Dictionary<string, object?> Tags) measurement;
        lock (measurements) measurement = Assert.Single(measurements);
        Assert.Equal(2, measurement.Value);
        Assert.Equal("telemetry", measurement.Tags["API ID"]);
        Assert.Equal(GatewayHost.SubscriptionName, measurement.Tags["caller"]);
        Assert.Equal("tests", measurement.Tags["apim_local.metric.namespace"]);

        Assert.Contains(_gateway.Logs.Records, r =>
            r.Category == LogToEventHubPolicy.LoggerCategory && r.Message.Contains("audit") && r.Message.Contains($"signal from {GatewayHost.SubscriptionName}"));
    }

    [Theory]
    [InlineData("Test Calls", "Test_Calls")]
    [InlineData("requests/sec", "requests/sec")]
    [InlineData("1st", "metric_1st")]
    public void Metric_names_become_valid_instrument_names(string name, string expected)
        => Assert.Equal(expected, EmitMetricPolicy.InstrumentName(name));

    [Fact]
    public async Task Health_is_ok_after_a_successful_load()
    {
        var response = await _gateway.Client.GetAsync("/_local/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", JObject.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))["status"]?.ToString());
    }
}
