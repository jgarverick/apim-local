using System.Text;
using System.Threading.Channels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace ApimLocal.Diagnostics;

/// <summary>One executed (or skipped) policy statement.</summary>
public sealed class TraceStep
{
    public int Index { get; set; }
    public int Depth { get; set; }
    public string Section { get; set; } = string.Empty;
    public string Policy { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public double StartMs { get; set; }
    public double DurationMs { get; set; }

    /// <summary><c>ok</c>, <c>error</c>, <c>skipped</c> (not emulated), or <c>disabled</c> (turned off at run time).</summary>
    public string Status { get; set; } = "ok";

    public string? Note { get; set; }
}

/// <summary>Headers and body of a request or response at one stage of the pipeline.</summary>
public sealed class HttpSnapshot
{
    public const int MaxBody = 64 * 1024;

    public string? Method { get; set; }
    public string? Url { get; set; }
    public int? Status { get; set; }
    /// <summary>Header name and value pairs, serialized as two-element arrays.</summary>
    public List<string[]> Headers { get; set; } = new();
    public string? Body { get; set; }
    public int BodySize { get; set; }
    public bool BodyTruncated { get; set; }
    public bool BodyBinary { get; set; }

    public static HttpSnapshot Create(IEnumerable<KeyValuePair<string, string[]>> headers, byte[] body, string? method = null, string? url = null, int? status = null)
    {
        var snapshot = new HttpSnapshot { Method = method, Url = url, Status = status, BodySize = body.Length };
        foreach (var (name, values) in headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            snapshot.Headers.Add(new[] { name, string.Join(", ", values) });

        if (body.Length == 0) return snapshot;
        var slice = body.Length > MaxBody ? body[..MaxBody] : body;
        if (slice.Take(2048).Any(b => b == 0))
        {
            snapshot.BodyBinary = true;
            return snapshot;
        }
        snapshot.Body = Encoding.UTF8.GetString(slice);
        snapshot.BodyTruncated = body.Length > MaxBody;
        return snapshot;
    }
}

/// <summary>One forward-request call: what YARP sent and what came back.</summary>
public sealed class BackendExchange
{
    public HttpSnapshot? Request { get; set; }
    public HttpSnapshot? Response { get; set; }
    public double DurationMs { get; set; }
    public string? Error { get; set; }
}

/// <summary>Everything recorded about one request.</summary>
public sealed class RequestRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string Method { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? Query { get; set; }
    public string? ApiId { get; set; }
    public string? OperationId { get; set; }
    public string? ProductId { get; set; }
    public string? Subscription { get; set; }
    public int Status { get; set; }
    public double ElapsedMs { get; set; }

    /// <summary>Why the request didn't reach the policy pipeline, if it didn't (no route, bad key).</summary>
    public string? Outcome { get; set; }

    public JObject? Error { get; set; }
    public List<TraceStep> Steps { get; set; } = new();
    public HttpSnapshot? ClientRequest { get; set; }
    public List<BackendExchange> Backend { get; set; } = new();
    public HttpSnapshot? ClientResponse { get; set; }

    public JObject Summary() => new()
    {
        ["id"] = Id,
        ["timestamp"] = Timestamp,
        ["method"] = Method,
        ["path"] = Path,
        ["query"] = Query,
        ["apiId"] = ApiId,
        ["operationId"] = OperationId,
        ["productId"] = ProductId,
        ["subscription"] = Subscription,
        ["status"] = Status,
        ["elapsedMs"] = Math.Round(ElapsedMs, 1),
        ["outcome"] = Outcome,
        ["errorReason"] = Error?["reason"],
        ["policyCount"] = Steps.Count,
    };
}

/// <summary>Ring buffer of recent requests plus a broadcast channel for the live feed.</summary>
public sealed class RequestLog
{
    public static readonly JsonSerializer Json = JsonSerializer.Create(new JsonSerializerSettings
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Include,
    });

    private readonly LinkedList<RequestRecord> _records = new();
    private readonly Dictionary<string, LinkedListNode<RequestRecord>> _index = new();
    private readonly List<Channel<(string Event, string Data)>> _subscribers = new();
    private readonly object _lock = new();

    public int Capacity { get; } = 500;

    public void Add(RequestRecord record)
    {
        lock (_lock)
        {
            _index[record.Id] = _records.AddFirst(record);
            while (_records.Count > Capacity)
            {
                _index.Remove(_records.Last!.Value.Id);
                _records.RemoveLast();
            }
        }
        Publish("request", record.Summary().ToString(Formatting.None));
    }

    public RequestRecord? Get(string id)
    {
        lock (_lock) return _index.TryGetValue(id, out var node) ? node.Value : null;
    }

    public IReadOnlyList<RequestRecord> List(int limit)
    {
        lock (_lock) return _records.Take(limit).ToList();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _records.Clear();
            _index.Clear();
        }
        Publish("cleared", "{}");
    }

    public void Publish(string evt, string data)
    {
        lock (_subscribers)
        {
            foreach (var channel in _subscribers) channel.Writer.TryWrite((evt, data));
        }
    }

    public ChannelReader<(string Event, string Data)> Subscribe(CancellationToken cancellation)
    {
        var channel = Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_subscribers) _subscribers.Add(channel);
        cancellation.Register(() =>
        {
            lock (_subscribers) _subscribers.Remove(channel);
            channel.Writer.TryComplete();
        });
        return channel.Reader;
    }
}

/// <summary>Policies turned off from the control surface. Applies on top of disabledPolicies in apim-local.yaml.</summary>
public sealed class RuntimeToggles
{
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);

    public bool IsDisabled(string policy)
    {
        lock (_disabled) return _disabled.Contains(policy);
    }

    public IReadOnlyList<string> Disabled
    {
        get { lock (_disabled) return _disabled.Order().ToList(); }
    }

    public void Set(IEnumerable<string> policies)
    {
        lock (_disabled)
        {
            _disabled.Clear();
            foreach (var p in policies) _disabled.Add(p);
        }
    }

    public void SetDisabled(string policy, bool disabled)
    {
        lock (_disabled)
        {
            if (disabled) _disabled.Add(policy);
            else _disabled.Remove(policy);
        }
    }
}
