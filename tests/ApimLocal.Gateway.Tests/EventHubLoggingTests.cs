using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using ApimLocal.Configuration;
using ApimLocal.Context;
using ApimLocal.Expressions;
using ApimLocal.Policies;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ApimLocal.Tests;

// Meters are process-wide, so tests that call /telemetry/signals run one at a time.
[Collection("telemetry signals")]
public sealed class EventHubLoggingTests : IAsyncLifetime
{
    private GatewayHost _gateway = null!;

    public ValueTask InitializeAsync()
    {
        _gateway = new GatewayHost();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    [Fact]
    public async Task Event_hub_message_is_not_added_to_the_trace_header()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/telemetry/signals");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);

        var (response, _) = await _gateway.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.DoesNotContain("signal from tests", response.Headers.GetValues("x-apim-local-trace").Single());
        Assert.Contains(_gateway.Logs.Records, record =>
            record.Category == LogToEventHubPolicy.LoggerCategory &&
            record.Message.Contains("signal from tests", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Partition_values_are_structured_log_properties_without_an_activity()
    {
        var compiler = _gateway.Services.GetRequiredService<ExpressionCompiler>();
        var parseContext = new PolicyParseContext(compiler,
            new Dictionary<string, BackendDefinition>(), new List<CompiledExpression>(), new List<string>(),
            "unit-test", PolicySection.Inbound);
        var policy = new LogToEventHubPolicy(
            System.Xml.Linq.XElement.Parse(
                """<log-to-eventhub logger-id="audit" partition-id="partition-7" partition-key="partition-key-7">audit message</log-to-eventhub>"""),
            parseContext);
        var context = (GatewayContext)RuntimeHelpers.GetUninitializedObject(typeof(GatewayContext));
        var runtime = _gateway.Services.GetRequiredService<PolicyRuntime>();
        var previousActivity = Activity.Current;
        Activity.Current = null;
        try
        {
            await policy.ExecuteAsync(context, runtime);
        }
        finally
        {
            Activity.Current = previousActivity;
        }

        var record = Assert.Single(_gateway.Logs.Records, entry =>
            entry.Category == LogToEventHubPolicy.LoggerCategory &&
            entry.Message.Contains("audit message", StringComparison.Ordinal));
        Assert.False(record.HasCurrentActivity);
        Assert.Equal("partition-7", record.Properties["PartitionId"]);
        Assert.Equal("partition-key-7", record.Properties["PartitionKey"]);
    }
}
