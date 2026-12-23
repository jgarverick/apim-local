# Run apim-local in Aspire

The `ApimLocal.Aspire.Hosting` package adds the apim-local gateway to an Aspire AppHost. The gateway
runs your APIOps artifacts, its backends point at the services Aspire runs, and its traces, metrics,
and logs show in the Aspire dashboard next to theirs.

The package works with AppHosts that target .NET 10, on Aspire 13.6 and later, including Aspire 17, in C# and TypeScript.

## Add the gateway

1. Add the package to your AppHost:

   ```bash
   dotnet add package ApimLocal.Aspire.Hosting
   ```

1. Add the gateway, point it at your artifacts, and wire its backends and subscriptions to Aspire
   resources:

   ```csharp
   var catalog = builder.AddDotnetProject("catalog", "../Catalog/Catalog.csproj");
   var key = builder.AddParameter("apim-key", secret: true);

   var apim = builder.AddApimLocal("apim")
       .WithArtifacts("../apiops/artifacts")
       .WithBackend("catalog-backend", catalog)
       .WithSubscription("local-dev", key, scope: "all");
   ```

1. Let the services that call API Management reference the gateway:

   ```csharp
   builder.AddDotnetProject("storefront", "../Storefront/Storefront.csproj")
       .WithReference(apim, subscription: "local-dev")
       .WaitFor(apim);
   ```

   The Storefront calls `http://apim/catalog/items` through service discovery, and reads the key from
   `builder.Configuration["APIM:SUBSCRIPTION_KEY"]`.

Paths are relative to the AppHost's folder. For a complete example, see
[`samples/aspire-apim-local`](../samples/aspire-apim-local).

## Choose how the gateway runs

| Method | Runs | Use it when |
| --- | --- | --- |
| `AddApimLocal(name)` | The `ghcr.io/jgarverick/apim-local` image, tagged with the package's version | You have Docker or Podman. This is the default. |
| `AddApimLocalTool(name)` | The `apim-local` .NET tool | You have no container runtime, or you want the fastest debugger attach. Install the tool first with `dotnet tool install --global apim-local`. |
| `AddApimLocalProject(name, path)` | A local `ApimLocal.Gateway.csproj`, with `dotnet run` | You're working on apim-local itself. |

All three take an optional `port`. By default, Aspire picks a free one.

In the container, the artifacts folder is mounted at the same path it has on your machine, so
diagnostics and breakpoints name the files you edit. On Windows, whose paths don't exist in a Linux
container, it's mounted under `/apim` instead, so `C:\src\apiops\artifacts` becomes
`/apim/c/src/apiops/artifacts`.

## Configure the gateway

| Method | Does |
| --- | --- |
| `WithArtifacts(path)` | Runs this APIOps artifacts folder, and reloads when its files change |
| `WithSettingsFile(path)` | Layers an `apim-local.yaml` over the artifacts |
| `WithOverrides(path)` | Applies an APIOps publisher override file, such as `configuration.dev.yaml` |
| `WithBackend(name, resource, endpointName?)` | Points a named APIM backend at an Aspire resource. By default, it uses the resource's `http` endpoint, then its `https` endpoint. |
| `WithApiServiceUrl(api, resource, endpointName?)` | Points an API's service URL at an Aspire resource |
| `WithNamedValue(name, value)` | Sets a named value, from a string or a parameter. Use a secret parameter for secrets. |
| `WithSubscription(name, key, scope?)` | Adds a subscription with its key. The scope is `all`, `apis/<api>`, or `products/<product>`. Without one, a subscription with the same name in the artifacts keeps its scope. |
| `WithHostPort(port)` | Fixes the host port |

