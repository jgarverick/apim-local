# apim-local for Aspire

Runs [apim-local](https://github.com/jgarverick/apim-local), a local Azure API Management gateway, in
an Aspire AppHost. The gateway runs your APIOps artifacts, points their backends at Aspire resources,
and sends its traces, metrics, and logs to the Aspire dashboard.

## Get started

The package needs an AppHost that targets .NET 10, on Aspire 13.6 or later. Add the package to your AppHost:

```bash
dotnet add package ApimLocal.Aspire.Hosting
```

Then add the gateway, point it at your artifacts, and wire it to your services:

```csharp
var catalog = builder.AddDotnetProject("catalog", "../Catalog/Catalog.csproj");
var key = builder.AddParameter("apim-key", secret: true);

var apim = builder.AddApimLocal("apim")
    .WithArtifacts("../apiops/artifacts")
    .WithBackend("catalog-backend", catalog)
    .WithSubscription("local-dev", key, scope: "all");

builder.AddDotnetProject("web", "../Web/Web.csproj")
    .WithReference(apim, subscription: "local-dev")
    .WaitFor(apim);
```

`web` calls `http://apim/catalog/items` through service discovery, with the key from
`builder.Configuration["APIM:SUBSCRIPTION_KEY"]` in the `Ocp-Apim-Subscription-Key` header.

## Run modes

| Method | Runs |
| --- | --- |
| `AddApimLocal` | The `ghcr.io/jgarverick/apim-local` image, at this package's version |
| `AddApimLocalTool` | The `apim-local` .NET tool, for machines without a container runtime |
| `AddApimLocalProject` | A local `ApimLocal.Gateway.csproj`, for working on apim-local itself |

## Configure the gateway

| Method | Does |
| --- | --- |
| `WithArtifacts(path)` | Runs this APIOps artifacts folder, and reloads when its files change |
| `WithSettingsFile(path)` | Layers an `apim-local.yaml` over the artifacts |
| `WithOverrides(path)` | Applies an APIOps publisher override file |
| `WithBackend(name, resource)` | Points a named APIM backend at an Aspire resource |
| `WithApiServiceUrl(api, resource)` | Points an API's service URL at an Aspire resource |
| `WithNamedValue(name, value)` | Sets a named value, from a string or a secret parameter |
| `WithSubscription(name, key, scope)` | Adds a subscription with its key |
| `WithHostPort(port)` | Fixes the host port |

Values from the AppHost win over `apim-local.yaml`, entry by entry, so a team can keep its file and
override only what Aspire runs.

## In the dashboard

- **Telemetry:** a span for each policy section and statement, under the same trace as the request
  and the backend call, plus request, policy, and reload metrics.
- **Health:** unhealthy until the configuration loads, and degraded while a reload fails.
- **URLs:** the gateway, and its control surface.
- **Commands:** **Reload configuration**, **Reset rate limits**, **Mint dev token**, **Show effective
  policy**, and **Toggle policy**. The Aspire CLI and its MCP tools can run them too.

## Debug from VS Code

With the [APIM Local extension](https://marketplace.visualstudio.com/items?itemName=jgarverick.apim-local),
select **Attach to Aspire** while the AppHost runs, then set breakpoints in your `policy.xml` files and
run **APIM Local: Debug Gateway**.

## Validate before you deploy

The package adds an `apim-local-validate` step that `aspire deploy` runs first, and that you can run on
its own with `aspire do apim-local-validate`. It compiles every policy expression and fails with each
error's file and line. The gateway itself is never deployed: APIOps deploys API Management from the
same artifacts.

For more, see the [Aspire guide](https://github.com/jgarverick/apim-local/blob/main/docs/aspire.md).
