# Telemetry

The gateway sends OpenTelemetry traces, metrics, and logs over OTLP, so you can follow a request
through its policies and on to the backend in Jaeger, the Aspire dashboard, or any other OTLP
collector.

## Turn it on

Telemetry is off until you set `OTEL_EXPORTER_OTLP_ENDPOINT`. Without it, the gateway registers no
exporter and runs as before. The standard OpenTelemetry variables configure the rest:

| Variable | Default | Description |
| --- | --- | --- |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Not set | The collector's OTLP endpoint, such as `http://localhost:4317`. |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` | `grpc` or `http/protobuf`. |
| `OTEL_EXPORTER_OTLP_HEADERS` | Not set | Headers for the collector, such as an API key. |
| `OTEL_SERVICE_NAME` | `apim-local` | The service name on every signal. |

For example, to send everything to a local Jaeger:

```bash
docker run -d --name jaeger -p 16686:16686 -p 4317:4317 jaegertracing/jaeger
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 apim-local --artifacts apimartifacts
```

Then open `http://localhost:16686` and select the `apim-local` service.

## Traces

Each request through the APIM pipeline has this span tree:

- The ASP.NET Core server span, tagged with `apim_local.api.id`, `apim_local.operation.id`, and,
  when they apply, `apim_local.product.id` and `apim_local.subscription.id`.
  - A span for each section that runs: `inbound`, `backend`, `outbound`, and `on-error`.
    - A span for each policy statement, named after the policy, such as `set-header`, and tagged
      with `apim_local.policy.name`, `apim_local.policy.section`, and `apim_local.policy.source`,
      the file and line it came from. Statements inside `choose` are children of the `choose`
      span.
      - For `forward-request` and `send-request`, the outgoing HTTP client span.

A statement that throws, including a policy expression, sets its span's status to error, adds an
`exception` event with the exception's type, and tags the span with `apim_local.error.reason`.
Exception messages and stack traces are omitted because they can contain credentials. Its section's
span also gets the error status with the safe reason.

The gateway passes `traceparent` to the backend and to `send-request` targets, so their spans join
the same trace. Requests to `/_local` endpoints, such as the control surface's polling, don't
create spans. Configuration loads create an `apim-local reload` span.

The gateway never records subscription keys, header values, or bodies in span attributes. Query
strings, URL credentials, and fragments in emitted URL attributes are removed. YARP forwarder and
ASP.NET Core hosting request logs are suppressed because they can contain raw request URLs or
exceptions; the gateway logs a sanitized forwarding failure instead.
HTTP framework spans with exception events are not exported: .NET can attach raw exception
messages and stack traces even when exception recording is disabled. The gateway's section and
statement error spans remain available.

## Metrics

The `ApimLocal.Gateway` meter records:

| Metric | Type | Description |
| --- | --- | --- |
| `apim_local.requests` | Counter | Requests through the APIM pipeline, tagged with API, operation, status code, and error reason. |
| `apim_local.request.duration` | Histogram, seconds | Time from receiving a request to writing its response. |
| `apim_local.policy.duration` | Histogram, seconds | Time each policy statement takes, tagged with the policy and section. |
| `apim_local.policy.errors` | Counter | Statements that threw, tagged with the policy, section, and error reason. |
| `apim_local.config.reloads` | Counter | Configuration loads, tagged with whether they succeeded. |

The `emit-metric` policy adds a counter of its own to the same meter. The gateway also exports the
standard ASP.NET Core, `HttpClient`, and .NET runtime metrics.

## Logs

The gateway's console logs also go to the collector, with the trace and span IDs of the request that
wrote them. The `log-to-eventhub` policy writes to the `ApimLocal.Gateway.EventHub` category, so
you can filter its records on their own.
