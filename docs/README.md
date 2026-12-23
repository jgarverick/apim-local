# apim-local documentation

| Page | What's in it |
| --- | --- |
| [Get started](getting-started.md) | Run the sample, run against your APIOps repository, install the .NET tool or the container image, and try the sample API |
| [Configure the gateway](configuration.md) | What the gateway reads from your artifacts, how values are layered, `apim-local.yaml`, and the local OAuth emulator |
| [Policies](policies.md) | Supported policy statements, policy expressions, adding a statement, and known differences from APIM |
| [Debug policy expressions](debugging.md) | Breakpoints in policy XML and generated code, hot reload, and debugging from VS Code |
| [Run apim-local in Aspire](aspire.md) | The `ApimLocal.Aspire.Hosting` package: run modes, backends and subscriptions, the dashboard, TypeScript AppHosts, validation before deploying, and running a service modeled with Microsoft's API Management integration |
| [Telemetry](telemetry.md) | OpenTelemetry traces, metrics, and logs over OTLP, the spans for each policy, and the metrics the gateway records |
| [Control surface](control-surface.md) | The gateway's built-in web page for requests, traces, effective policies, and run-time controls |
| [VS Code extension](vscode-extension.md) | The APIM Local extension: modes, views, authoring, sending requests, debugging, settings, and commands |
| [Reference](reference.md) | Local endpoints, settings, command-line options, the ready line, and the management key |
| [How it works](architecture.md) | The request pipeline, policy merging, expression compilation, forwarding, and hot reload |
| [Release apim-local](releasing.md) | Cutting a release, and the one-time publishing setup |
| [Ideas for next steps](roadmap.md) | Ideas that aren't planned yet |
| [Aspire integration spec](specs/aspire-integration.md) | The plan for running apim-local as API Management in Aspire, tracked in [#43](https://github.com/jgarverick/apim-local/issues/43) |

To build, test, or change apim-local, see [Contributing](../CONTRIBUTING.md).
