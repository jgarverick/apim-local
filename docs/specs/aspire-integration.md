# apim-local for Aspire: integration spec

December 11, 2026 · Josh Garverick

## Summary

apim-local becomes the run mode for API Management in Aspire. A new hosting package adds the gateway to an AppHost in one line, wires Aspire resources in as its backends, and sends every request's policy steps to the Aspire dashboard as spans in the same trace as the backend call.

The package has two entry points:

- **`AddApimLocal`** runs your APIOps artifacts folder, for teams that keep APIM as code in APIOps.
- **`RunAsApimLocal`** runs the APIM instance you model with Microsoft's [Aspire.Hosting.Azure.ApiManagement](https://www.nuget.org/packages/Aspire.Hosting.Azure.ApiManagement) integration. That integration has no local mode today: it leaves APIM out of `aspire run` and provisions it only when you deploy. With `RunAsApimLocal`, the same model runs locally and still deploys to Azure unchanged.

The work splits into four milestones: gateway telemetry and configuration (A0), the hosting package (A1), the Azure APIM bridge (A2), and tooling (A3). A0 and A1 deliver most of the value and don't depend on Microsoft's preview package.

## Goals and non-goals

The integration succeeds when a developer adds one package and one line to an AppHost, presses F5, and sees requests flow through the gateway to their services, with each policy step visible in the dashboard.

**Goals**

- Run apim-local from an AppHost, as a container or as the .NET tool, with Aspire's usual endpoints, health checks, and `WaitFor` ordering.
- Wire Aspire resources in as backends, API service URLs, named values, and subscription keys, resolved for the gateway's network, with no hand-edited URLs.
- Send OpenTelemetry traces, metrics, and logs to the dashboard. A request's trace shows the gateway, each policy statement, and the backend call as one tree.
- Add dashboard commands for the gateway's run-time actions: reload, reset rate limits, and mint a dev token.
- Run a Microsoft-modeled `AzureApiManagementResource` locally with `RunAsApimLocal`, without changing how it deploys.
- Support C# and TypeScript AppHosts.
- Keep policy-expression debugging working when Aspire starts the gateway.

**Non-goals**

- Provisioning or deploying Azure API Management. Microsoft's integration and APIOps already do that.
- A client integration package. Services call the gateway with `HttpClient` and Aspire service discovery.
- Emulating the management plane, the developer portal, or Application Insights' own APIM diagnostics.
- Running apim-local in deployed environments. It stays a development tool.

## Background

Aspire already has every extension point this needs. apim-local lacks three things: telemetry, configuration from the environment, and a validation mode.

### Aspire today

