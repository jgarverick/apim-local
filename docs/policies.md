# Policies

Which APIM policy statements the gateway runs, how it compiles policy expressions, how to add a
statement it doesn't support yet, and where it behaves differently from APIM.

## Supported policies

| Policy | Notes |
| --- | --- |
| `set-header`, `set-query-parameter` | All `exists-action` values. Acts on the request in inbound and backend, and on the response in outbound and on-error. |
| `set-body`, `find-and-replace` | Expressions and literals. Liquid templates aren't supported. |
| `set-status`, `set-method`, `set-variable` | Expression results keep their type in `context.Variables`. |
| `rewrite-uri` | Template parameters, query parameters, and `copy-unmatched-params`. |
| `set-backend-service` | `base-url`, or `backend-id` with backend credentials. |
| `choose`, `return-response`, `mock-response` | `mock-response` returns examples from the OpenAPI specification. `return-response` doesn't support `response-variable-name`. |
| `forward-request` | Through YARP, with `timeout`. |
| `send-request` | `new`/`copy`, URL, method, headers, body, timeout, response variable, and `ignore-error`. Client certificate, managed identity, proxy, and body templates aren't supported; redirects and cookies are disabled. HTTP certificates are validated. |
| `cache-lookup-value`, `cache-store-value`, `cache-remove-value` | Process-local value cache, up to 1,024 entries. `internal` and `prefer-external` use local memory; `external` is rejected. Stores are immediately visible locally, unlike APIM's asynchronous stores. |
| `validate-jwt` | Symmetric keys, RSA `n`/`e` keys, `openid-config`, audiences, issuers, and required claims. Encrypted tokens and `certificate-id` aren't supported. |
| `check-header`, `ip-filter` | All attributes. |
| `rate-limit`, `rate-limit-by-key` | In-memory fixed windows, including `increment-condition` and the header and variable attributes. |
| `cors` | Preflight and simple requests. |
| `trace` | Writes to the console log. |
| `emit-metric` | Adds `value` to a counter on the `ApimLocal.Gateway` meter, named after the metric, with each dimension and the namespace as tags. Dimensions without a value get APIM's defaults, such as `API ID` and `Operation ID`. For where metrics go, see [Telemetry](telemetry.md). |
| `log-to-eventhub` | Writes the message as a log record in the `ApimLocal.Gateway.EventHub` category, with the `logger-id`. Nothing is sent to Event Hubs. |
| `include-fragment` | Inlined at load time. |

These policies load but are skipped, with a warning at load time: response `cache-lookup` and `cache-store`,
the `llm-*` and `azure-openai-*` policies,
`authentication-managed-identity`, `limit-concurrency`, and `proxy`. Any other unknown policy is
also skipped with a warning, so existing artifacts still load.

Value-cache entries expire according to the policy's `duration`; they are not automatically
bounded by token expiry. When caching tokens, include the client, issuer, audience, scopes and
subject (or a hash of the subject token) in the cache key, and set the duration shorter than
the token's `expires_in` and any subject-token lifetime. Otherwise one caller could receive
another caller's token or an expired token. The cache is per process, not distributed, and
successful configuration reloads start a fresh cache namespace; failed reloads preserve it.
Cached values are held in memory and aren't exposed by a cache-inspection endpoint.

## Policy expressions

Expressions see a `context` object with the same shape as APIM's, including `Request`,
`Response`, `Variables`, `Api`, `Operation`, `Product`, `Subscription`, `User`, `LastError`,
`RequestId`, and `Elapsed`. These helpers work as they do in APIM:

-   `Headers.GetValueOrDefault(name, default)` returns comma-joined values.
-   `Variables.GetValueOrDefault<T>(name, default)`.
-   `Body.As<T>(preserveContent)` for `string`, `JObject`, `JArray`, `JToken`, `XElement`,
    `XDocument`, and `byte[]`.
-   `AsJwt()` and `TryParseJwt()` on strings, returning a `Jwt` object.

APIM accepts raw `<`, `&&`, and nested double quotes inside expressions, which isn't valid XML.
The gateway escapes expression bodies before it parses each document, so extracted policies load
as they are.

> [!NOTE]
> Like APIM, `Body.As<T>()` without `preserveContent: true` consumes the body, so a later
> `forward-request` sends an empty body. The gateway keeps this behavior on purpose so you find
> the bug locally.

## Add a policy

1.  Create a class that derives from `Policy`. Parse attributes in the constructor with
    `PolicyParseContext`, which compiles expressions for you:

    ```csharp
    public sealed class SetCorrelationPolicy : Policy
    {
        private readonly PolicyValue _header;

        public SetCorrelationPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
            => _header = pc.Attribute(element, "header-name") ?? PolicyValue.Literal("x-correlation-id");

        public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
        {
            var name = await _header.EvaluateStringAsync(context);
            context.Request.Headers.Set(name!, context.RequestId.ToString());
        }
    }
    ```

1.  Register the element name in `PolicyFactory.Parse` in `Policies/Policy.cs`.

To fail a request the way APIM does, throw `PolicyErrorException` with a source, reason,
message, and status code. The pipeline sets `context.LastError` and runs `on-error`.

## Known differences from APIM

-   User/group membership is configured explicitly; the gateway doesn't emulate the developer
    portal or group-based product access. Its OAuth emulator supports only the local flows above.
-   `send-one-way-request`, `retry`, `wait`, `validate-content`, and the
    `authentication-*` policies aren't implemented yet.
-   Operations for SOAP and WADL APIs aren't read; every request uses the API-level policy.
-   Rate-limit counters are per process and reset when the gateway restarts.
-   Error responses follow APIM's format, but some status codes for backend failures may differ.
