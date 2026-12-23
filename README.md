# APIM local gateway

A local development gateway that runs Azure API Management policies straight from an
[APIOps](https://github.com/Azure/apiops) artifacts folder, without an Azure instance. It's built
on [YARP](https://github.com/microsoft/reverse-proxy) direct forwarding and compiles APIM policy
expressions with Roslyn, so `@(...)` and `@{...}` blocks run as real C#.

Use it to iterate on policies in seconds, with the same artifacts your APIOps pipeline publishes,
instead of deploying to a Developer-tier instance for every change. It isn't a replacement for
APIM, and it doesn't emulate the management plane or the developer portal.

![The control surface's Requests view, with a request's policy trace and stages](docs/images/control-surface-requests-dark.png)

## Features

- **Your artifacts, as they are.** APIs, revisions, versions, operations, products, subscriptions,
  named values, backends, and policy fragments come straight from the APIOps layout, with a local
  settings file for keys and secrets.
- **Real policy expressions.** Every `@(...)` and `@{...}` compiles to C# with Roslyn, so a typo fails
  the reload with the file, line, and compiler error instead of failing a request.
- **Hot reload.** Saving an artifact or the settings file recompiles and swaps the configuration in
  place.
- **A trace for every request.** The built-in control surface shows each policy statement a request
  ran, with its source line and timing, and the request and response at every stage.
- **A debugger for policies.** Set a breakpoint on a line of policy XML and stop there, in VS Code or
  Visual Studio, with `context` and your variables in view.
- **A VS Code extension.** Run the gateway, browse what it loaded, write policies with highlighting,
  snippets, and CodeLens, send requests, and debug, without leaving the editor.
- **Aspire and OpenTelemetry.** Add the gateway to an Aspire AppHost with `ApimLocal.Aspire.Hosting`,
  wire its backends to your services, and follow a request through every policy in the dashboard. Any
  other OTLP collector works too.

## Quick start

To run the sample in this repository, you need the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```bash
cd src/ApimLocal.Gateway
dotnet run
```

Then mint a dev token, send a request through the gateway, and open the control surface at
`http://localhost:8080/_local/ui` to see the request's policy trace:

```bash
TOKEN=$(curl -s "http://localhost:8080/_local/token?sub=josh" | jq -r .access_token)
curl -i http://localhost:8080/shop/orders/42 \
  -H "Ocp-Apim-Subscription-Key: local-dev-key" \
  -H "Authorization: Bearer $TOKEN"
```

To run it against your own artifacts, install it as a .NET tool, or use the container image:

```bash
dotnet tool install --global apim-local
apim-local --artifacts /path/to/your-repo/artifacts --settings /path/to/your-repo/apim-local.yaml
```

```bash
docker run --rm -p 8080:8080 \
  -v /path/to/your-repo/artifacts:/config:ro \
  -v /path/to/your-repo/apim-local.yaml:/settings/apim-local.yaml:ro \
  -e Gateway__LocalSettingsPath=/settings/apim-local.yaml \
  ghcr.io/jgarverick/apim-local:latest
```

For the settings file and the rest of the setup, see [Get started](docs/getting-started.md).

## VS Code extension

[APIM Local](https://marketplace.visualstudio.com/items?itemName=jgarverick.apim-local) runs the
gateway from VS Code and puts its views, traces, and debugger next to your policies. For details, see
[the extension's guide](docs/vscode-extension.md).

![Setting a breakpoint in a policy file, attaching the debugger, and stopping on the expression](docs/images/vscode-demo-debugging.gif)

## Documentation

| Page | What's in it |
| --- | --- |
| [Get started](docs/getting-started.md) | Run the sample, run against your APIOps repository, install the tool or the image, and try the sample API |
| [Configure the gateway](docs/configuration.md) | What the gateway reads, how values are layered, `apim-local.yaml`, and the local OAuth emulator |
| [Policies](docs/policies.md) | Supported policy statements, policy expressions, adding a statement, and known differences from APIM |
| [Debug policy expressions](docs/debugging.md) | Breakpoints in policy XML and generated code, hot reload, and debugging from VS Code |
| [Run apim-local in Aspire](docs/aspire.md) | The `ApimLocal.Aspire.Hosting` package: run modes, backends and subscriptions, the dashboard, validation before deploying, and running a service modeled with Microsoft's API Management integration |
| [Telemetry](docs/telemetry.md) | OpenTelemetry traces, metrics, and logs, and the spans for each policy |
| [Control surface](docs/control-surface.md) | The built-in page for requests, traces, effective policies, and run-time controls |
| [VS Code extension](docs/vscode-extension.md) | Modes, views, authoring, sending requests, debugging, settings, and commands |
| [Reference](docs/reference.md) | Local endpoints, settings, command-line options, the ready line, and the management key |
| [How it works](docs/architecture.md) | The request pipeline, policy merging, expression compilation, forwarding, and hot reload |
| [Release apim-local](docs/releasing.md) | Cutting a release, and the one-time publishing setup |

## Contributing

To build and test apim-local, or to send a change, see [Contributing](CONTRIBUTING.md).

## License

[MIT](LICENSE)