| Area | What Aspire offers | Source |
| --- | --- | --- |
| Version | When this was written, Aspire 13.6 was the current release and Aspire 17 was in preview. Aspire 17.0 shipped on November 17, 2026; Microsoft's APIM integration is still a preview package on it. A1 builds against 13.6.5 and tests on 17.0.2. | [Aspire.Hosting.Azure](https://www.nuget.org/packages/Aspire.Hosting.Azure/), [InfoQ on 13.6](https://infoq.com/news/2026/10/dotnet-aspire-13-6-release) |
| API Management | `Aspire.Hosting.Azure.ApiManagement`, preview only (17.0.1-preview). It models APIs, operations, policies, fragments, backends, products, subscriptions, and named values. It has no `RunAsEmulator`: APIM is left out of `aspire run`, because a cloud APIM can't reach a backend on localhost. | [NuGet](https://www.nuget.org/packages/Aspire.Hosting.Azure.ApiManagement) |
| Azure conventions | Azure integrations share `AddAzure*`, `RunAs*`, `PublishAs*`, and `AsExisting` methods. `RunAs*` swaps in a local stand-in during `aspire run`, as Azurite does for Storage. | [Azure integrations](https://aspire.dev/integrations/cloud/azure/overview/) |
| Dashboard commands | `WithCommand` adds a command to a resource's menu. `WithHttpCommand` maps one to an HTTP endpoint. Since 13.3, a command can return data, which shows in the dashboard, the CLI, and MCP tools. | [Custom resource commands](https://aspire.dev/fundamentals/custom-resource-commands/), [HTTP commands](https://learn.microsoft.com/dotnet/aspire/fundamentals/http-commands), [13.3](https://devblogs.microsoft.com/aspire/whats-new-aspire-13-3) |
| Telemetry | `WithOtlpExporter()` sets `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_SERVICE_NAME`, `OTEL_RESOURCE_ATTRIBUTES`, and the dashboard's key as `x-otlp-api-key` in `OTEL_EXPORTER_OTLP_HEADERS`. Since 13.6, the dashboard keeps telemetry across runs. | [Telemetry](https://aspire.dev/fundamentals/telemetry/), [OtlpConfigurationExtensions](https://source.dot.net/Aspire.Hosting/OtlpConfigurationExtensions.cs.html), [security](https://aspire.dev/dashboard/security-considerations/) |
| TypeScript AppHosts | GA since 13.4. A C# integration reaches them by marking its resource types and methods `[AspireExport]`. | [Multi-language integrations](https://aspire.dev/extensibility/multi-language-integration-authoring/) |

### apim-local today

- **Delivery:** a .NET tool (`apim-local`) and a container image (`ghcr.io/jgarverick/apim-local`), both at the latest release version.
- **Configuration:** an APIOps artifacts folder, plus `apim-local.yaml` for subscription keys, named values, backend URLs, and API service URLs. The same values can also come from `ApimLocal__*` settings, such as environment variables.
- **Management:** a management API under `/_local/api` (reload, toggles, rate-limit reset, requests, events), protected by an optional key. Also `/_local/health` and the control surface at `/_local/ui`.
- **Telemetry:** traces, metrics, and logs over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, with a span per policy section and statement. Policy traces are also in the gateway's own request store and the `x-apim-local-trace` response header.
- **Policies:** the common statements, including `trace`, `send-request`, `emit-metric`, and `log-to-eventhub`.

## The hosting integration

Two packages ship from the apim-local repository, released from the same tag as the tool and the image:

| Package | Depends on | Holds |
| --- | --- | --- |
| `ApimLocal.Aspire.Hosting` | `Aspire.Hosting` 13.6 (stable) | `ApimLocalResource`, `AddApimLocal`, backend and value wiring, telemetry, health, and commands |
| `ApimLocal.Aspire.Hosting.AzureApiManagement` | the core package and `Aspire.Hosting.Azure.ApiManagement` (preview) | `RunAsApimLocal`, and the translation from Microsoft's model to APIOps artifacts |

The bridge is a separate package so that churn in Microsoft's preview never blocks the core package. NuGet reserves the `Aspire.Hosting.*` prefix for Microsoft, so the names start with `ApimLocal`.

```mermaid
flowchart LR
  apphost["AppHost<br/>AddApimLocal"] -->|starts, sets ApimLocal__* and OTEL_*| gw["apim-local gateway"]
  apphost -->|starts| svc["Backend services"]
  gw -->|forwards requests| svc
  gw -->|OTLP traces, metrics, logs| dash["Aspire dashboard"]
  dash -->|commands via management API| gw
  vscode["VS Code extension"] -->|.apim-local/aspire.json, debugger| gw
```

The AppHost starts the gateway and hands it everything it needs; the gateway sends telemetry to the dashboard, and the dashboard sends commands back through the management API.

### APIOps-first: `AddApimLocal`

```csharp
var catalog = builder.AddProject<Projects.Catalog>("catalog");

var apim = builder.AddApimLocal("apim")
    .WithArtifacts("../apiops/artifacts")
    .WithSettingsFile("../apiops/apim-local.yaml")   // optional
    .WithBackend("catalog-backend", catalog)
    .WithSubscription("local-dev", builder.AddParameter("apim-key", secret: true));

builder.AddProject<Projects.Web>("web")
    .WithReference(apim, subscription: "local-dev")
    .WaitFor(apim);
```

```typescript
const catalog = await builder.addProject("catalog", "../Catalog/Catalog.csproj");
const apim = await builder.addApimLocal("apim");
await apim.withArtifacts("../apiops/artifacts");
await apim.withBackend("catalog-backend", catalog);
```

### Model-first: `RunAsApimLocal`

```csharp
var apim = builder.AddAzureApiManagement("apim", new() { PublisherEmail = "api@contoso.com", PublisherName = "Contoso" })
    .RunAsApimLocal();

apim.AddApi("catalog-api", catalog, "catalog");
```

During `aspire run`, `RunAsApimLocal` adds an `ApimLocalResource` in place of the APIM that Microsoft's integration leaves out. At start, it writes the modeled APIs, policies, fragments, products, subscriptions, named values, and backends as an APIOps artifacts folder under the AppHost's `obj/apim-local/<name>`, and runs the gateway on it. In publish mode it does nothing, so `aspire deploy` provisions the real APIM exactly as before.

> **Changed in A2:** the lists that connect Microsoft's model, and its policies, are internal. The bridge reads the finished `Azure.Provisioning` resources through the public `ConfigureInfrastructure` callback instead, so it also gets generated policies and the AppHost's own infrastructure changes. `RunAsApimLocalTool` and `RunAsApimLocalProject` run the gateway without a container. A backend pool uses its preferred member, because the gateway has no load balancing or circuit breakers.

### Builder methods

| Method | Does |
| --- | --- |
| `WithArtifacts(path)` | Runs this APIOps artifacts folder, watched for changes |
| `WithSettingsFile(path)` / `WithOverrides(path)` | Layers `apim-local.yaml` and an APIOps override file; values from the AppHost win |
| `WithBackend(name, resource or endpoint)` | Points a named APIM backend at an Aspire resource's endpoint |
| `WithApiServiceUrl(api, resource or endpoint)` | Points an API's service URL at an Aspire resource |
| `WithNamedValue(name, parameter or string)` | Sets a named value, secret or not |
| `WithSubscription(name, key parameter, scope?)` | Adds a subscription key; scope `all`, `apis/<api>`, or `products/<product>` |
| `WithHostPort(port)` | Fixes the host port; by default Aspire picks one |
| `AddApimLocalTool(name)` / `AddApimLocalProject(name, path)` | Runs the .NET tool or a local gateway project instead of the container |
| `WithReference(apim, subscription?)` | On a consuming resource: adds the gateway's service discovery entry, and optionally its key as `APIM__SUBSCRIPTION_KEY` |

Every method carries `[AspireExport]`, so TypeScript AppHosts get the same API. TypeScript has no overloads, so two methods have their own names there: `withApimLocalReference` and `withNamedValueParameter`.

### How it runs

- **Container (default):** the `ghcr.io/jgarverick/apim-local` image at the package's version, with the artifacts folder bind-mounted at the same path it has on the host, so breakpoints bind without a source map.
- **Tool:** `AddApimLocalTool(name)` starts the `apim-local` .NET tool as an executable resource, for machines without Docker and for the fastest debugger attach.
- **Project:** `AddApimLocalProject(name, path)` runs `ApimLocal.Gateway.csproj`, for contributors to apim-local.

> **Changed in A1:** the tool and project modes are their own `Add*` methods rather than `RunAsTool()` and `RunAsGatewayProject(path)`. A container and an executable are different Aspire resource types, so switching after `AddApimLocal` would mean replacing the resource, and anything that already referenced it, such as a `WaitFor`, would point at the removed one. The `With*` methods work on all three.

In every mode, the AppHost generates a management key, passes it as `Gateway__ManagementKey`, and uses it for the dashboard commands.

## Backends and service discovery

The AppHost passes every wired value to the gateway as environment variables built from Aspire reference expressions, so Aspire resolves each URL for the gateway's network: `localhost` for the tool, the host gateway address for a container calling a service on the host, and the container name between containers.

### Into the gateway

Variable names use indexes, not the APIM names, because APIM names can contain characters such as `-` that some shells and runtimes reject in variable names:

| Builder call | Variables |
| --- | --- |
| `WithBackend("catalog-backend", catalog)` | `ApimLocal__Backends__0__Name=catalog-backend`, `ApimLocal__Backends__0__Url={catalog.http}` |
| `WithApiServiceUrl("shop", catalog)` | `ApimLocal__Apis__0__Name=shop`, `ApimLocal__Apis__0__ServiceUrl={catalog.http}` |
| `WithNamedValue("jwt-signing-key", p)` | `ApimLocal__NamedValues__0__Name=jwt-signing-key`, `ApimLocal__NamedValues__0__Value={p}` |
| `WithSubscription("local-dev", k, "all")` | `ApimLocal__Subscriptions__0__Name`, `__Key`, `__Scope` |

The gateway layers these over `apim-local.yaml`, entry by entry, so a team can keep its YAML file and override only what Aspire runs. Secret parameters reach the gateway only through the environment, never through files the AppHost writes.

When a backend uses `https` and an Aspire development certificate, the gateway trusts it through the certificate trust Aspire 13 sets up for containers.

### Out of the gateway

`WithReference(apim)` on a consuming resource adds the gateway's standard service discovery entry (`services__apim__http__0`), so a service calls `http://apim/shop/orders` through `HttpClient`. With `subscription: "local-dev"`, it also gets the key as `APIM__SUBSCRIPTION_KEY`, read with `builder.Configuration["APIM:SUBSCRIPTION_KEY"]`.

### With `RunAsApimLocal`

Microsoft's model already says which compute resource backs each API (`AddApi("catalog-api", catalog, "catalog")`) and which backends exist. The bridge turns each of those into the same `ApimLocal__*` variables, so modeled backends need no extra calls. Named values the model marks as secret or Key Vault-backed need a local value: the bridge reads one from an AppHost parameter named `apim-<named value>`, and Aspire prompts for it when it's missing.

> **Changed in A2:** a secret named value uses the parameter already in the model, so only Key Vault values need the `<service>-<named value>` parameter. A subscription's key is the `<service>-<subscription>-key` parameter, generated when it isn't set.

## Telemetry

The gateway adds OpenTelemetry and exports over OTLP whenever `OTEL_EXPORTER_OTLP_ENDPOINT` is set, which `WithOtlpExporter()` does for it. Without the variable it exports nothing, so the tool and image behave as they do today outside Aspire.

### Traces

A request produces one trace: the client's span, the gateway's server span, a span per policy section and statement, the backend call, and the backend's own spans. The gateway reads and writes W3C `traceparent`, so the chain survives each hop.

| Span | Kind | Name | Key attributes |
| --- | --- | --- | --- |
| Request | Server | `GET /shop/orders/{orderId}` | `http.*` from ASP.NET Core, plus `apim.api`, `apim.api.revision`, `apim.operation`, `apim.product`, `apim.subscription` (name, never the key), `apim.local.request_id` |
| Section | Internal | `inbound`, `backend`, `outbound`, `on-error` | `apim.policy.section` |
| Statement | Internal | `set-header`, `validate-jwt`, … | `apim.policy.statement`, `apim.policy.scope` (`global`, `product`, `api`, `operation`, or `fragment`), `code.filepath`, `code.lineno`, `apim.policy.disabled` |
| Backend call | Client | `GET` | `http.*`, `server.address`, `apim.backend` |
| `send-request` | Client | `GET` | `http.*`, `apim.policy.response_variable` |

A statement that ends the request, such as `return-response` or a failed `validate-jwt`, sets the span status to error with the reason, and later sections don't run. An expression that throws records the exception on its statement's span, with the policy file and line.

Per-statement spans are the default because a local trace is the point. `ApimLocal:Telemetry:PolicySpans` turns them down to `sections` or `none`.

Spans never record bodies, query strings, or the values of `Authorization`, `Ocp-Apim-Subscription-Key`, an API's custom key header, or cookie headers.

### Metrics

The `ApimLocal.Gateway` meter publishes:

| Instrument | Type | Unit | Attributes |
| --- | --- | --- | --- |
| `apim.gateway.requests` | Counter | `{request}` | `apim.api`, `apim.operation`, `apim.product`, `http.response.status_code` |
| `apim.gateway.request.duration` | Histogram | `s` | Same as requests |
| `apim.gateway.backend.duration` | Histogram | `s` | `apim.api`, `apim.backend`, `http.response.status_code` |
| `apim.policy.duration` | Histogram | `s` | `apim.policy.statement`, `apim.policy.scope` |
| `apim.rate_limit.rejections` | Counter | `{request}` | `apim.policy.statement`, `apim.api` |
| `apim.config.reloads` | Counter | `{reload}` | `outcome` (`success` or `error`) |
| `apim.expression.compile_errors` | UpDownCounter | `{error}` | none |

The gateway also implements the `emit-metric` policy, which in Azure sends a custom metric to Application Insights. Locally, each `emit-metric` name becomes a counter on the `ApimLocal.Gateway` meter, with the policy's dimensions as attributes, so the dashboard shows the metrics your policies emit.

### Logs

The gateway's `ILogger` output goes to OTLP as structured logs, correlated with the request's trace:

- **`trace` policy:** a log record at the policy's severity, with its `source` and message.
- **Configuration:** each reload, and each load or compile error with its file, line, and message.
- **`log-to-eventhub`:** a new statement that writes its message as a log record with the logger ID as an attribute, instead of calling Event Hubs.

## Dashboard features

The gateway appears as one resource, with its type shown as **API Management (apim-local)**, and everything the control surface does at run time is a command on that resource.

### URLs, health, and state

- **URLs:** the gateway endpoint, and **Control surface**, which opens `/_local/ui?key=…`. The gateway sets its cookie and redirects, so the key leaves the address bar. (Changed in A1 from a one-time UI session: a URL is fixed before the gateway starts, and the dashboard already shows the key in the resource's environment.)
- **Health:** `WithHttpHealthCheck("/_local/health")`. The endpoint reports unhealthy until the configuration first loads, and degraded while the last reload failed, with the error count in its response. Resources that `WaitFor(apim)` start once it's healthy.
- **Properties:** the gateway version, the artifacts folder, and the count of APIs, operations, and products loaded.

### Commands

| Command | How | Result |
| --- | --- | --- |
| Reload configuration | `WithHttpCommand`, `POST /_local/api/reload` | Success, or the first load error with its file and line |
| Reset rate limits | `WithHttpCommand`, `POST /_local/api/ratelimits/reset` | The number of counters reset |
| Mint dev token | `WithCommand`, which asks for a subject and roles through Aspire's interaction service | The token, as command result data to copy |
| Show effective policy | `WithCommand`, which asks for an operation | The merged policy XML, as command result data |
| Toggle policy | `WithCommand`, which asks for a policy and on or off | The new state |

All five send the management key the AppHost generated. Commands are enabled only while the resource is healthy.

> **Changed in A3:** the commands declare their input with `CommandOptions.Arguments`, which is stable in Aspire 13.6, instead of calling the interaction service. The dashboard shows the same dialog, and the CLI and MCP tools can pass the input as options.

The last three prompt for input through Aspire's interaction service, parts of which Aspire still marks experimental (`ASPIREINTERACTION001`). They ship in A3, after checking which APIs are stable then, so A1 doesn't wait on them.

### Agents

Because Aspire 13.3 brings command results to its CLI and MCP tools, a coding agent connected to the AppHost can reload the gateway, mint a token, or read an operation's effective policy with no extra work. Its traces and logs reach the agent through the same tools.

## Publish and deploy

apim-local never deploys: in publish mode both entry points leave no trace in the output, and the real APIM comes from the tool the team already deploys with.

| Entry point | `aspire run` | `aspire publish` and `aspire deploy` |
| --- | --- | --- |
| `AddApimLocal` | Runs the gateway on the APIOps artifacts | Excluded from the output. APIOps keeps deploying APIM from the same artifacts. |
| `RunAsApimLocal` | Runs the gateway on artifacts generated from the model | Unchanged: Microsoft's integration provisions APIM from the model |

### A validation step

The package adds an `apim-local-validate` step to the `aspire do` pipeline. It loads the artifacts, or the ones generated from the model, in the gateway's new validate mode: every policy parses, every expression compiles, and every reference to a backend, named value, or fragment resolves. It fails the pipeline with each error's file and line.

Run it before `aspire deploy`, so a broken expression fails in seconds on a developer's machine or in CI instead of after an APIM deployment. It needs only the tool or the image, not an Azure subscription.

> **Changed in A2:** the step doesn't check a service that uses `RunAsApimLocal`, because that adds nothing in publish mode.

### APIOps export

A later option, not in these milestones: an `aspire do` step that writes the artifacts generated by `RunAsApimLocal` to a folder, so a team modeling APIM in the AppHost could still hand APIOps a reviewable artifact set. It's listed in the open questions.

## Tooling

The VS Code extension's attach mode already does most of what Aspire needs; it only has to find the gateway Aspire started.

### Finding the gateway

While the gateway runs, the integration writes `.apim-local/aspire.json` next to the artifacts folder: the gateway URL, the management key, the run mode, and the container ID or process ID. The file is deleted when the AppHost stops, and `.apim-local/` is already ignored by git.

> **Changed in A3:** the file holds a list, because several gateways can share an artifacts folder's parent. The package writes it as soon as the gateway answers, not once it's healthy, so you can attach to see why a configuration doesn't load. It also adds a `.gitignore` to the folder, because not every repository ignores it.

The extension watches for that file. When it appears, the status bar offers **Attach to Aspire**, and attaching gives every view, CodeLens, and command it has in its other modes. The extension doesn't start or stop the gateway in this mode; Aspire owns its lifetime.

### Debugging policy expressions

- **Container:** **Debug Gateway** uses the extension's Docker mode, with the container ID from `aspire.json`. The same-path bind mount means breakpoints bind with no source map, as they do today.
- **Tool or project:** **Debug Gateway** attaches by process ID.
- **Settings:** the integration sets `Gateway__ExpressionSourceMapping=policy`, so breakpoints go in the `policy.xml` files.

With `RunAsApimLocal`, the policy XML lives in the AppHost, as strings or files. Breakpoints work in the generated `policy.xml` files under `obj/apim-local`, not in the AppHost code. When the model reads a policy from a file, the bridge links the generated file to the source, so you edit and set breakpoints in your own file; that depends on what the model records, as the open questions note.

> **Changed in A2:** the model records only a policy's XML, so breakpoints go in the generated files.

### The Aspire CLI

`aspire add ApimLocal.Aspire.Hosting` installs the package by name, as it does for other third-party integrations. The `aspire-apim-local` sample in the repository is the starting point for a new AppHost, in C# and in TypeScript.

## Gateway changes

Six changes land in the gateway before the hosting package can use them, and each one also helps outside Aspire: OpenTelemetry works with any collector, and validate mode works in any CI.

| Change | What it does | Also useful outside Aspire |
| --- | --- | --- |
| OpenTelemetry | Adds the OpenTelemetry SDK with ASP.NET Core, `HttpClient`, and runtime instrumentation, plus the `ApimLocal.Gateway` activity source and meters. Exports over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. | Any OTLP collector, such as Jaeger or a local collector |
| Policy spans | Wraps each section and statement in a span, adds exception events for expression errors, and propagates `traceparent` through `forward-request` and `send-request` | Shows the policy trace in any tracing tool |
| Settings from configuration | Reads `ApimLocal__Backends`, `__Apis`, `__NamedValues`, and `__Subscriptions` from configuration and layers them over `apim-local.yaml`, entry by entry | Docker Compose and CI can set values without writing a file |
| Health states | `/_local/health` returns `503` until the first load succeeds, `200` with `"status":"degraded"` and the error count while the last reload failed, and `200` otherwise | Kubernetes and Compose health checks |
| Validate mode | `apim-local validate --artifacts <folder> [--settings <file>]` loads, compiles, and resolves everything, prints each error with file and line, and exits `1` on any error | A CI gate before an APIOps deployment |
| Two policies | `emit-metric` as a meter counter, and `log-to-eventhub` as a log record | The control surface shows them in the trace too |

The OpenTelemetry packages make the tool and the image larger; A0 measures by how much. Nothing else in the gateway changes for Aspire.

## Packaging, distribution, and releases

The integration lives in the apim-local repository and solution as two new projects, ships as two NuGet packages, and releases from the same tags as the tool, the image, and the extension.

### Repository and solution

The hosting package depends on the gateway's contract: the `ApimLocal__*` variables, the management API paths, the health states, and the image tag matching its version. Keeping both in one repository means a contract change is one pull request and one release.

- **Projects:** `src/Aspire/ApimLocal.Aspire.Hosting` and `src/Aspire/ApimLocal.Aspire.Hosting.AzureApiManagement`, plus `samples/aspire-apim-local` and `tests/ApimLocal.Aspire.Hosting.Tests`.
- **Solution:** the existing solution, with an `ApimLocal.Gateway.slnf` filter for gateway-only work, and a separate CI job for the AppHost tests.
- **Shared contract:** `src/Shared/GatewayContract.cs`, holding the variable names and endpoint paths, compiled into the gateway and the hosting package rather than shipped as a third package. A test checks that both sides agree.
- **Assemblies:** the gateway never references Aspire, and the hosting packages never reference the gateway's assembly.

| Project | Ships as | Depends on |
| --- | --- | --- |
| `ApimLocal.Gateway` | The .NET tool and the container image | Nothing from Aspire |
| `ApimLocal.Aspire.Hosting` | NuGet package | `Aspire.Hosting` 13.x |
| `ApimLocal.Aspire.Hosting.AzureApiManagement` | NuGet package, prerelease | The core package and Microsoft's preview APIM integration |

### Distribution

- **NuGet.org,** pushed by the existing `release.yml` through the same trusted publishing policy as the tool.
- **TypeScript AppHosts** need no npm package: the Aspire CLI reads the `[AspireExport]` metadata from the NuGet package and generates the TypeScript API locally, under `.aspire/modules`.
- **Tags:** `aspire`, `integration`, and `hosting`, like Microsoft's hosting packages. Optionally, reserve the `ApimLocal.` ID prefix on NuGet.
- **The Aspire Community Toolkit** is an option once the API settles, as `CommunityToolkit.Aspire.Hosting.ApimLocal`. It's more discoverable, but it releases on the toolkit's schedule and splits the contract from the gateway.

### Versions and releases

Each milestone is its own pull request, merge, and tag, and every tag releases everything at one version:

| Milestone | Tag | Ships |
| --- | --- | --- |
| A0 | `v1.1.0` | Gateway telemetry, configuration, health, validate mode, and the two policies, in the tool and the image |
| A1 | `v1.2.0` | The first `ApimLocal.Aspire.Hosting` release |
| A2 | `v1.4.0`, after A3 | The first bridge release, with a `-preview` suffix while Microsoft's integration is in preview |
| A3 | `v1.3.0` | The extension's Aspire support and the prompting commands |

[MinVer](https://www.nuget.org/packages/minver) derives every version from the latest tag, set once in `Directory.Build.props` with `MinVerTagPrefix` set to `v`:

- **On a tag:** the tag's version, such as `1.2.0`, for the tool, the image, and the packages.
- **Between tags:** a prerelease version past the last tag, such as `1.2.1-alpha.0.4` for four commits after `v1.2.0`, so CI builds and their artifacts never collide with a release.
- **Outside .NET:** `release.yml` runs `minver-cli` once and passes the result to the image's `VERSION` build argument and to `npm version` for the extension. The extension takes only the numeric part between tags, since the Marketplace accepts only `major.minor.patch`.
- **The bridge:** a property in its project adds `-preview` to stable versions while Microsoft's integration is in preview.
- **Checkouts:** CI checks out with full history (`fetch-depth: 0`), so MinVer finds the tags.

MinVer replaces the hard-coded `<Version>` in the gateway's project, the `ARG VERSION` default in the `Dockerfile`, and the `-p:Version` arguments in `release.yml`, so the tag is the only place a version is set.

## Testing

Every feature gets a test that runs a real AppHost in CI, through `Aspire.Hosting.Testing`, and checks what a developer would see: the request's result, the spans that reach a collector, and the commands' results.

| Level | What it checks | How |
| --- | --- | --- |
| Gateway unit | Settings layering, health states, and validate-mode errors | A new xUnit project, with no network; the gateway's tests are shell scripts today |
| Gateway telemetry | Span tree, attributes, redaction, metrics, and logs for the sample requests, including a failed `validate-jwt` and a throwing expression | OpenTelemetry's in-memory exporter |
| Hosting unit | Environment variables for each builder call, model-to-artifacts output, and publish-mode output | `DistributedApplication` builder without starting it, plus snapshot files for generated artifacts |
| AppHost end to end | A request through the gateway reaches a sample backend; the trace at an in-test OTLP receiver has the gateway, policy, and backend spans under one trace ID; each command returns its result; `WaitFor` holds dependents until healthy | `DistributedApplicationTestingBuilder`, a small OTLP/HTTP receiver in the test, and `ResourceCommandService` |
| TypeScript AppHost | The generated `addApimLocal` API runs the same sample | `aspire run` on a TypeScript AppHost that references the package's project |
| Bridge | `RunAsApimLocal` runs a modeled API with a policy, a fragment, a product, and a backend | End to end, pinned to one preview version, plus a weekly job on the newest preview |

The end-to-end tests run in container mode on Linux, where CI has Docker, and in tool mode on Windows, macOS, and Linux. A broken weekly job against the newest preview opens an issue instead of failing pull requests.

## Milestones and issues

Four milestones, each its own pull request, merge, and tag: `v1.1.0` for A0 and `v1.2.0` for A1, then the next two minor versions for A2 and A3 in the order they merge. A2 builds on the preview of Microsoft's integration, and stays a preview until that's stable; A3 can start as soon as A1 merges.

```mermaid
flowchart LR
  A0["A0 · Gateway telemetry and configuration<br/>v1.1.0"] --> A1["A1 · Aspire hosting package<br/>v1.2.0"]
  A1 --> A2["A2 · Azure APIM bridge<br/>preview, like Microsoft's"]
  A1 --> A3["A3 · Aspire tooling"]
  style A2 stroke-dasharray: 5 5
```

The dashed border marks the one milestone that depends on Microsoft's preview package.

The [Aspire integration](https://github.com/jgarverick/apim-local/issues/43) issue tracks the work, with one sub-issue per item and one GitHub milestone per milestone.

### A0 · Gateway telemetry and configuration

- [ ] Versions derived from git tags with MinVer (#44)
- [ ] OpenTelemetry traces, metrics, and logs over OTLP, off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set (#45)
- [ ] Policy section and statement spans, `traceparent` propagation, and redaction (#46)
- [ ] Settings from configuration (`ApimLocal__*`), layered over `apim-local.yaml` (#47)
- [ ] Health states on `/_local/health` (#48)
- [ ] `apim-local validate` (#49)
- [ ] `emit-metric` and `log-to-eventhub` (#50)

Gate: the sample's requests show the full span tree in a local OTLP collector, and validate mode fails CI on a broken expression.

### A1 · Hosting package

- [ ] `ApimLocal.Aspire.Hosting`: `AddApimLocal`, artifacts, settings, overrides, and container, tool, and project modes (#51)
- [ ] Backends, API service URLs, named values, and subscriptions from Aspire resources and parameters (#52)
- [ ] `WithReference(apim, subscription)` for consuming resources (#52)
- [ ] OTLP, health check, URLs, and the reload and reset-rate-limits commands (#53)
- [ ] The `apim-local-validate` pipeline step (#54)
- [ ] `[AspireExport]` on the public API, and a TypeScript AppHost test (#55)
- [ ] Docs page and the `aspire-apim-local` sample (#56)
- [ ] Released from the same tag as the tool, image, and extension (#56)

Gate: the sample AppHost runs in C# and TypeScript, and its end-to-end tests pass on all three platforms.

### A2 · Azure APIM bridge

- [ ] Spike: which parts of Microsoft's model are public, and how policies and specifications are stored (#57)
- [ ] `ApimLocal.Aspire.Hosting.AzureApiManagement`: `RunAsApimLocal`, and model-to-artifacts translation (#58)
- [ ] Local values for secret and Key Vault named values through parameters (#58)
- [ ] Pinned-preview tests, and a weekly job on the newest preview (#59)

Gate: a modeled API with a policy, a fragment, a product, and a backend runs locally and deploys to Azure unchanged.

### A3 · Tooling

- [x] `.apim-local/aspire.json`, and **Attach to Aspire** in the VS Code extension (#60)
- [x] Debug Gateway under Aspire, in container and tool modes (#61)
- [x] Mint dev token, Show effective policy, and Toggle policy commands (#62)

Gate: from VS Code, a developer attaches to an Aspire-run gateway and stops on a policy breakpoint.

## Risks and open questions

The biggest risk is the bridge: it builds on a preview package whose model may not be public enough to translate, which is why A2 starts with a spike and nothing else depends on it.

### Risks

| Risk | Effect | Mitigation |
| --- | --- | --- |
| Microsoft's APIM integration is preview-only (17.0.x) and can change in any release | The bridge breaks, or can't read parts of the model | Separate package, pinned version, weekly job on the newest preview, and a spike before any build work |
| The bridge depends on Microsoft's preview APIM package on Aspire 17, while the core package targets 13.6 | Two Aspire versions to support at once | Keep the bridge prerelease until Microsoft's APIM integration is stable |
| A span per statement adds volume and overhead | A busy local run floods the dashboard | `PolicySpans` setting; measure overhead in A0 against the current request path |
| Telemetry can leak keys or tokens | A secret in the dashboard, persisted since 13.6 | Redaction list with tests; no bodies or query strings on spans |
| Breakpoints under `RunAsApimLocal` land in generated files | Debugging feels indirect | Map to source files when the model records them; document the generated-file path otherwise |

### Open questions

- [ ] Ship in the apim-local repository, or contribute to the Aspire Community Toolkit as `CommunityToolkit.Aspire.Hosting.ApimLocal`? The toolkit is more discoverable; this repository releases with the gateway.
- [x] Does Microsoft's model keep a policy's source file path, or only its XML? Only its XML (#57).
- [ ] Which Aspire 13.x version is the floor for the core package: 13.3, for command results, or 13.6, the current release?
- [ ] Should `RunAsApimLocal` also export its generated artifacts for APIOps, through an `aspire do` step?
- [ ] Should the gateway support several instances in one AppHost, one per environment's overrides? This connects to the multi-gateway idea from #30.

### Sources

- [Aspire.Hosting.Azure.ApiManagement on NuGet](https://www.nuget.org/packages/Aspire.Hosting.Azure.ApiManagement)
- [Aspire.Hosting.Azure on NuGet](https://www.nuget.org/packages/Aspire.Hosting.Azure/)
- [Azure integrations overview](https://aspire.dev/integrations/cloud/azure/overview/)
- [Custom resource commands](https://aspire.dev/fundamentals/custom-resource-commands/)
- [Custom HTTP commands](https://learn.microsoft.com/dotnet/aspire/fundamentals/http-commands)
- [What's new in Aspire 13.3](https://devblogs.microsoft.com/aspire/whats-new-aspire-13-3)
- [Aspire 13.6 on InfoQ](https://infoq.com/news/2026/10/dotnet-aspire-13-6-release)
- [Telemetry](https://aspire.dev/fundamentals/telemetry/)
- [OtlpConfigurationExtensions source](https://source.dot.net/Aspire.Hosting/OtlpConfigurationExtensions.cs.html)
- [Dashboard security considerations](https://aspire.dev/dashboard/security-considerations/)
- [Multi-language integrations](https://aspire.dev/extensibility/multi-language-integration-authoring/)
- [Aspire 13](https://devblogs.microsoft.com/aspire/aspire13/)
