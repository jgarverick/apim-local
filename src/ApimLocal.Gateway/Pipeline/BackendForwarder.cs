using System.Diagnostics;
using System.Net;
using ApimLocal.Configuration;
using ApimLocal.Context;
using ApimLocal.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Forwarder;

namespace ApimLocal.Pipeline;

/// <summary>
/// Sends the request to the backend with YARP's <see cref="IHttpForwarder"/> (direct forwarding).
/// YARP handles connection pooling, HTTP versions, streaming, and error classification; the
/// <see cref="ContextTransformer"/> builds the outgoing request from <see cref="GatewayContext"/>
/// and captures the backend response back into it, so outbound policies can change it before
/// anything is written to the client.
/// </summary>
public sealed class BackendForwarder : IDisposable
{
    private readonly IHttpForwarder _forwarder;
    private readonly HttpMessageInvoker _client;
    private readonly ILogger<BackendForwarder> _logger;

    public BackendForwarder(IHttpForwarder forwarder, IOptions<GatewayOptions> options, ILogger<BackendForwarder> logger)
    {
        _forwarder = forwarder;
        _logger = logger;

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            ActivityHeadersPropagator = new ReverseProxyPropagator(DistributedContextPropagator.Current),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        if (options.Value.AllowUntrustedBackendCertificates)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        _client = new HttpMessageInvoker(handler);
    }

    public async Task ForwardAsync(GatewayContext context, TimeSpan timeout)
    {
        var backendUri = context.BuildBackendUri();
        var exchange = new BackendExchange();
        context.Record.Backend.Add(exchange);
        var started = context.Elapsed;
        var transformer = new ContextTransformer(context, backendUri, exchange);
        var requestConfig = new ForwarderRequestConfig
        {
            ActivityTimeout = timeout,
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };

        // YARP skips forwarding if the response already looks set (for example after a failed attempt in a retry loop).
        if (!context.HttpContext.Response.HasStarted) context.HttpContext.Response.StatusCode = StatusCodes.Status200OK;

        // YARP 2.3+ doesn't let a transformer replace the outgoing HttpContent, so the body that policies
        // produced goes in through HttpContext.Request. A fresh stream per call also lets retries resend it.
        var body = context.Request.Body.Raw;
        var http = context.HttpContext;
        http.Request.Body = new MemoryStream(body, writable: false);
        http.Request.ContentLength = body.Length;
        http.Request.Headers.Remove("Transfer-Encoding");
        http.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(body.Length > 0));

        var logMethod = context.Request.Method.Replace("\r", string.Empty).Replace("\n", string.Empty);
        var logUri = GatewayTelemetry.SafeUrl(backendUri.ToString()).Replace("\r", string.Empty).Replace("\n", string.Empty);
        _logger.LogDebug("Forwarding {Method} {Uri}", logMethod, logUri);
        var error = await _forwarder.SendAsync(context.HttpContext, backendUri.GetLeftPart(UriPartial.Authority), _client, requestConfig, transformer);
        exchange.DurationMs = Math.Round((context.Elapsed - started).TotalMilliseconds, 2);

        if (error != ForwarderError.None)
        {
            var exception = context.HttpContext.Features.Get<IForwarderErrorFeature>()?.Exception;
            exchange.Error = $"{error}: {exception?.Message}";
            var (reason, status) = error switch
            {
                ForwarderError.RequestTimedOut => ("Timeout", 504),
                ForwarderError.RequestCanceled => ("ClientConnectionFailure", 499),
                _ => ("BackendConnectionFailure", 502),
            };
            throw new PolicyErrorException("forward-request", reason,
                $"Error forwarding to {backendUri}: {error}. {exception?.Message}".Trim(), status, inner: exception);
        }
    }

    public void Dispose() => _client.Dispose();

    /// <summary>Tells YARP whether to send a body, which can differ from the client request after set-body or set-method.</summary>
    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    private sealed class ContextTransformer : HttpTransformer
    {
        private static readonly HashSet<string> SkippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Content-Length", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade",
            "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        };

        private readonly GatewayContext _context;
        private readonly Uri _backendUri;
        private readonly BackendExchange _exchange;

        public ContextTransformer(GatewayContext context, Uri backendUri, BackendExchange exchange)
        {
            _context = context;
            _backendUri = backendUri;
            _exchange = exchange;
        }

        public override ValueTask TransformRequestAsync(HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
        {
            // The outgoing request is built entirely from the policy context, not the raw HttpContext.
            proxyRequest.Method = new HttpMethod(_context.Request.Method);
            proxyRequest.RequestUri = _backendUri;
            proxyRequest.Headers.Host = null;

            // YARP creates proxyRequest.Content from HttpContext.Request.Body, which ForwardAsync set to the policy body.
            var body = _context.Request.Body.Raw;

            foreach (var (name, values) in _context.Request.Headers)
            {
                if (SkippedRequestHeaders.Contains(name)) continue;
                if (!proxyRequest.Headers.TryAddWithoutValidation(name, values))
                    proxyRequest.Content?.Headers.TryAddWithoutValidation(name, values);
            }

            // Credentials defined on the backend selected with set-backend-service backend-id.
            if (_context.SelectedBackend is { } backend)
            {
                foreach (var (name, values) in backend.Headers)
                {
                    proxyRequest.Headers.Remove(name);
                    proxyRequest.Headers.TryAddWithoutValidation(name, values);
                }
                if (backend.Query.Count > 0)
                {
                    var query = string.Join("&", backend.Query.SelectMany(q => q.Value.Select(v => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(v)}")));
                    var builder = new UriBuilder(_backendUri);
                    builder.Query = string.IsNullOrEmpty(builder.Query) ? query : builder.Query.TrimStart('?') + "&" + query;
                    proxyRequest.RequestUri = builder.Uri;
                }
            }

            proxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", _context.Request.IpAddress);

            var sent = proxyRequest.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, h.Value.ToArray()))
                .Concat(proxyRequest.Content?.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, h.Value.ToArray())) ?? Enumerable.Empty<KeyValuePair<string, string[]>>());
            _exchange.Request = HttpSnapshot.Create(sent, body, proxyRequest.Method.Method, proxyRequest.RequestUri!.ToString());
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<bool> TransformResponseAsync(HttpContext httpContext, HttpResponseMessage? proxyResponse, CancellationToken cancellationToken)
        {
            if (proxyResponse is null) return false;

            var response = new GatewayResponse
            {
                StatusCode = (int)proxyResponse.StatusCode,
                StatusReason = proxyResponse.ReasonPhrase,
            };
            foreach (var (name, values) in proxyResponse.Headers) response.Headers.Append(name, values.ToArray());
            foreach (var (name, values) in proxyResponse.Content.Headers) response.Headers.Append(name, values.ToArray());
            response.Headers.Remove("Transfer-Encoding");

            response.Body.Replace(await proxyResponse.Content.ReadAsByteArrayAsync(cancellationToken));
            _context.Response = response;
            _exchange.Response = HttpSnapshot.Create(response.Headers, response.Body.Raw, status: response.StatusCode);

            // Returning false tells YARP not to copy the body; the pipeline writes the response after outbound policies run.
            return false;
        }
    }
}
