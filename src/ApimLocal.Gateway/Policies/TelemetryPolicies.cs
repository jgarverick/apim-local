using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ApimLocal.Context;
using ApimLocal.Diagnostics;
using ApimLocal.Expressions;

namespace ApimLocal.Policies;

/// <summary>
/// <c>emit-metric</c>: adds the value to a counter on the gateway's meter, named after the metric, with
/// its dimensions and namespace as tags. In Azure the metric goes to Application Insights; locally it
/// goes wherever OTLP sends the gateway's metrics, such as the Aspire dashboard.
/// </summary>
public sealed partial class EmitMetricPolicy : Policy
{
    private static readonly ConcurrentDictionary<string, Counter<double>> Counters = new(StringComparer.Ordinal);

    private readonly string _name;
    private readonly string _instrument;
    private readonly string _namespace;
    private readonly PolicyValue _value;
    private readonly IReadOnlyList<(string Name, PolicyValue? Value)> _dimensions;

    public EmitMetricPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _name = element.Attribute("name")?.Value is { Length: > 0 } name ? name : throw new PolicyParseException("emit-metric requires the 'name' attribute.");
        _instrument = InstrumentName(_name);
        _namespace = element.Attribute("namespace")?.Value ?? "API Management";
        _value = pc.Attribute(element, "value") ?? PolicyValue.Literal("1");
        _dimensions = element.Elements("dimension")
            .Select(d => (d.Attribute("name")?.Value ?? string.Empty, pc.Attribute(d, "value")))
            .Where(d => d.Item1.Length > 0)
            .ToList();
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var text = await _value.EvaluateStringAsync(context);
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            throw new PolicyErrorException("emit-metric", "InvalidMetricValue", $"emit-metric '{_name}' value '{text}' isn't a number.", 500);

        var tags = new TagList { { "apim_local.metric.namespace", _namespace } };
        var notes = new List<string>();
        foreach (var (name, dimension) in _dimensions)
        {
            var dimensionValue = dimension is null ? DefaultDimension(name, context) : await dimension.EvaluateStringAsync(context) ?? string.Empty;
            tags.Add(name, dimensionValue);
            notes.Add($"{name}={dimensionValue}");
        }

        Counters.GetOrAdd(_instrument, n => GatewayTelemetry.Meter.CreateCounter<double>(n, description: $"emit-metric '{_name}'")).Add(value, tags);
        if (context.CurrentStep is { } step)
            step.Note = $"{_name} += {value.ToString(CultureInfo.InvariantCulture)}{(notes.Count > 0 ? " (" + string.Join(", ", notes) + ")" : string.Empty)}";
    }

    /// <summary>The values APIM fills in for a dimension that has a well-known name and no value.</summary>
    private static string DefaultDimension(string name, GatewayContext context) => name.ToLowerInvariant() switch
    {
        "api id" => context.Api.Id,
        "operation id" => context.Operation.Id,
        "product id" => context.Product?.Id ?? "N/A",
        "subscription id" => context.Subscription?.Id ?? "N/A",
        "user id" => context.User?.Id ?? "N/A",
        "location" => context.Deployment.Region,
        "gateway id" => context.Deployment.GatewayId,
        _ => "N/A",
    };

    /// <summary>OpenTelemetry instrument names allow letters, digits, and <c>_ . - /</c>, and start with a letter.</summary>
    public static string InstrumentName(string name)
    {
        var cleaned = InvalidInstrumentCharacters().Replace(name.Trim(), "_");
        if (cleaned.Length == 0 || !char.IsAsciiLetter(cleaned[0])) cleaned = "metric_" + cleaned;
        return cleaned.Length > 255 ? cleaned[..255] : cleaned;
    }

    [GeneratedRegex(@"[^A-Za-z0-9_.\-/]")]
    private static partial Regex InvalidInstrumentCharacters();
}

/// <summary>
/// <c>log-to-eventhub</c>: writes the message as a log record from the <c>ApimLocal.Gateway.EventHub</c>
/// category, with the logger ID, partition ID, and partition key as properties. In Azure the message goes to Event Hubs;
/// locally it goes to the console log and, when OTLP is on, to the collector with the request's trace.
/// </summary>
public sealed class LogToEventHubPolicy : Policy
{
    public const string LoggerCategory = "ApimLocal.Gateway.EventHub";

    private readonly string _loggerId;
    private readonly string? _partitionId;
    private readonly PolicyValue? _partitionKey;
    private readonly PolicyValue _message;

    public LogToEventHubPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _loggerId = element.Attribute("logger-id")?.Value is { Length: > 0 } id ? id : throw new PolicyParseException("log-to-eventhub requires the 'logger-id' attribute.");
        _partitionId = element.Attribute("partition-id")?.Value;
        _partitionKey = pc.Attribute(element, "partition-key");
        _message = pc.Value(element.Value, element);
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var message = await _message.EvaluateStringAsync(context) ?? string.Empty;
        var partitionKey = _partitionKey is null ? null : await _partitionKey.EvaluateStringAsync(context);

        runtime.EventHubLogger.LogInformation(
            "[log-to-eventhub:{LoggerId}] {Message} {PartitionId} {PartitionKey}",
            _loggerId, message, _partitionId, partitionKey);
        if (_partitionId is not null || partitionKey is not null)
        {
            Activity.Current?.SetTag("apim_local.eventhub.partition_id", _partitionId);
            Activity.Current?.SetTag("apim_local.eventhub.partition_key", partitionKey);
        }
        Activity.Current?.SetTag("apim_local.eventhub.logger_id", _loggerId);
        if (context.CurrentStep is { } step) step.Note = $"[{_loggerId}] {(message.Length > 200 ? message[..200] + "…" : message)}";
    }
}