The AppHost passes these to the gateway as `ApimLocal__*` environment variables, which the gateway
layers over `apim-local.yaml` entry by entry. A team can keep its settings file and override only what
Aspire runs. For the variables, see
[Settings from environment variables](configuration.md#settings-from-environment-variables).

Secret parameters reach the gateway only through its environment. The AppHost never writes them to a
file. The one key it does write is the management key it generates, so that
[VS Code can attach](#attach-and-debug-from-vs-code).

## In the dashboard

The gateway appears as one resource:

- **URLs:** **Gateway**, and **Control surface**, which opens the gateway's
  [control surface](control-surface.md) already signed in.
- **Health:** the gateway is unhealthy until its configuration loads, and degraded while the last
  reload failed. Resources that `WaitFor(apim)` start once it's healthy.
- **Traces:** a span for the request, for each policy section, and for each policy statement, under
  the same trace as the services on either side. For the details, see [Telemetry](telemetry.md).
- **Metrics and logs:** request, policy, and reload metrics, `emit-metric` counters, and the gateway's
  logs, including `log-to-eventhub` records.
- **Commands:** the commands in the following table. They're available while the gateway is healthy or
  degraded.

| Command | Asks for | Returns |
| --- | --- | --- |
| **Reload configuration** | Nothing | Success, or the first load error with its file and line |
| **Reset rate limits** | Nothing | The number of counters reset |
| **Mint dev token** | A subject and roles | A JWT that expires in an hour. The gateway needs a base64 `jwt-signing-key` named value, from `apim-local.yaml` or `WithNamedValue`. |
| **Show effective policy** | An operation, and optionally a product | The operation's policy, with every scope and fragment merged |
| **Toggle policy** | A policy statement, and on or off | The statements that are off. The change lasts until the gateway restarts. |

The AppHost generates a management key for each run, passes it to the gateway, and sends it with the
commands. The dashboard shows it in the resource's environment, and the **Control surface** link uses it.

Because the commands are ordinary Aspire resource commands, the Aspire CLI and its MCP tools can run
them too. Pass a command's input as options:

```bash
aspire resource apim apim-local-reload
aspire resource apim apim-local-mint-token --subject casey --roles reader,writer
aspire resource apim apim-local-effective-policy --operation catalog/get-item
aspire resource apim apim-local-toggle-policy --policy rate-limit-by-key --state off
```

## Attach and debug from VS Code

The [APIM Local extension](vscode-extension.md) finds the gateway that Aspire started, with no
settings:

1.  In VS Code, open the folder that contains both the AppHost and the artifacts.
1.  Start the AppHost. The extension's status bar item changes to **Attach to Aspire**.
1.  Select the item, and then select **Attach to Aspire**. Every view, CodeLens, and command works as it
    does for a gateway that the extension starts.
1.  To debug, run **APIM Local: Debug Gateway**, and set breakpoints in your `policy.xml` files. This works
    for the container, the tool, and a project.

Aspire owns the gateway, so **Stop Gateway** in VS Code only disconnects. When the AppHost stops or
restarts the gateway, the extension disconnects and offers the new one.

The extension finds the gateway through `.apim-local/aspire.json`, which the package writes next to the
artifacts folder while the gateway runs and deletes when it stops. The file holds the gateway's URL,
its management key, and its process or container ID. Only your user can read it on macOS and Linux, and
the package adds a `.gitignore` to the folder so the key stays out of git.

In container mode, the generated `.g.cs` files stay in the container, so **Open Generated Code** isn't
available. Debugging a container needs Docker; with Podman, use `AddApimLocalTool` to debug.

## Validate before you deploy

The package adds an `apim-local-validate` step to the AppHost's pipeline. It runs
[`apim-local validate`](reference.md#validate-without-running) on each gateway's artifacts, the same
way the gateway runs: the image, the tool, or the project. It compiles every policy expression and
fails with each error's file and line.

`aspire deploy` runs it first, and you can run it on its own:

```bash
aspire do apim-local-validate
```

Aspire still marks the pipeline API as experimental (`ASPIREPIPELINES001`). If a later Aspire
release changes it, the package drops the step instead of failing, and the gateway still runs.

The gateway itself is never published or deployed: `aspire publish` and `aspire deploy` leave it out.
APIOps deploys API Management from the same artifacts.

## TypeScript AppHosts

The package's methods carry `[AspireExport]`, so the Aspire CLI generates the same API for TypeScript
AppHosts. Add the package to `aspire.config.json`, then run `aspire restore`:

```typescript
const catalog = await builder.addDotnetProject('catalog', '../Catalog/Catalog.csproj');
const key = await builder.addParameter('apim-key', { secret: true });

const apim = await builder.addApimLocal('apim');
await apim.withArtifacts('../apiops/artifacts');
await apim.withBackend('catalog-backend', catalog);
await apim.withSubscription('local-dev', key, { scope: 'all' });

const storefront = await builder.addDotnetProject('storefront', '../Storefront/Storefront.csproj');
await storefront.withApimLocalReference(apim, 'local-dev');
```

In TypeScript, the reference method is `withApimLocalReference`, and a named value from a parameter
is `withNamedValueParameter`. For the complete AppHost, see
[`samples/aspire-apim-local/AppHost.TypeScript`](../samples/aspire-apim-local/AppHost.TypeScript).
