# APIM local gateway

A local development gateway that runs Azure API Management policies straight from an
[APIOps](https://github.com/Azure/apiops) artifacts folder, without an Azure instance. It's built
on [YARP](https://github.com/microsoft/reverse-proxy) direct forwarding and compiles APIM policy
expressions with Roslyn, so `@(...)` and `@{...}` blocks run as real C#.

Use it to iterate on policies in seconds, with the same artifacts your APIOps pipeline publishes,
instead of deploying to a Developer-tier instance for every change. It isn't a replacement for
APIM, and it doesn't emulate the management plane or the developer portal.

## Quickstart

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) or Docker.

### Run the sample

```bash
cd src/ApimLocal.Gateway
dotnet run
```

The gateway listens on `http://localhost:8080`, loads the sample artifacts from `config/`, and
reads local settings from `apim-local.yaml` in the repository root.

### Run against your APIOps repository

1.  Create an `apim-local.yaml` next to your artifacts folder. Start from the one in this
    repository and add the subscription keys and secret values your APIs need. For details, see
    [Local settings](#local-settings).

1.  Start the gateway with your artifacts folder:

    ```bash
    cd src/ApimLocal.Gateway
    dotnet run -- --Gateway:ConfigPath=/path/to/your-repo/artifacts
    ```

    To use Docker instead:

    ```bash
    ARTIFACTS_PATH=/path/to/your-repo/artifacts \
    LOCAL_SETTINGS_PATH=/path/to/your-repo/apim-local.yaml \
    docker compose up --build
    ```

1.  Check what loaded:

    ```bash
    curl http://localhost:8080/_local/status
    ```

    The startup log lists every route, and warns about anything that can't run locally, such
    as a secret named value with no local value or an unsupported policy.

### Try the sample API

1.  Get a dev token. The gateway signs it with the `jwt-signing-key` named value:

    ```bash
    TOKEN=$(curl -s "http://localhost:8080/_local/token?sub=josh" | jq -r .access_token)
    ```

1.  Call an operation:

    ```bash
    curl -i http://localhost:8080/shop/orders/42 \
      -H "Ocp-Apim-Subscription-Key: local-dev-key" \
      -H "Authorization: Bearer $TOKEN"
    ```

    The `x-apim-local-trace` response header lists every policy that ran, with its source file,
    line, and duration.

1.  Call the same operation with the Starter product's key. The product policy adds a rate
    limit and an `x-product` header:

    ```bash
    curl -i http://localhost:8080/shop/orders/42 \
      -H "Ocp-Apim-Subscription-Key: starter-key" \
      -H "Authorization: Bearer $TOKEN"
    ```

1.  Open the control surface at `http://localhost:8080/_local/ui` to see both requests, their
    policy traces, and every stage of the request and response.

1.  Run the smoke test to exercise the sample end to end:

    ```bash
    ./scripts/smoke.sh
    ```

## What the gateway reads

The gateway reads the folder layout that the APIOps extractor writes:

```
artifacts/
├── policy.xml                                  Global (All APIs) policy
├── named values/<name>/namedValueInformation.json
├── backends/<name>/backendInformation.json
├── policy fragments/<name>/policy.xml
├── version sets/<name>/versionSetInformation.json
├── products/<name>/
│   ├── productInformation.json
│   ├── policy.xml                              Product-scope policy
│   └── apis/<api-name>/                        APIs in the product (apis.json in older extracts)
├── subscriptions/<name>/subscriptionInformation.json
└── apis/<name>[;rev=N]/
    ├── apiInformation.json
    ├── specification.yaml | specification.json
    ├── policy.xml                              API-scope policy
    └── operations/<operation-name>/policy.xml
```

Other folders, such as loggers, diagnostics, tags, and gateways, are ignored.

| Resource | How the gateway uses it |
| --- | --- |
| APIs | Routes on `path`, and forwards to `serviceUrl` unless a policy changes the backend. Honors `subscriptionRequired` and `subscriptionKeyParameterNames`. |
| Operations | Read from the OpenAPI 2.0 or 3.x specification. The policy folder name matches the `operationId`. Response examples in the specification feed `mock-response`. |
| GraphQL APIs | Answer `GET` and `POST` on the API path. |
| SOAP, WADL, and APIs without a specification | Answer every path and method with the API-level policy, with a warning. |
| Revisions | The current revision answers on `/path`. Other revisions answer on `/path;rev=N`, like APIM. |
| Version sets | `Segment` adds the version to the path. `Header` and `Query` select the API by the version header or query parameter. |
| Products | Product policies apply between global and API scope, but only when the caller's subscription belongs to that product. |
| Subscriptions | Scopes come from the extract. Keys come from `apim-local.yaml`, because extracts don't include them. |
| Named values | Policies refer to named values by display name, like APIM. Secret and Key Vault values come from `apim-local.yaml`. |
| Backends | `set-backend-service backend-id` uses the backend URL, and adds any credential headers and query parameters it defines. |

### How values are layered

Each setting comes from up to three places. Later sources win:

1.  The artifacts folder.
1.  An optional APIOps publisher override file, such as `configuration.dev.yaml`. The gateway
    applies its `namedValues`, `backends`, and `apis` sections. It replaces `{#token#}`
    placeholders with environment variables of the same name, the way your pipeline substitutes
    secrets.
1.  The local settings file, `apim-local.yaml`.

### Local settings

`apim-local.yaml` fills the gaps an extract can't contain and points the gateway at local
services. Every section is optional:

```yaml
# Subscription keys. An entry whose name matches an extracted subscription inherits its scope.
# Other entries need a scope: all, apis/<api-name>, or products/<product-name>.
subscriptions:
  - name: starter-subscription
    key: starter-key
  - name: local-dev
    key: local-dev-key
    secondaryKey: local-dev-key-2
    scope: all

# Values for secret and Key Vault named values, or local replacements for any named value.
namedValues:
  jwt-signing-key: GwjsKV9+TB271zI07FlRSsa1AlGkTR77hHHmUWzn7DU=

# Backend URLs. Use a URL, or { url, headers } to also set credential headers.
backends:
  shop-backend: http://localhost:5000

# API backend URLs, by API name.
apis:
  shop:
    serviceUrl: http://localhost:5000

# Policies to skip locally.
disabledPolicies:
  - ip-filter
  - authentication-managed-identity
```

> [!CAUTION]
> Keep `apim-local.yaml` out of source control if it holds real secrets. For shared defaults,
> commit a copy without secrets and supply the rest with a publisher override file and
> environment variables.

## Control surface

The gateway serves a control surface at `http://localhost:8080/_local/ui`. It's a single page
built into the gateway, with no external dependencies, so it works offline and in containers.

| View | What it shows |
| --- | --- |
| **Overview** | Loaded APIs with their routes, revisions, versions, products, and backends; subscriptions and their keys; sources; load errors and warnings. |
| **Requests** | A live feed of the last 500 requests. Select one to see its policy trace: every statement in order, with section, source file and line, timing, and any error or `trace` message. The stage tabs show the client request, the backend request that YARP sent, the backend response, and the client response. Headers that policies added, changed, or removed are highlighted. |
| **Policies** | The effective policy for any API, operation, and product, after `<base />`, fragments, and named values are resolved. Each line shows which file and line it came from, color-coded by scope, and the merge order shows which scopes contributed. |
| **Console** | Sends requests through the gateway. Pick an operation, fill in template parameters, choose a subscription key, and mint a dev token with any claims on each send. The response appears with its full trace. **Replay in console** on any recorded request loads it here. |
| **Controls** | Turns individual policies off at run time, shows and resets rate-limit counters, reloads configuration, clears the request log, and mints tokens. |

Run-time changes from **Controls** last until the gateway restarts. To turn a policy off
permanently, add it to `disabledPolicies` in `apim-local.yaml`.

> [!NOTE]
> The control surface shows subscription keys, tokens, and named values, including secrets from
> `apim-local.yaml`. It's meant for local development only, so don't expose the gateway's port
> beyond your machine.

## How it works

Every request that isn't under `/_local` goes through the same stages as APIM:

```
client ─► route match ─► subscription check ─► inbound ─► backend ─► outbound ─► client
                                                   │          │           │
                                                   └──────────┴───────────┴─► on-error
```

-   **Routing.** The gateway picks the API with the longest matching route, which includes any
    version segment and `;rev=N`. Then it picks the most specific operation whose URL template
    and method match.
-   **Policy merging.** At load time, each operation's policy is merged with its API, product,
    and global policies by replacing `<base />`. A scope with no policy file inherits its parent
    unchanged. Fragments and `{{named values}}` are inlined first.
-   **Expressions.** At load time, every `@(...)` and `@{...}` value becomes a static method in a
    generated C# file, and all of them compile into one assembly with Roslyn. A typo fails the
    reload with the policy file, line, and compiler error instead of failing a request. For
    details, see [Debug policy expressions](#debug-policy-expressions).
-   **Forwarding.** `forward-request` calls YARP's `IHttpForwarder`. A custom `HttpTransformer`
    builds the outgoing request from the policy context and captures the backend response back
    into it, so outbound policies can change the response before anything reaches the client.
-   **Errors.** Policy failures, such as an invalid JWT or an exceeded rate limit, set
    `context.LastError` and run the `on-error` section, like APIM.
-   **Hot reload.** Saving any artifact, the override file, or `apim-local.yaml` recompiles and
    swaps the configuration. If the new configuration has errors, the gateway logs them and keeps
    serving the previous one.

## Debug policy expressions

The gateway turns each policy file's expressions into a C# source file under
`.apim-local/generated`, next to your artifacts folder. Each expression becomes one static method,
named after its line and policy, with a comment that points back to the policy:

```csharp
// apis/shop/operations/get-order/policy.xml:9 > inbound > set-variable
public static object Line9_SetVariable(GatewayContext context)
{
    return context.Request.MatchedParameters["orderId"];
}
```

The folder mirrors the artifacts layout, so `apis/shop/operations/get-order/policy.xml` becomes
`apis/shop/operations/get-order.g.cs`. All files compile into one assembly with a portable PDB,
and the gateway loads it into a collectible `AssemblyLoadContext`.

To step through an expression:

1.  Start the gateway, and attach your debugger to it. In Visual Studio, select **Debug** >
    **Attach to Process**. In VS Code, use the **.NET: Attach** configuration from the C# extension.
1.  Open the generated file for the policy, such as
    `.apim-local/generated/apis/shop/operations/get-order.g.cs`, and set a breakpoint in the method.
1.  Send a request that runs the policy. The debugger stops in the expression, with `context` and
    your locals available. You can also put `System.Diagnostics.Debugger.Break();` in an `@{...}`
    block.

Exceptions thrown by an expression include the generated file and line in their stack trace,
which the gateway writes to its log.

### Hot reload and breakpoints

Editing a policy doesn't need a restart. On reload, the gateway regenerates the sources, compiles
them in the running process, swaps in the new assembly, and unloads the old one after in-flight
requests finish. If the expressions didn't change, for example after an edit to
`apim-local.yaml`, the gateway reuses the existing assembly.

Only the generated files whose policies changed are rewritten, so breakpoints in other files keep
working across reloads. If you edit the policy that holds a breakpoint, set the breakpoint again
in the regenerated file. The PDB embeds each generation's source, so the debugger always shows
the code that's actually running.

> [!NOTE]
> Generated files are rewritten on every reload, so edit the policy XML, not the `.g.cs` file. Add
> `.apim-local/` to your repository's `.gitignore`.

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
| `validate-jwt` | Symmetric keys, RSA `n`/`e` keys, `openid-config`, audiences, issuers, and required claims. Encrypted tokens and `certificate-id` aren't supported. |
| `check-header`, `ip-filter` | All attributes. |
| `rate-limit`, `rate-limit-by-key` | In-memory fixed windows, including `increment-condition` and the header and variable attributes. |
| `cors` | Preflight and simple requests. |
| `trace` | Writes to the console log. |
| `include-fragment` | Inlined at load time. |

These policies load but are skipped, with a warning at load time: the `cache-*` policies,
`log-to-eventhub`, `emit-metric`, the `llm-*` and `azure-openai-*` policies,
`authentication-managed-identity`, `limit-concurrency`, and `proxy`. Any other unknown policy is
also skipped with a warning, so existing artifacts still load.

## Policy expressions

Expressions see a `context` object with the same shape as APIM's, including `Request`,
`Response`, `Variables`, `Api`, `Operation`, `Product`, `Subscription`, `LastError`,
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

## Local-only endpoints

| Endpoint | Purpose |
| --- | --- |
| `GET /_local/ui` | The control surface. |
| `GET /_local/status` | Sources, routes, products, subscriptions, warnings, and load errors. Same as `/_local/api/config`. |
| `POST /_local/reload` | Reloads on demand. |
| `GET /_local/token` | Mints an HS256 token signed with the `jwt-signing-key` named value. Query parameters: `sub`, `aud`, `iss`, `roles`, `scp`, and `ttl` (a negative value mints an expired token). |
| `POST /_local/token` | Same, with a JSON body: `{ "sub", "aud", "iss", "ttl", "claims": { ... } }`. |
| `ANY /_local/echo/{path}` | Echo backend that returns the method, path, query, headers, and body it received. |
| `GET /_local/api/requests` | Recent request summaries, newest first. `GET /_local/api/requests/{id}` returns one with its trace and stage snapshots; `DELETE` clears the log. |
| `GET /_local/api/events` | Server-Sent Events: `request` for each completed request, `config` after each reload, and `cleared`. |
| `GET /_local/api/policy?api=&op=&product=` | The effective policy XML, with a `__source` attribute on each element. |
| `GET`, `PUT /_local/api/toggles` | Policies turned off at run time: `{ "disabled": ["validate-jwt"] }`. |
| `GET /_local/api/ratelimits`, `POST /_local/api/ratelimits/reset` | Rate-limit counters. |

Every gateway response includes an `x-apim-local-request-id` header, which you can use to look
up its record.

## Settings

Set these in `appsettings.json`, as command-line arguments such as
`--Gateway:ConfigPath=...`, or as environment variables such as `Gateway__ConfigPath`.

| Setting | Default | Description |
| --- | --- | --- |
| `Gateway:ConfigPath` | `../../config` | The APIOps artifacts folder. The Docker image uses `/config`. |
| `Gateway:LocalSettingsPath` | Not set | The local settings file. When it isn't set, the gateway uses `apim-local.yaml` in the artifacts folder, then in its parent folder. |
| `Gateway:OverridesPath` | Not set | An APIOps publisher override file. |
| `Gateway:WatchConfig` | `true` | Reloads when files change. |
| `Gateway:PollIntervalSeconds` | `0` | Also checks for changes on a timer. The Docker image sets `2`, because bind mounts on Windows and macOS often don't deliver file events. |
| `Gateway:EnableEchoBackend` | `true` | Hosts `/_local/echo`. |
| `Gateway:AllowUntrustedBackendCertificates` | `true` | Accepts self-signed backend certificates. |
| `Gateway:EmitTraceHeader` | `true` | Adds the `x-apim-local-trace` response header. |
| `Gateway:DebugExpressions` | `true` | Compiles expressions without optimizations, so the debugger shows every local. Set it to `false` to measure performance closer to a release build. |
| `Gateway:GeneratedPath` | Not set | Folder for generated expression sources. When it isn't set, the gateway uses `.apim-local/generated` next to the artifacts folder. The Docker image uses `/tmp/apim-local/generated`. |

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

-   Users and groups aren't modeled, so `context.User` is `null`.
-   `send-request`, `send-one-way-request`, `retry`, `wait`, `validate-content`, and the
    `authentication-*` policies aren't implemented yet.
-   Operations for SOAP and WADL APIs aren't read; every request uses the API-level policy.
-   Rate-limit counters are per process and reset when the gateway restarts.
-   Error responses follow APIM's format, but some status codes for backend failures may differ.

## Ideas for next steps

-   Add `send-request` and `retry`, which cover most remaining real-world policies.
-   Add a test harness on `WebApplicationFactory<Program>` that runs policies in unit tests.
-   Read SOAP operations from WSDL so SOAP APIs get operation-level policies.
